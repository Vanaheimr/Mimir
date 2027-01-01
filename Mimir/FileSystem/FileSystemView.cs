/*
 * Copyright (c) 2010-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of Vanaheimr Mimir <https://www.github.com/Vanaheimr/Mimir>
 *
 * Licensed under the Affero GPL license, Version 3.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.gnu.org/licenses/agpl.html
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// The virtual file system as one login sees it, and what that login may
    /// do in it. Every protocol - HTTP, WebDAV, SFTP - works through one of
    /// these, so that what a login may do is decided here and nowhere else.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The login is looked up anew for every call, and so are the mounts: a
    /// login removed, a group left or a grant taken away counts from the next
    /// call on, also for a session that is already open.
    /// </para>
    /// <para>
    /// Things only move within one storage. A move from one mount to another,
    /// or between a mount and "/home", is a copy and a delete - which can fail
    /// halfway, leaving two copies or, worse, half of one - and is refused
    /// with <see cref="VirtualFileSystemError.CrossMount"/> rather than done
    /// behind the client's back. A copy goes anywhere.
    /// </para>
    /// <para>
    /// What is locked (<see cref="LockTable"/>) is changed only by a view that
    /// has the lock's token, and only for the login that took the lock - see
    /// <see cref="WithLockTokens"/>. Every other view, of every protocol, finds
    /// it <see cref="VirtualFileSystemError.Locked"/>.
    /// </para>
    /// </remarks>
    public sealed partial class FileSystemView
    {

        #region (private records) Targets

        /// <summary>
        /// What a path is in this view.
        /// </summary>
        private abstract record Target(VirtualPath Path);

        /// <summary>
        /// A path in a storage: "/home/notes.txt" is "/notes.txt" in the private
        /// directory, which is shown at "/home".
        /// </summary>
        private sealed record Stored(VirtualPath    Path,
                                     IStorage       Storage,
                                     VirtualPath    Inside,
                                     VirtualPath    ShownAt,
                                     Access         Access,
                                     FileEntryKind  RootKind) : Target(Path)
        {
            public Boolean IsStorageRoot  => Inside.IsRoot;
            public Boolean MayWrite       => Access == Access.Write;
        }

        /// <summary>
        /// A directory of Mimir's own, holding nothing but mounts and "/home".
        /// </summary>
        private sealed record Synthetic(VirtualPath Path) : Target(Path);

        #endregion

        #region Data

        private static readonly VirtualPath home = VirtualPath.Root.Combine(VirtualFileSystem.HomeName);

        private readonly VirtualFileSystem    fileSystem;
        private readonly IReadOnlySet<String> lockTokens;

        #endregion

        #region Properties

        /// <summary>
        /// The login this is the view of, as it was when the view was made.
        /// </summary>
        public Account  Account    { get; }

        #endregion

        #region Constructor(s)

        internal FileSystemView(VirtualFileSystem     FileSystem,
                                Account               Account,
                                IReadOnlySet<String>? LockTokens = null)
        {

            this.fileSystem  = FileSystem;
            this.Account     = Account;
            this.lockTokens  = LockTokens ?? new HashSet<String>(StringComparer.Ordinal);

        }

        #endregion


        #region WithLockTokens(Tokens)

        /// <summary>
        /// The same view, giving the lock tokens along - for what the client
        /// says it holds the locks of. A token counts only where its lock is
        /// this login's.
        /// </summary>
        public FileSystemView WithLockTokens(IEnumerable<String> Tokens)

            => new (fileSystem, Account, new HashSet<String>(Tokens, StringComparer.Ordinal));

        #endregion


        #region StatAsync           (Path, ...)

        /// <summary>
        /// What is at the path.
        /// </summary>
        public async ValueTask<FileEntry> StatAsync(VirtualPath        Path,
                                                    CancellationToken  CancellationToken = default)
        {

            switch (Resolve(Path))
            {

                case Synthetic synthetic:
                    return VirtualDirectory(synthetic.Path);

                case Stored stored:
                    var entry = await Shown(stored, () => stored.Storage.StatAsync(stored.Inside, CancellationToken)).ConfigureAwait(false)
                                    ?? throw NotFound(Path);
                    return Entry(stored, Path, entry);

                default:
                    throw new InvalidOperationException();

            }

        }

        #endregion

        #region ListAsync           (Directory, ...)

        /// <summary>
        /// What is in the directory, sorted by name.
        /// </summary>
        public async ValueTask<IReadOnlyList<FileEntry>> ListAsync(VirtualPath        Directory,
                                                                   CancellationToken  CancellationToken = default)
        {

            switch (Resolve(Directory))
            {

                case Synthetic synthetic:
                    return await ListVirtual(synthetic.Path, CancellationToken).ConfigureAwait(false);

                case Stored stored:
                    var entries = await Shown(stored, () => stored.Storage.ListAsync(stored.Inside, CancellationToken)).ConfigureAwait(false);
                    return [ .. entries.Select (entry => Entry(stored, Directory.Combine(entry.Name), entry)).
                                        OrderBy(entry => entry.Name, StringComparer.Ordinal) ];

                default:
                    throw new InvalidOperationException();

            }

        }

        #endregion

        #region OpenReadAsync       (File, ...)

        /// <summary>
        /// The content of the file, to be read from the start and disposed of.
        /// </summary>
        public ValueTask<Stream> OpenReadAsync(VirtualPath        File,
                                               CancellationToken  CancellationToken = default)

            => Resolve(File) switch {
                   Stored stored  => Shown(stored, () => stored.Storage.OpenReadAsync(stored.Inside, CancellationToken)),
                   _              => throw new VirtualFileSystemException(VirtualFileSystemError.IsADirectory, $"'{File}' is a directory, not a file.")
               };

        #endregion

        #region WriteAsync          (File, Content, Overwrite, ...)

        /// <summary>
        /// The file, with the given content - all of it, or the file as it was.
        /// </summary>
        /// <param name="File">The file.</param>
        /// <param name="Content">Its new content, read to its end.</param>
        /// <param name="Overwrite">Whether a file that is there already is replaced.</param>
        /// <param name="CancellationToken">Stops the writing; the file then stays as it was.</param>
        public ValueTask<FileEntry> WriteAsync(VirtualPath        File,
                                               Stream             Content,
                                               Boolean            Overwrite,
                                               CancellationToken  CancellationToken = default)

            => WriteAsync(File, Content, new WriteConditions { Overwrite = Overwrite }, CancellationToken);

        /// <summary>
        /// The file, with the given content - all of it, or the file as it was -
        /// where the conditions hold: they are looked at before the content is
        /// read, and once more right before the file is replaced, with nobody
        /// else changing it in between through Mimir.
        /// </summary>
        /// <param name="File">The file.</param>
        /// <param name="Content">Its new content, read to its end.</param>
        /// <param name="Conditions">Whether it may replace a file, what has to hold for that file, how long the content says it is, and its SHA-256.</param>
        /// <param name="CancellationToken">Stops the writing; the file then stays as it was.</param>
        public async ValueTask<FileEntry> WriteAsync(VirtualPath        File,
                                                     Stream             Content,
                                                     WriteConditions    Conditions,
                                                     CancellationToken  CancellationToken = default)
        {

            var stored = Writable(ResolveForCreate(File, $"write '{File.Name}' into"), "write");

            if (stored.IsStorageRoot)
                throw new VirtualFileSystemException(VirtualFileSystemError.IsADirectory, $"'{File}' is a directory, not a file.");

            var existing = await stored.Storage.StatAsync(stored.Inside, CancellationToken).ConfigureAwait(false);

            RequireUnlocked(stored, Descendants: false, Membership: existing is null);

            if (Conditions.Precondition is Precondition precondition)
                Check(precondition, stored, File, existing);

            #region What still fits, where the login has a quota

            var     quota  = QuotaFor(stored);
            Int64   used   = 0;
            Int64?  limit  = null;

            if (quota is Int64 max)
            {

                used = await fileSystem.Quotas.UsedAsync(Account.Login, CancellationToken).ConfigureAwait(false);

                var room = max - used + (existing is { IsDirectory: false } ? existing.Length : 0);

                if (Conditions.Length > Math.Max(0, room) && Conditions.Length > (existing?.Length ?? 0))
                    throw QuotaError(File, max, used);

                limit = Math.Max(room, existing?.Length ?? 0);

            }

            #endregion

            var expected  = Conditions.Sha256?.ToLowerInvariant();
            var content   = new ContentStream(Content, limit, _ => QuotaError(File, quota!.Value, used));

            StorageEntry?  replaced  = null;
            IDisposable?   gate      = null;
            Kept?          kept      = null;
            StorageEntry   written;

            try
            {

                written = await Shown(stored, () => stored.Storage.WriteAsync(
                                                        stored.Inside,
                                                        content,
                                                        Conditions.Overwrite,
                                                        async current => {

                                                            gate      = await fileSystem.Gates.EnterAsync(Key(stored), CancellationToken).ConfigureAwait(false);
                                                            replaced  = current;

                                                            RequireUnlocked(stored, Descendants: false, Membership: current is null);

                                                            if (Conditions.Precondition is Precondition precondition)
                                                                Check(precondition, stored, File, current);

                                                            await RequireRoom(stored, File, content.Count - (current?.Length ?? 0), CancellationToken).ConfigureAwait(false);

                                                            if (expected is not null && content.Sha256 != expected)
                                                                throw new VirtualFileSystemException(VirtualFileSystemError.DigestMismatch,
                                                                                                     $"What arrived for '{File}' has the SHA-256 {content.Sha256}, not {expected} as was said; it was not written.");

                                                            if (Conditions.Overwrite)
                                                                kept = fileSystem.Versions.KeepReplaced(stored.Storage, stored.Inside, current, Account.Login, content.Sha256);

                                                        },
                                                        CancellationToken
                                                    )).ConfigureAwait(false);

                // Replaced: from now on it is an old version, whatever comes.
                kept = null;

                // Still behind the gate: nobody sees the file with another time.
                if (Conditions.LastModified is DateTimeOffset lastModified)
                    written = await Shown(stored, () => stored.Storage.SetLastModifiedAsync(stored.Inside, lastModified, CancellationToken)).ConfigureAwait(false);

            }
            finally
            {
                kept?.Undo();
                gate?.Dispose();
                await content.DisposeAsync().ConfigureAwait(false);
            }

            fileSystem.Hashes.Remember(stored.Storage, stored.Inside, written, content.Sha256);

            if (quota is not null)
                fileSystem.Quotas.Adjust(Account.Login, written.Length - (replaced?.Length ?? 0));

            Record(replaced is null ? ChangeKind.Created : ChangeKind.Changed, stored, stored.Inside, null, written);

            return Entry(stored, File, written);

        }

        #endregion

        #region OpenWriteAsync      (File, KeepContent, ...)

        /// <summary>
        /// The file, to be written piece by piece and in any order - as SFTP
        /// writes - and to become what was written only when it is committed:
        /// until then, everybody else reads what it was before.
        /// </summary>
        /// <param name="File">The file.</param>
        /// <param name="KeepContent">Whether the writing begins with what the file holds now, where there is one.</param>
        /// <param name="CancellationToken">Stops the copying of what the file holds now.</param>
        public async ValueTask<StagedWrite> OpenWriteAsync(VirtualPath        File,
                                                           Boolean            KeepContent,
                                                           CancellationToken  CancellationToken = default)
        {

            var stored = await ToBeWritten(File, CancellationToken).ConfigureAwait(false);
            var staged = await Shown(stored, () => stored.Storage.StageAsync(stored.Inside, KeepContent, CancellationToken)).ConfigureAwait(false);

            return new StagedWrite(this, File, stored.Storage, staged);

        }

        /// <summary>
        /// Nothing, where this login may write the file now, and nobody has
        /// locked it; AccessDenied or Locked otherwise - for one more writer of
        /// a file that is being written already.
        /// </summary>
        /// <param name="File">The file, which need not be there yet.</param>
        /// <param name="CancellationToken">Stops the looking.</param>
        public async ValueTask RequireWritableAsync(VirtualPath        File,
                                                    CancellationToken  CancellationToken = default)

            => await ToBeWritten(File, CancellationToken).ConfigureAwait(false);

        private async ValueTask<Stored> ToBeWritten(VirtualPath        File,
                                                    CancellationToken  CancellationToken)
        {

            var stored = Writable(ResolveForCreate(File, $"write '{File.Name}' into"), "write");

            if (stored.IsStorageRoot)
                throw new VirtualFileSystemException(VirtualFileSystemError.IsADirectory, $"'{File}' is a directory, not a file.");

            var isNew = await stored.Storage.StatAsync(stored.Inside, CancellationToken).ConfigureAwait(false) is null;

            RequireUnlocked(stored, Descendants: false, Membership: isNew);

            return stored;

        }

        /// <summary>
        /// The file being written, committed: asked again whether this login
        /// may write it, and whether it is locked - the grant may have been
        /// taken away, or somebody may have locked it, while it was written.
        /// </summary>
        internal async ValueTask<FileEntry> CommitAsync(VirtualPath        File,
                                                        IStorage           Storage,
                                                        IStagedFile        Staged,
                                                        Boolean            Overwrite,
                                                        Precondition?      Precondition,
                                                        String?            Sha256,
                                                        DateTimeOffset?    LastModified,
                                                        CancellationToken  CancellationToken)
        {

            var stored = Writable(ResolveForCreate(File, $"write '{File.Name}' into"), "write");

            if (!ReferenceEquals(stored.Storage, Storage) || stored.Inside != Staged.File)
                throw new VirtualFileSystemException(VirtualFileSystemError.Unavailable, $"'{File}' is somewhere else now than when its writing began.");

            using var gate = await fileSystem.Gates.EnterAsync(Key(stored), CancellationToken).ConfigureAwait(false);

            var current = await stored.Storage.StatAsync(stored.Inside, CancellationToken).ConfigureAwait(false);

            RequireUnlocked(stored, Descendants: false, Membership: current is null);

            if (Precondition is not null)
                Check(Precondition, stored, File, current);

            var replaced = current is { IsDirectory: false } ? current.Length : 0;

            await RequireRoom(stored, File, Staged.Content.Length - replaced, CancellationToken).ConfigureAwait(false);

            StorageEntry  entry;
            Kept?         kept = null;

            try
            {
                entry = await Shown(stored, () => {

                            if (Overwrite)
                                kept = fileSystem.Versions.KeepReplaced(stored.Storage, stored.Inside, current, Account.Login, Sha256);

                            return Staged.CommitAsync(Overwrite, CancellationToken);

                        }).ConfigureAwait(false);
            }
            catch
            {
                kept?.Undo();
                throw;
            }

            if (LastModified is DateTimeOffset lastModified)
                entry = await Shown(stored, () => stored.Storage.SetLastModifiedAsync(stored.Inside, lastModified, CancellationToken)).ConfigureAwait(false);

            fileSystem.Hashes.Remember(stored.Storage, stored.Inside, entry, Sha256);

            if (QuotaFor(stored) is not null)
                fileSystem.Quotas.Adjust(Account.Login, entry.Length - replaced);

            Record(current is null ? ChangeKind.Created : ChangeKind.Changed, stored, stored.Inside, null, entry);

            return Entry(stored, File, entry);

        }

        /// <summary>
        /// Nothing, where the file being written may grow to the given length
        /// and still fit into what the login may keep; QuotaExceeded otherwise.
        /// </summary>
        internal async ValueTask RequireRoomAsync(VirtualPath        File,
                                                  Int64              Length,
                                                  CancellationToken  CancellationToken)
        {

            if (ResolveForCreate(File, $"write '{File.Name}' into") is not Stored stored || QuotaFor(stored) is null)
                return;

            var current = await stored.Storage.StatAsync(stored.Inside, CancellationToken).ConfigureAwait(false);

            await RequireRoom(stored, File, Length - (current is { IsDirectory: false } ? current.Length : 0), CancellationToken).ConfigureAwait(false);

        }

        #endregion

        #region CreateDirectoryAsync(Directory, ...)

        /// <summary>
        /// A new directory, in a directory that is there.
        /// </summary>
        public async ValueTask<FileEntry> CreateDirectoryAsync(VirtualPath        Directory,
                                                               CancellationToken  CancellationToken = default)
        {

            var target = ResolveForCreate(Directory, $"make '{Directory.Name}' in");

            if (target is Synthetic || target is Stored { IsStorageRoot: true })
                throw new VirtualFileSystemException(VirtualFileSystemError.AlreadyExists, $"There is something at '{Directory}' already.");

            var stored = Writable(target, "make directories");

            RequireUnlocked(stored, Descendants: false, Membership: true);

            var entry  = await Shown(stored, () => stored.Storage.CreateDirectoryAsync(stored.Inside, CancellationToken)).ConfigureAwait(false);

            Record(ChangeKind.Created, stored, stored.Inside, null, entry);

            return Entry(stored, Directory, entry);

        }

        #endregion

        #region DeleteAsync         (Path, Recursive, Precondition = null, ...)

        /// <summary>
        /// The file or directory gone; a directory with what is in it only when
        /// it is to be recursive.
        /// </summary>
        public ValueTask DeleteAsync(VirtualPath        Path,
                                     Boolean            Recursive,
                                     CancellationToken  CancellationToken = default)

            => DeleteAsync(Path, Recursive, null, CancellationToken);

        /// <summary>
        /// The file or directory gone, where the precondition holds for it right
        /// before; a directory with what is in it only when it is to be recursive.
        /// </summary>
        public async ValueTask DeleteAsync(VirtualPath        Path,
                                           Boolean            Recursive,
                                           Precondition?      Precondition,
                                           CancellationToken  CancellationToken = default)
        {

            var stored = Removable(Resolve(Path), "remove");

            RequireUnlocked(stored, Descendants: true, Membership: true);

            StorageEntry? current;

            using (await fileSystem.Gates.EnterAsync(Key(stored), CancellationToken).ConfigureAwait(false))
            {

                current = await stored.Storage.StatAsync(stored.Inside, CancellationToken).ConfigureAwait(false);

                if (Precondition is not null)
                    Check(Precondition, stored, Path, current);

                await Shown(stored, async () => { await fileSystem.Versions.DeleteAsync(stored.Storage, stored.Inside, Recursive, current, Account.Login, CancellationToken).ConfigureAwait(false); return true; }).ConfigureAwait(false);

            }

            fileSystem.Locks.Release(stored.Storage, stored.Inside);

            if (QuotaFor(stored) is not null)
            {
                if (current is { IsDirectory: false })
                    fileSystem.Quotas.Adjust(Account.Login, -current.Length);
                else
                    fileSystem.Quotas.Forget(Account.Login);
            }

            Record(ChangeKind.Removed, stored, stored.Inside, null, current);

        }

        #endregion

        #region MoveAsync           (From, To, Overwrite, ...)

        /// <summary>
        /// The file or directory under another path, within the same mount or
        /// the private directory. Only a file replaces another, and only when
        /// it is to overwrite.
        /// </summary>
        public ValueTask<FileEntry> MoveAsync(VirtualPath        From,
                                              VirtualPath        To,
                                              Boolean            Overwrite,
                                              CancellationToken  CancellationToken = default)

            => Move(From, To, Overwrite, ReplaceAnything: false, null, CancellationToken);

        /// <summary>
        /// The file or directory under another path, where the precondition
        /// holds for it right before - within the same mount or the private
        /// directory. Only a file replaces another, and only when it is to
        /// overwrite.
        /// </summary>
        public ValueTask<FileEntry> MoveAsync(VirtualPath        From,
                                              VirtualPath        To,
                                              Boolean            Overwrite,
                                              Precondition?      Precondition,
                                              CancellationToken  CancellationToken = default)

            => Move(From, To, Overwrite, ReplaceAnything: false, Precondition, CancellationToken);

        /// <summary>
        /// The file or directory under another path, as WebDAV's MOVE with
        /// "Overwrite: T" has it: whatever is there - a directory too, with all
        /// in it - is removed first. Only after everything else has been
        /// checked: a move that is refused removes nothing.
        /// </summary>
        /// <returns>What was moved, at its new path.</returns>
        public ValueTask<FileEntry> MoveOverAsync(VirtualPath        From,
                                                  VirtualPath        To,
                                                  CancellationToken  CancellationToken = default)

            => Move(From, To, Overwrite: true, ReplaceAnything: true, null, CancellationToken);

        private async ValueTask<FileEntry> Move(VirtualPath        From,
                                                VirtualPath        To,
                                                Boolean            Overwrite,
                                                Boolean            ReplaceAnything,
                                                Precondition?      Precondition,
                                                CancellationToken  CancellationToken)
        {

            var source  = Removable(Resolve(From), "move");
            var target  = ResolveForCreate(To, $"move '{From.Name}' into");

            if (target is Synthetic || target is Stored { IsStorageRoot: true })
                throw new VirtualFileSystemException(VirtualFileSystemError.AccessDenied, $"'{To}' is {What(target)}, and cannot be replaced.");

            var destination = Writable(target, "move things into");

            if (!ReferenceEquals(source.Storage, destination.Storage))
                throw new VirtualFileSystemException(VirtualFileSystemError.CrossMount,
                                                     $"'{From}' and '{To}' are in different places ({source.ShownAt} and {destination.ShownAt}): " +
                                                      "copy, then remove, instead of moving.");

            RequireUnlocked(source,       Descendants: true,  Membership: true);
            RequireUnlocked(destination,  Descendants: true,  Membership: true);

            using var gate = await fileSystem.Gates.EnterAsync([ Key(source), Key(destination) ], CancellationToken).ConfigureAwait(false);

            var before   = await source.     Storage.StatAsync(source.     Inside, CancellationToken).ConfigureAwait(false);
            var replaced = await destination.Storage.StatAsync(destination.Inside, CancellationToken).ConfigureAwait(false);

            // Another case of the same name, on a disk that does not tell them
            // apart: what is there is what moves, and nothing is replaced.
            if (source.Storage is LocalStorage && StorageKeys.IsSamePlace(Key(source), Key(destination)))
                replaced = null;

            if (Precondition is not null)
                Check(Precondition, source, From, before);

            if (ReplaceAnything && From != To)
            {

                if (To.StartsWith(From))
                    throw new VirtualFileSystemException(VirtualFileSystemError.InvalidPath, $"'{From}' cannot move into itself.");

                if (replaced is { IsDirectory: true } ||
                    before?.IsDirectory == true && replaced is not null)
                {
                    await Shown(destination, async () => { await fileSystem.Versions.DeleteAsync(destination.Storage, destination.Inside, Recursive: true, replaced, Account.Login, CancellationToken).ConfigureAwait(false); return true; }).ConfigureAwait(false);
                    fileSystem.Locks.Release(destination.Storage, destination.Inside);
                    Record(ChangeKind.Removed, destination, destination.Inside, null, replaced);
                }

            }

            StorageEntry  entry;
            Kept?         kept = null;

            try
            {
                entry = await Shown(source, () => {

                            if (Overwrite && From != To && before is { IsDirectory: false })
                                kept = fileSystem.Versions.KeepReplaced(destination.Storage, destination.Inside, replaced, Account.Login, null);

                            return source.Storage.MoveAsync(source.Inside, destination.Inside, Overwrite, CancellationToken);

                        }).ConfigureAwait(false);
            }
            catch
            {
                kept?.Undo();
                throw;
            }

            if (From != To)
            {

                fileSystem.Locks.Release(source.Storage, source.Inside);

                if (before is not null)
                    fileSystem.Hashes.Carry(source.Storage, source.Inside, before, destination.Storage, destination.Inside, entry);

                if (replaced is not null && QuotaFor(destination) is not null)
                {
                    if (replaced.IsDirectory)
                        fileSystem.Quotas.Forget(Account.Login);
                    else
                        fileSystem.Quotas.Adjust(Account.Login, -replaced.Length);
                }

                fileSystem.Versions.Moved(source.Storage, source.Inside, destination.Inside, entry.IsDirectory, Account.Login);

                Record(ChangeKind.Moved, destination, destination.Inside, source.Inside, entry);

            }

            return Entry(destination, To, entry);

        }

        #endregion


        #region CopyAsync           (From, To, Overwrite, Recursive, ...)

        /// <summary>
        /// A copy of the file or directory under another path - anywhere, also
        /// into another mount: a copy that fails halfway leaves the original as
        /// it was. A directory comes with what is in it only when the copy is
        /// to be recursive; files keep their time of change.
        /// </summary>
        /// <param name="From">What is copied.</param>
        /// <param name="To">Where the copy goes.</param>
        /// <param name="Overwrite">Whether what is there already is removed first - a directory with all in it.</param>
        /// <param name="Recursive">Whether a directory is copied with what is in it, or as an empty one.</param>
        /// <param name="CancellationToken">Stops the copy where it is.</param>
        /// <returns>The copy, and whether something was replaced by it.</returns>
        public async ValueTask<(FileEntry Entry, Boolean Replaced)> CopyAsync(VirtualPath        From,
                                                                              VirtualPath        To,
                                                                              Boolean            Overwrite,
                                                                              Boolean            Recursive,
                                                                              CancellationToken  CancellationToken = default)
        {

            if (To.StartsWith(From))
                throw new VirtualFileSystemException(VirtualFileSystemError.InvalidPath,
                                                     To == From
                                                         ? $"'{From}' cannot be copied onto itself."
                                                         : $"'{From}' cannot be copied into itself.");

            var source  = Resolve(From) switch {
                              Stored stored  => stored,
                              _              => throw new VirtualFileSystemException(VirtualFileSystemError.AccessDenied, $"'{From}' is a directory of Mimir's own, and cannot be copied.")
                          };

            var target  = ResolveForCreate(To, $"copy '{From.Name}' into");

            if (target is Synthetic || target is Stored { IsStorageRoot: true })
                throw new VirtualFileSystemException(VirtualFileSystemError.AccessDenied, $"'{To}' is {What(target)}, and cannot be replaced.");

            var destination  = Writable(target, "copy things into");
            var original     = await Shown(source, () => source.Storage.StatAsync(source.Inside, CancellationToken)).ConfigureAwait(false)
                                   ?? throw NotFound(From);
            var existing     = await Shown(destination, () => destination.Storage.StatAsync(destination.Inside, CancellationToken)).ConfigureAwait(false);

            if (existing is not null && !Overwrite)
                throw new VirtualFileSystemException(VirtualFileSystemError.AlreadyExists, $"There is something at '{To}' already.");

            RequireUnlocked(destination, Descendants: true, Membership: true);

            using var gate = await fileSystem.Gates.EnterAsync(Key(destination), CancellationToken).ConfigureAwait(false);

            #region What fits, where the copy goes into the private directory of a login with a quota

            var tracked  = QuotaFor(destination) is not null;
            var removed  = 0L;

            if (tracked)
            {

                var size  = original.IsDirectory && !Recursive
                                ? 0
                                : await Quotas.SizeAsync(source.Storage, source.Inside, CancellationToken).ConfigureAwait(false);

                removed   = existing is not null
                                ? await Quotas.SizeAsync(destination.Storage, destination.Inside, CancellationToken).ConfigureAwait(false)
                                : 0;

                await RequireRoom(destination, To, size - removed, CancellationToken).ConfigureAwait(false);

            }

            #endregion

            if (existing is not null)
            {
                await Shown(destination, async () => { await fileSystem.Versions.DeleteAsync(destination.Storage, destination.Inside, Recursive: true, existing, Account.Login, CancellationToken).ConfigureAwait(false); return true; }).ConfigureAwait(false);
                fileSystem.Locks.Release(destination.Storage, destination.Inside);
                Record(ChangeKind.Removed, destination, destination.Inside, null, existing);
            }

            var copied  = 0L;
            var copy    = await CopyStored(source, source.Inside, original, destination, destination.Inside, Recursive, made => copied += made, CancellationToken).ConfigureAwait(false);

            if (tracked)
                fileSystem.Quotas.Adjust(Account.Login, copied - removed);

            return (Entry(destination, To, copy), existing is not null);

        }

        private async ValueTask<StorageEntry> CopyStored(Stored             Source,
                                                         VirtualPath        From,
                                                         StorageEntry       What,
                                                         Stored             Destination,
                                                         VirtualPath        To,
                                                         Boolean            Recursive,
                                                         Action<Int64>      Copied,
                                                         CancellationToken  CancellationToken)
        {

            if (!What.IsDirectory)
            {

                await using (var content = await Shown(Source, () => Source.Storage.OpenReadAsync(From, CancellationToken)).ConfigureAwait(false))
                    await Shown(Destination, () => Destination.Storage.WriteAsync(To, content, Overwrite: false, CancellationToken: CancellationToken)).ConfigureAwait(false);

                var file = await Shown(Destination, () => Destination.Storage.SetLastModifiedAsync(To, What.LastModified, CancellationToken)).ConfigureAwait(false);

                fileSystem.Hashes.Carry(Source.Storage, From, What, Destination.Storage, To, file);
                Copied(file.Length);
                Record(ChangeKind.Created, Destination, To, null, file);

                return file;

            }

            var made = await Shown(Destination, () => Destination.Storage.CreateDirectoryAsync(To, CancellationToken)).ConfigureAwait(false);

            Record(ChangeKind.Created, Destination, To, null, made);

            if (!Recursive)
                return made;

            foreach (var child in await Shown(Source, () => Source.Storage.ListAsync(From, CancellationToken)).ConfigureAwait(false))
                await CopyStored(Source, From.Combine(child.Name), child, Destination, To.Combine(child.Name), Recursive, Copied, CancellationToken).ConfigureAwait(false);

            return made;

        }

        #endregion

        #region SetLastModifiedAsync(Path, LastModified, ...)

        /// <summary>
        /// The file or directory with the given time of its last change - the
        /// one it had where it came from.
        /// </summary>
        public async ValueTask<FileEntry> SetLastModifiedAsync(VirtualPath        Path,
                                                               DateTimeOffset     LastModified,
                                                               CancellationToken  CancellationToken = default)
        {

            var stored = Writable(Resolve(Path), "change");

            RequireUnlocked(stored, Descendants: false, Membership: false);

            var before  = await stored.Storage.StatAsync(stored.Inside, CancellationToken).ConfigureAwait(false);
            var entry   = await Shown(stored, () => stored.Storage.SetLastModifiedAsync(stored.Inside, LastModified, CancellationToken)).ConfigureAwait(false);

            // The same content at another time: the hash stays what it was.
            if (before is not null)
                fileSystem.Hashes.Carry(stored.Storage, stored.Inside, before, stored.Storage, stored.Inside, entry);

            Record(ChangeKind.Changed, stored, stored.Inside, null, entry);

            return Entry(stored, Path, entry);

        }

        #endregion

        #region HashAsync           (File, ...)

        /// <summary>
        /// The SHA-256 of the file's content, as 64 lower-case hex digits: the
        /// one Mimir knows, or one it reads the whole file for now.
        /// </summary>
        public async ValueTask<String> HashAsync(VirtualPath        File,
                                                 CancellationToken  CancellationToken = default)
        {

            if (Resolve(File) is not Stored stored)
                throw new VirtualFileSystemException(VirtualFileSystemError.IsADirectory, $"'{File}' is a directory, not a file.");

            var entry = await Shown(stored, () => stored.Storage.StatAsync(stored.Inside, CancellationToken)).ConfigureAwait(false)
                            ?? throw NotFound(File);

            if (entry.IsDirectory)
                throw new VirtualFileSystemException(VirtualFileSystemError.IsADirectory, $"'{File}' is a directory, not a file.");

            return await Shown(stored, () => fileSystem.Hashes.ComputeAsync(stored.Storage, stored.Inside, entry, CancellationToken)).ConfigureAwait(false);

        }

        #endregion

        #region QuotaAsync          ()

        /// <summary>
        /// How much the login may keep in its private directory - null for as
        /// much as the disk holds - and how much it keeps.
        /// </summary>
        public async ValueTask<(Int64? Quota, Int64 Used)> QuotaAsync(CancellationToken CancellationToken = default)
        {

            var account = fileSystem.Accounts.Find(Account.Login)
                              ?? throw new VirtualFileSystemException(VirtualFileSystemError.AccessDenied, $"There is no login '{Account.Login}' any more.");

            return (account.Quota, await fileSystem.Quotas.UsedAsync(account.Login, CancellationToken).ConfigureAwait(false));

        }

        #endregion

        #region ChangesSince        (Cursor, Max = 1000)

        /// <summary>
        /// What changed after the cursor, as this login sees it - at most about
        /// the given number of changes: the changes of one step are never cut
        /// apart. Without a cursor, none, and the cursor to start from.
        /// </summary>
        /// <param name="Cursor">Where the client is; null for nowhere yet.</param>
        /// <param name="Max">About how many changes at most.</param>
        public ChangesPage ChangesSince(String?  Cursor,
                                        Int32    Max = 1000)
        {

            var journal = fileSystem.Journal;

            if (Cursor is null)
                return new ChangesPage(journal.Cursor, [], More: false, Reset: false);

            if (!journal.TryParse(Cursor, out var after))
                throw new ArgumentException($"'{Cursor}' is no cursor.", nameof(Cursor));

            var expired  = true;
            var entries  = after >= 0
                               ? journal.Since(after, out expired)
                               : [];

            if (expired)
                return new ChangesPage(journal.Cursor, [], More: false, Reset: true);

            var account  = fileSystem.Accounts.Find(Account.Login);
            var changes  = new List<FileChange>();
            var last     = after;
            var more     = false;

            if (account is null)
                return new ChangesPage(journal.Format(entries.Count > 0 ? entries[^1].Sequence : after), [], More: false, Reset: false);

            var places   = Places(account);

            foreach (var entry in entries)
            {

                if (changes.Count >= Max)
                {
                    more = true;
                    break;
                }

                changes.AddRange(Seen(entry, account, places));
                last = entry.Sequence;

            }

            return new ChangesPage(journal.Format(last), changes, more, Reset: false);

        }

        /// <summary>
        /// Done once something changed after the cursor - for anybody: the
        /// change may still be none this login sees.
        /// </summary>
        public Task WaitForChangesAsync(String             Cursor,
                                        CancellationToken  CancellationToken)
        {

            var journal = fileSystem.Journal;

            return journal.TryParse(Cursor, out var after) && after >= 0
                       ? journal.WaitAsync(after, CancellationToken)
                       : Task.CompletedTask;

        }

        /// <summary>
        /// Where this login sees its storages: its private directory, and the
        /// mounts it may read.
        /// </summary>
        private (IStorage Storage, VirtualPath ShownAt, Access Access, FileEntryKind RootKind)[] Places(Account Account)

            => [ (fileSystem.HomeOf(Account.Login), home, Access.Write, FileEntryKind.Home),
                 .. Visible(Account).Select(visible => (fileSystem.StorageOf(visible.Mount), visible.Mount.Path, visible.Access, FileEntryKind.Mount)) ];

        /// <summary>
        /// Where this login sees its storages, as it is now: its private
        /// directory, and the mounts it may read - for the sync feed.
        /// </summary>
        internal (IStorage Storage, VirtualPath ShownAt, Access Access)[] SyncPlaces()

            => fileSystem.Accounts.Find(Account.Login) is Account account
                   ? [ .. Places(account).Select(place => (place.Storage, place.ShownAt, place.Access)) ]
                   : [];

        /// <summary>
        /// One change of the journal, as this login sees it: once for every
        /// place it sees it in - none, where it sees it nowhere.
        /// </summary>
        private IEnumerable<FileChange> Seen(JournalEntry                                                                        Entry,
                                             Account                                                                             Account,
                                             (IStorage Storage, VirtualPath ShownAt, Access Access, FileEntryKind RootKind)[]   Places)
        {

            var cursor = fileSystem.Journal.Format(Entry.Sequence);

            if (Entry.Kind == ChangeKind.Rescan)
            {
                if (Entry.RescanFor is "" || Entry.RescanFor == Account.Login)
                    yield return new FileChange(cursor, ChangeKind.Rescan, VirtualPath.Root, null, null, null, Entry.Time);
                yield break;
            }

            foreach (var place in Places)
            {

                var to    = StorageKeys.Locate(Entry.Storage!, Entry.Inside, place.Storage);
                var from  = Entry.From is VirtualPath was
                                ? StorageKeys.Locate(Entry.Storage!, was, place.Storage)
                                : null;

                VirtualPath? none = null;

                var (kind, path, moved) = Entry.Kind switch {
                                              ChangeKind.Moved when to is not null && from is not null  => (ChangeKind.Moved,   to,   from),
                                              ChangeKind.Moved when to is not null                      => (ChangeKind.Created, to,   none),
                                              ChangeKind.Moved when from is not null                    => (ChangeKind.Removed, from, none),
                                              ChangeKind.Moved                                          => (ChangeKind.Moved,   none, none),
                                              _                                                         => (Entry.Kind,         to,   none)
                                          };

                if (path is null)
                    continue;

                var shown  = place.ShownAt.Append(path.Value);
                var entry  = kind != ChangeKind.Removed && Entry.Entry is StorageEntry stored
                                 ? new FileEntry(shown,
                                                 stored.IsDirectory,
                                                 stored.Length,
                                                 stored.LastModified,
                                                 CanWrite:   place.Access == Access.Write,
                                                 CanRemove:  place.Access == Access.Write && shown != place.ShownAt,
                                                 Kind:       shown == place.ShownAt
                                                                 ? place.RootKind
                                                                 : stored.IsDirectory
                                                                       ? FileEntryKind.Directory
                                                                       : FileEntryKind.File) {
                                       Sha256 = Entry.Sha256
                                   }
                                 : null;

                yield return new FileChange(cursor,
                                            kind,
                                            shown,
                                            moved is VirtualPath old ? place.ShownAt.Append(old) : null,
                                            entry,
                                            Entry.Login,
                                            Entry.Time);

            }

        }

        #endregion

        #region CheckMayChange      (Path)

        /// <summary>
        /// Nothing, where the login may change what is at the path as it is
        /// now - write there, and give the tokens of the locks on it; the
        /// reason why not otherwise.
        /// </summary>
        public void CheckMayChange(VirtualPath Path)
        {

            var stored = Writable(Resolve(Path), "change");

            RequireUnlocked(stored, Descendants: false, Membership: false);

        }

        #endregion


        #region LocksOn             (Path)

        /// <summary>
        /// The locks that cover the path: on it, or on a directory above it
        /// that has everything below locked.
        /// </summary>
        public IReadOnlyList<ResourceLock> LocksOn(VirtualPath Path)
        {

            try
            {
                return Resolve(Path) is Stored stored
                           ? fileSystem.Locks.Covering(stored.Storage, stored.Inside)
                           : [];
            }
            catch (VirtualFileSystemException)
            {
                return [];
            }

        }

        #endregion

        #region LockAsync           (Path, Exclusive, Infinite, Owner, Timeout, ...)

        /// <summary>
        /// A new lock of this login on the path. Where there is nothing, an
        /// empty file is made there first (RFC 4918, Section 7.3).
        /// </summary>
        /// <returns>The lock, and whether the file was made for it.</returns>
        public async ValueTask<(ResourceLock Lock, Boolean Created)> LockAsync(VirtualPath        Path,
                                                                               Boolean            Exclusive,
                                                                               Boolean            Infinite,
                                                                               String?            Owner,
                                                                               TimeSpan           Timeout,
                                                                               CancellationToken  CancellationToken = default)
        {

            var created = false;

            if (ResolveForCreate(Path, $"lock '{Path.Name}' in") is Stored stored &&
                await stored.Storage.StatAsync(stored.Inside, CancellationToken).ConfigureAwait(false) is null)
            {
                await WriteAsync(Path, Stream.Null, Overwrite: false, CancellationToken).ConfigureAwait(false);
                created = true;
            }

            var target = Writable(Resolve(Path), "lock things");

            return (fileSystem.Locks.Acquire(target.Storage, target.Inside, Path, Account.Login, Exclusive, Infinite, Owner, Timeout),
                    created);

        }

        #endregion

        #region RefreshLock         (Path, Token, Timeout)

        /// <summary>
        /// The lock with the token, lasting anew - where it is this login's and
        /// covers the path; null otherwise.
        /// </summary>
        public ResourceLock? RefreshLock(VirtualPath  Path,
                                         String       Token,
                                         TimeSpan     Timeout)

            => LocksOn(Path).Any(held => held.Token == Token)
                   ? fileSystem.Locks.Refresh(Token, Account.Login, Timeout)
                   : null;

        #endregion

        #region Unlock              (Path, Token)

        /// <summary>
        /// The lock with the token ended. It has to cover the path, and to be
        /// this login's.
        /// </summary>
        public void Unlock(VirtualPath  Path,
                           String       Token)
        {

            var held = LocksOn(Path).FirstOrDefault(held => held.Token == Token)
                           ?? throw new VirtualFileSystemException(VirtualFileSystemError.NotFound, $"No lock with that token is on '{Path}'.");

            if (held.Login != Account.Login)
                throw new VirtualFileSystemException(VirtualFileSystemError.AccessDenied, $"The lock on '{held.Root}' is not yours.");

            fileSystem.Locks.Remove(Token);

        }

        #endregion


        #region (private) RequireUnlocked(Stored, Descendants, Membership)

        /// <summary>
        /// Locked, where a lock is in the way of the change and its token was
        /// not given, or was given by another login than the one that took it.
        /// </summary>
        /// <param name="Stored">What is to change.</param>
        /// <param name="Descendants">Whether what is below changes too - it is removed or moved.</param>
        /// <param name="Membership">Whether its directory changes - it is made, removed or moved.</param>
        private void RequireUnlocked(Stored   Stored,
                                     Boolean  Descendants,
                                     Boolean  Membership)
        {

            var locks       = fileSystem.Locks;
            var inTheWay    = locks.Covering(Stored.Storage, Stored.Inside).
                                  Concat(Descendants ? locks.Below     (Stored.Storage, Stored.Inside) : []).
                                  Concat(Membership  ? locks.OnParentOf(Stored.Storage, Stored.Inside) : []).
                                  FirstOrDefault(held => held.Login != Account.Login || !lockTokens.Contains(held.Token));

            if (inTheWay is not null)
                throw VirtualFileSystemException.About(VirtualFileSystemError.Locked,
                                                       "'{0}' is locked: '{1}' has a lock on '{2}'.",
                                                       Stored.Path, inTheWay.Login, inTheWay.Root);

        }

        #endregion

        #region (private) Resolve(Path) / ResolveForCreate(Path, Doing)

        /// <summary>
        /// What the path is in this view - or NotFound, also for what this
        /// login may not see.
        /// </summary>
        private Target Resolve(VirtualPath Path)
        {

            var account = fileSystem.Accounts.Find(Account.Login)
                              ?? throw new VirtualFileSystemException(VirtualFileSystemError.AccessDenied, $"There is no login '{Account.Login}' any more.");

            if (Path.StartsWith(home))
                return new Stored(Path,
                                  fileSystem.HomeOf(account.Login),
                                  Path.RelativeTo(home),
                                  home,
                                  Access.Write,
                                  FileEntryKind.Home);

            var visible = Visible(account);

            foreach (var (mount, access) in visible)
            {
                if (Path.StartsWith(mount.Path))
                    return new Stored(Path,
                                      fileSystem.StorageOf(mount),
                                      Path.RelativeTo(mount.Path),
                                      mount.Path,
                                      access,
                                      FileEntryKind.Mount);
            }

            if (Path.IsRoot || visible.Any(entry => entry.Mount.Path.StartsWith(Path)))
                return new Synthetic(Path);

            throw NotFound(Path);

        }

        /// <summary>
        /// What the path is, for something that is to be made there: where
        /// there is nothing, and the directory it would go into is one of
        /// Mimir's own, the answer is that nothing can go there - not that
        /// there is nothing.
        /// </summary>
        /// <param name="Path">Where something is to be made.</param>
        /// <param name="Doing">What is to be done there, with the name - "write 'a.txt' into" - for the words where its directory is not there.</param>
        private Target ResolveForCreate(VirtualPath  Path,
                                        String       Doing)
        {

            try
            {
                return Resolve(Path);
            }
            catch (VirtualFileSystemException e) when (e.Error == VirtualFileSystemError.NotFound && !Path.IsRoot)
            {

                Target parent;

                try
                {
                    parent = Resolve(Path.Parent);
                }
                catch (VirtualFileSystemException)
                {
                    throw VirtualFileSystemException.NoDirectory(Path.Parent, Doing);
                }

                if (parent is Synthetic)
                    throw new VirtualFileSystemException(VirtualFileSystemError.AccessDenied,
                                                         $"Nothing can be put into '{Path.Parent}', which holds only {(Path.Parent.IsRoot ? "'/home' and " : "")}mounts.");

                throw;

            }

        }

        #endregion

        #region (private static) Shown(Stored, Operation)

        /// <summary>
        /// What the storage does, and where it refuses, its refusal with the
        /// paths where this login sees them: a storage knows only its own
        /// "/notes", which is "/shared/notes" here.
        /// </summary>
        private static async ValueTask<T> Shown<T>(Stored                Stored,
                                                   Func<ValueTask<T>>    Operation)
        {

            try
            {
                return await Operation().ConfigureAwait(false);
            }
            catch (VirtualFileSystemException e)
            {

                var shown = e.Below(Stored.ShownAt);

                if (ReferenceEquals(shown, e))
                    throw;

                throw shown;

            }

        }

        #endregion

        #region (private) Visible(Account)

        /// <summary>
        /// The mounts the login may see, with what it may do there.
        /// </summary>
        private (Mount Mount, Access Access)[] Visible(Account Account)

            => [ .. fileSystem.Mounts.All.Select(mount => (mount, access: mount.AccessFor(Account))).
                                         Where (entry => entry.access != Access.None) ];

        #endregion

        #region (private) Writable(Target, Doing) / Removable(Target, Doing)

        private static Stored Writable(Target  Target,
                                       String  Doing)

            => Target switch {

                   Synthetic synthetic
                       => throw new VirtualFileSystemException(VirtualFileSystemError.AccessDenied,
                                                               $"'{synthetic.Path}' is a directory of Mimir's own: nothing can be done with it."),

                   Stored { MayWrite: false } stored
                       => throw new VirtualFileSystemException(VirtualFileSystemError.AccessDenied,
                                                               $"You may read '{stored.ShownAt}', and not {Doing} there."),

                   Stored stored
                       => stored,

                   _   => throw new InvalidOperationException()

               };

        private static Stored Removable(Target  Target,
                                        String  Doing)
        {

            var stored = Writable(Target, Doing);

            if (stored.IsStorageRoot)
                throw new VirtualFileSystemException(VirtualFileSystemError.AccessDenied, $"'{stored.Path}' is {What(stored)}, and cannot be {(Doing == "move" ? "moved" : "removed")}.");

            return stored;

        }

        private static String What(Target Target)

            => Target switch {
                   Stored { RootKind: FileEntryKind.Home }  => "your private directory",
                   Stored                                   => "a mount point",
                   _                                        => "a directory of Mimir's own"
               };

        #endregion

        #region (private) ListVirtual(Directory, ...)

        /// <summary>
        /// What is in a directory of Mimir's own: "/home" in the root, and the
        /// next name along every visible mount below it.
        /// </summary>
        private async ValueTask<IReadOnlyList<FileEntry>> ListVirtual(VirtualPath        Directory,
                                                                      CancellationToken  CancellationToken)
        {

            var account  = fileSystem.Accounts.Find(Account.Login)!;
            var entries  = new Dictionary<String, FileEntry>(StringComparer.Ordinal);

            if (Directory.IsRoot)
                entries[VirtualFileSystem.HomeName] = await StatAsync(home, CancellationToken).ConfigureAwait(false);

            foreach (var (mount, access) in Visible(account))
            {

                if (!mount.Path.StartsWith(Directory) || mount.Path == Directory)
                    continue;

                var name   = mount.Path.Segments[Directory.Depth];
                var child  = Directory.Combine(name);

                if (child != mount.Path)
                {
                    entries.TryAdd(name, VirtualDirectory(child));
                    continue;
                }

                // A mount whose directory is not there is listed all the same:
                // a sync client that no longer sees a folder deletes its copy.
                var storage  = fileSystem.StorageOf(mount);
                var stat     = storage.IsAvailable
                                   ? await TryStat(storage, CancellationToken).ConfigureAwait(false)
                                   : null;

                entries[name] = new FileEntry(child,
                                              IsDirectory:   true,
                                              Length:        0,
                                              LastModified:  stat?.LastModified ?? DateTimeOffset.UnixEpoch,
                                              CanWrite:      access == Access.Write && stat is not null,
                                              CanRemove:     false,
                                              Kind:          FileEntryKind.Mount);

            }

            return [ .. entries.Values.OrderBy(entry => entry.Name, StringComparer.Ordinal) ];

        }

        private static async ValueTask<StorageEntry?> TryStat(IStorage           Storage,
                                                              CancellationToken  CancellationToken)
        {

            try
            {
                return await Storage.StatAsync(VirtualPath.Root, CancellationToken).ConfigureAwait(false);
            }
            catch (VirtualFileSystemException)
            {
                return null;
            }

        }

        #endregion

        #region (private) Check(Precondition, Stored, Path, Current)

        /// <summary>
        /// PreconditionFailed, with the precondition's own words, where it does
        /// not hold for what is there.
        /// </summary>
        private void Check(Precondition   Precondition,
                           Stored         Stored,
                           VirtualPath    Path,
                           StorageEntry?  Current)
        {

            if (Precondition(Current is not null ? Entry(Stored, Path, Current) : null) is String why)
                throw new VirtualFileSystemException(VirtualFileSystemError.PreconditionFailed, why);

        }

        #endregion

        #region (private) QuotaFor(Stored) / RequireRoom(...) / QuotaError(...)

        /// <summary>
        /// The quota of this login, where the path is in its private directory
        /// and it has one; null otherwise.
        /// </summary>
        private Int64? QuotaFor(Stored Stored)

            => Stored.RootKind == FileEntryKind.Home
                   ? fileSystem.Accounts.Find(Account.Login)?.Quota
                   : null;

        /// <summary>
        /// QuotaExceeded, where so many bytes more would not fit into what
        /// the login may keep. Less than it keeps now is always fine: a login
        /// above a quota made smaller may still replace and remove.
        /// </summary>
        private async ValueTask RequireRoom(Stored             Stored,
                                            VirtualPath        Path,
                                            Int64              Growth,
                                            CancellationToken  CancellationToken)
        {

            if (Growth <= 0 || QuotaFor(Stored) is not Int64 quota)
                return;

            var used = await fileSystem.Quotas.UsedAsync(Account.Login, CancellationToken).ConfigureAwait(false);

            if (used + Growth > quota)
                throw QuotaError(Path, quota, used);

        }

        private VirtualFileSystemException QuotaError(VirtualPath  Path,
                                                      Int64        Quota,
                                                      Int64        Used)

            => new (VirtualFileSystemError.QuotaExceeded,
                    $"'{Path}' does not fit: '{Account.Login}' may keep {Sizes.Format(Quota)} in /home, and {Sizes.Format(Used)} of it are used.");

        #endregion

        #region (private) Key(Stored) / Record(Kind, Stored, Inside, From, Entry)

        private static String Key(Stored Stored)

            => StorageKeys.Key(Stored.Storage, Stored.Inside);

        /// <summary>
        /// The change, into the journal - with the SHA-256 of a file, where it
        /// is known.
        /// </summary>
        private void Record(ChangeKind     Kind,
                            Stored         Stored,
                            VirtualPath    Inside,
                            VirtualPath?   From,
                            StorageEntry?  Entry)

            => fileSystem.Journal.Record(Kind,
                                         Account.Login,
                                         Stored.Storage,
                                         Inside,
                                         From,
                                         Entry,
                                         Entry is { IsDirectory: false }
                                             ? fileSystem.Hashes.Find(Stored.Storage, Inside, Entry)
                                             : null);

        #endregion

        #region (private) Entry(...) / VirtualDirectory(...) / NotFound(...)

        private FileEntry Entry(Stored        Stored,
                                VirtualPath   Path,
                                StorageEntry  Entry)

            => new (Path,
                    Entry.IsDirectory,
                    Entry.Length,
                    Entry.LastModified,
                    CanWrite:   Stored.MayWrite,
                    CanRemove:  Stored.MayWrite && Path != Stored.ShownAt,
                    Kind:       Path == Stored.ShownAt
                                    ? Stored.RootKind
                                    : Entry.IsDirectory
                                          ? FileEntryKind.Directory
                                          : FileEntryKind.File) {
                   Sha256 = Entry.IsDirectory
                                ? null
                                : fileSystem.Hashes.Find(Stored.Storage, Path.RelativeTo(Stored.ShownAt), Entry)
               };

        private static FileEntry VirtualDirectory(VirtualPath Path)

            => new (Path,
                    IsDirectory:   true,
                    Length:        0,
                    LastModified:  DateTimeOffset.UnixEpoch,
                    CanWrite:      false,
                    CanRemove:     false,
                    Kind:          FileEntryKind.Virtual);

        private static VirtualFileSystemException NotFound(VirtualPath Path)

            => new (VirtualFileSystemError.NotFound, $"There is nothing at '{Path}'.");

        #endregion

    }

}
