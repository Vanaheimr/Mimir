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
    /// behind the client's back.
    /// </para>
    /// </remarks>
    public sealed class FileSystemView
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

        private readonly VirtualFileSystem fileSystem;

        #endregion

        #region Properties

        /// <summary>
        /// The login this is the view of, as it was when the view was made.
        /// </summary>
        public Account  Account    { get; }

        #endregion

        #region Constructor(s)

        internal FileSystemView(VirtualFileSystem  FileSystem,
                                Account            Account)
        {

            this.fileSystem  = FileSystem;
            this.Account     = Account;

        }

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
        public async ValueTask<FileEntry> WriteAsync(VirtualPath        File,
                                                     Stream             Content,
                                                     Boolean            Overwrite,
                                                     CancellationToken  CancellationToken = default)
        {

            var stored = Writable(ResolveForCreate(File, $"write '{File.Name}' into"), "write");

            if (stored.IsStorageRoot)
                throw new VirtualFileSystemException(VirtualFileSystemError.IsADirectory, $"'{File}' is a directory, not a file.");

            var entry = await Shown(stored, () => stored.Storage.WriteAsync(stored.Inside, Content, Overwrite, CancellationToken)).ConfigureAwait(false);

            return Entry(stored, File, entry);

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
            var entry  = await Shown(stored, () => stored.Storage.CreateDirectoryAsync(stored.Inside, CancellationToken)).ConfigureAwait(false);

            return Entry(stored, Directory, entry);

        }

        #endregion

        #region DeleteAsync         (Path, Recursive, ...)

        /// <summary>
        /// The file or directory gone; a directory with what is in it only when
        /// it is to be recursive.
        /// </summary>
        public async ValueTask DeleteAsync(VirtualPath        Path,
                                           Boolean            Recursive,
                                           CancellationToken  CancellationToken = default)
        {

            var stored = Removable(Resolve(Path), "remove");

            await Shown(stored, async () => { await stored.Storage.DeleteAsync(stored.Inside, Recursive, CancellationToken).ConfigureAwait(false); return true; }).ConfigureAwait(false);

        }

        #endregion

        #region MoveAsync           (From, To, Overwrite, ...)

        /// <summary>
        /// The file or directory under another path, within the same mount or
        /// the private directory. Only a file replaces another, and only when
        /// it is to overwrite.
        /// </summary>
        public async ValueTask<FileEntry> MoveAsync(VirtualPath        From,
                                                    VirtualPath        To,
                                                    Boolean            Overwrite,
                                                    CancellationToken  CancellationToken = default)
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

            var entry = await Shown(source, () => source.Storage.MoveAsync(source.Inside, destination.Inside, Overwrite, CancellationToken)).ConfigureAwait(false);

            return Entry(destination, To, entry);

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

        #region (private static) Entry(...) / VirtualDirectory(...) / NotFound(...)

        private static FileEntry Entry(Stored        Stored,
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
                                          : FileEntryKind.File);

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
