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

#region Usings

using System.Collections.Concurrent;

using org.GraphDefined.Vanaheimr.Hermod.SSH.SFTP;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// The virtual file system as one login sees it, over SFTP - one of these
    /// for every SFTP session.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Everything goes through the login's <see cref="FileSystemView"/>, asked
    /// anew for every request: what the login may see and change is what it
    /// may over HTTP and WebDAV, and a lock taken over WebDAV holds here too -
    /// SFTP has no lock tokens to give along.
    /// </para>
    /// <para>
    /// A file opened for writing is written to a place of its own next to it
    /// (<see cref="FileSystemView.OpenWriteAsync"/>), in whatever order the
    /// client writes, and becomes the file when the client closes it - all of
    /// it at once. Until then everybody else reads what the file was before. A
    /// session that ends with a file still open - the connection gone, the
    /// session ended - throws away what was not closed.
    /// </para>
    /// <para>
    /// The session itself sees the file as far as it is written: STAT, OPEN and
    /// READDIR show it, all its handles share it, and it can be renamed and
    /// removed. sshfs needs that, which is one session for all programs of a
    /// machine, and sends the CLOSE after the program's close() has returned:
    /// whatever the next program asks may arrive before it.
    /// </para>
    /// <para>
    /// A relative path is taken from <see cref="StartDirectory"/>, the login's
    /// private directory, where a client begins.
    /// </para>
    /// </remarks>
    public sealed class MimirSftpFileSystem : ISftpFileSystem, IAsyncDisposable
    {

        #region (private classes) Handles

        private abstract class Handle
        { }

        private sealed class ReadHandle(VirtualPath Path, Stream Content) : Handle
        {
            public VirtualPath  Path     { get; } = Path;
            public Stream       Content  { get; } = Content;
        }

        /// <summary>
        /// A handle on a file this session is writing - one to write, or one to
        /// read opened meanwhile.
        /// </summary>
        private sealed class DraftHandle(Draft Draft) : Handle
        {
            public Draft    Draft       { get; } = Draft;
            public Boolean  Writing     { get; init; }
            public Boolean  Readable    { get; init; }
            public Boolean  Append      { get; init; }

            /// <summary>The number of the last change made through this handle; 0 for none.</summary>
            public Int64    LastChange  { get; set; }
        }

        private sealed class DirectoryHandle(IReadOnlyList<FileEntry> Entries) : Handle
        {
            public IReadOnlyList<FileEntry>  Entries  { get; } = Entries;
            public Int32                     Next     { get; set; }
        }

        #endregion

        #region (private class)   Draft

        /// <summary>
        /// A file this session is writing, shared by all its handles on it.
        /// </summary>
        /// <remarks>
        /// What is written is in <see cref="Staged"/>. Once it became the file
        /// while a handle is still open, there is none, and only the next change
        /// makes a new one from the file - as long as it is still the one with
        /// this <see cref="ETag"/>. Until then handles that only read have it
        /// open in <see cref="Stored"/>, and those that write do not: on
        /// Windows an open file keeps its directory from being renamed.
        /// </remarks>
        private sealed class Draft(VirtualPath Path)
        {

            public VirtualPath      Path            { get; set; } = Path;
            public StagedWrite?     Staged          { get; set; }
            public Stream?          Stored          { get; set; }

            public Int32            Writers         { get; set; }
            public Int32            Readers         { get; set; }

            /// <summary>Whether everybody else sees a file there: one that was there before, or what was closed since.</summary>
            public Boolean          Existed         { get; set; }

            /// <summary>Whether it must not replace a file somebody else made meanwhile.</summary>
            public Boolean          Exclusive       { get; set; }

            /// <summary>Whether it was removed or replaced within this session: nothing of it is kept.</summary>
            public Boolean          Removed         { get; set; }

            /// <summary>The number of changes so far.</summary>
            public Int64            Changes         { get; private set; }

            /// <summary>The last change made by the path, not through a handle: whoever closes next answers for it.</summary>
            public Int64            ChangeByPath    { get; private set; }

            /// <summary>Up to which change nothing is left to be done: it became the file, or was cut away.</summary>
            public Int64            Settled         { get; set; }

            public DateTimeOffset   LastModified    { get; set; }

            /// <summary>The ETag of the file it became last: another one there is somebody else's.</summary>
            public String?          ETag            { get; set; }

            /// <summary>The time of the last change the client asked for.</summary>
            public DateTimeOffset?  ModifyTime      { get; set; }

            public Int64            RoomUpTo        { get; set; }


            /// <summary>What is in it, where it is open; null also where an error of the disk took it.</summary>
            public Stream? Content
                => Staged is null
                       ? Stored
                       : Staged.Content.CanRead ? Staged.Content : null;

            public void Changed(DraftHandle? Through)
            {

                Changes++;
                LastModified = DateTimeOffset.UtcNow;

                if (Through is null)
                    ChangeByPath        = Changes;
                else
                    Through.LastChange  = Changes;

            }

        }

        #endregion

        #region Data

        /// <summary>
        /// How far a file being written may grow before its room is asked for
        /// again, where its login has a quota.
        /// </summary>
        private const Int64 RoomStep = 1024 * 1024;

        /// <summary>
        /// Where a client begins, and a relative path is taken from: the login's
        /// private directory.
        /// </summary>
        public static readonly VirtualPath StartDirectory = VirtualPath.Root.Combine(VirtualFileSystem.HomeName);

        /// <summary>
        /// The most one READ answers with.
        /// </summary>
        public const Int32 MaxReadLength = 256 * 1024;

        /// <summary>
        /// The most entries one READDIR answers with.
        /// </summary>
        public const Int32 EntriesPerRead = 100;

        private const UInt32 fileMode               = 0x81A4;  // 0100644
        private const UInt32 readOnlyFileMode       = 0x8124;  // 0100444
        private const UInt32 directoryMode          = 0x41ED;  // 040755
        private const UInt32 readOnlyDirectoryMode  = 0x416D;  // 040555

        private readonly VirtualFileSystem                         fileSystem;
        private readonly ILogger                                   logger;
        private readonly Action?                                   ended;
        private readonly ConcurrentDictionary<String, Handle>      handles = new (StringComparer.Ordinal);
        private readonly ConcurrentDictionary<VirtualPath, Draft>  drafts  = new ();
        private          Int64                                     lastHandle;
        private          Int32                                     disposed;

        #endregion

        #region Properties

        /// <summary>
        /// The login whose session this is.
        /// </summary>
        public String  Login         { get; }

        /// <summary>
        /// How many files and directories the client has open now.
        /// </summary>
        public Int32   OpenHandles
            => handles.Count;

        #endregion

        #region Constructor(s)

        /// <summary>
        /// The virtual file system as the given login sees it.
        /// </summary>
        /// <param name="FileSystem">The virtual file system.</param>
        /// <param name="Login">The login.</param>
        /// <param name="Logger">Where to say what was changed.</param>
        /// <param name="Ended">Called once, when the session is over.</param>
        public MimirSftpFileSystem(VirtualFileSystem  FileSystem,
                                   String             Login,
                                   ILogger?           Logger  = null,
                                   Action?            Ended   = null)
        {

            this.fileSystem  = FileSystem;
            this.Login       = Login;
            this.logger      = Logger ?? NullLogger.Instance;
            this.ended       = Ended;

        }

        #endregion


        #region OpenAsync              (Path, Flags, ...)

        /// <inheritdoc/>
        public ValueTask<String> OpenAsync(String             Path,
                                           SftpOpenFlags      Flags,
                                           CancellationToken  CancellationToken = default)

            => Run(async () => {

                   var creating  = Flags.HasFlag(SftpOpenFlags.Create);
                   var file      = PathOf(Path, Creating: creating);
                   var view      = View();
                   var writing   = (Flags & (SftpOpenFlags.Write | SftpOpenFlags.Append | SftpOpenFlags.Create | SftpOpenFlags.Truncate)) != 0;

                   var draft     = await DraftAt(file, view, CancellationToken).ConfigureAwait(false);

                   if (draft is not null)
                       return Add(await Join(draft, Flags, writing, view, CancellationToken).ConfigureAwait(false));

                   if (!writing)
                       return Add(new ReadHandle(file, await view.OpenReadAsync(file, CancellationToken).ConfigureAwait(false)));

                   var existing = await StatOrNull(view, file, CancellationToken).ConfigureAwait(false);

                   if (existing is { IsDirectory: true })
                       throw new SftpException(SftpStatusCode.Failure, $"'{file}' is a directory, not a file.");

                   if (existing is null && !creating)
                       throw new SftpException(SftpStatusCode.NoSuchFile, $"There is nothing at '{file}'.");

                   var exclusive = creating && Flags.HasFlag(SftpOpenFlags.Exclusive);

                   if (existing is not null && exclusive)
                       throw new SftpException(SftpStatusCode.Failure, $"There is something at '{file}' already.");

                   var truncate  = Flags.HasFlag(SftpOpenFlags.Truncate);
                   var staged    = await view.OpenWriteAsync(file, KeepContent: existing is not null && !truncate, CancellationToken).ConfigureAwait(false);

                   draft = new Draft(file) {
                               Staged        = staged,
                               Writers       = 1,
                               Existed       = existing is not null,
                               Exclusive     = exclusive,
                               LastModified  = existing?.LastModified ?? DateTimeOffset.UtcNow,
                               ETag          = existing?.ETag
                           };

                   var handle = WriterOf(draft, Flags);

                   if (existing is null || truncate)
                       draft.Changed(handle);

                   drafts[file] = draft;

                   return Add(handle);

               });

        #endregion

        #region ReadAsync              (Handle, Offset, Length, ...)

        /// <inheritdoc/>
        public ValueTask<Byte[]> ReadAsync(String             Handle,
                                           Int64              Offset,
                                           Int32              Length,
                                           CancellationToken  CancellationToken = default)

            => Run(async () => {

                   var content = Find(Handle) switch {
                                     ReadHandle  read                    => read.Content,
                                     DraftHandle { Writing: false } read => read.Draft.Content ?? throw Gone(read.Draft),
                                     DraftHandle { Readable: true } both => both.Draft.Content ?? (await ToBeChanged(both.Draft, KeepContent: true, CancellationToken).ConfigureAwait(false)).Content,
                                     DraftHandle                         => throw new SftpException(SftpStatusCode.PermissionDenied, "The file was opened for writing only."),
                                     _                                   => throw new SftpException(SftpStatusCode.Failure, "That is a directory, not a file.")
                                 };

                   if (Offset < 0 || Length < 0)
                       throw new SftpException(SftpStatusCode.BadMessage, "The offset and the length must not be negative.");

                   if (Offset >= content.Length)
                       return [];

                   content.Position = Offset;

                   var buffer  = new Byte[(Int32) Math.Min(Math.Min(Length, MaxReadLength), content.Length - Offset)];
                   var filled  = 0;

                   while (filled < buffer.Length &&
                          await content.ReadAsync(buffer.AsMemory(filled), CancellationToken).ConfigureAwait(false) is var read and > 0)
                   {
                       filled += read;
                   }

                   return filled == buffer.Length
                              ? buffer
                              : buffer[..filled];

               });

        #endregion

        #region WriteAsync             (Handle, Offset, Data, ...)

        /// <inheritdoc/>
        public ValueTask WriteAsync(String                Handle,
                                    Int64                 Offset,
                                    ReadOnlyMemory<Byte>  Data,
                                    CancellationToken     CancellationToken = default)

            => Run(async () => {

                   if (Find(Handle) is not DraftHandle { Writing: true } write)
                       throw new SftpException(SftpStatusCode.PermissionDenied, "The file was not opened for writing.");

                   if (Offset < 0)
                       throw new SftpException(SftpStatusCode.BadMessage, "The offset must not be negative.");

                   var draft    = write.Draft;
                   var staged   = await ToBeChanged(draft, KeepContent: true, CancellationToken).ConfigureAwait(false);
                   var content  = staged.Content;

                   content.Position = write.Append ? content.Length : Offset;

                   // A file that would not fit stops here, not only when it is
                   // closed - asked again every MiB, and exactly on the close.
                   var end = Math.Max(content.Length, content.Position + Data.Length);

                   if (end > draft.RoomUpTo)
                   {
                       await staged.EnsureRoomAsync(end, CancellationToken).ConfigureAwait(false);
                       draft.RoomUpTo = end + RoomStep;
                   }

                   await content.WriteAsync(Data, CancellationToken).ConfigureAwait(false);

                   draft.Changed(write);

                   return true;

               });

        #endregion

        #region CloseAsync             (Handle, ...)

        /// <summary>
        /// The handle closed. What was written through it is the file now - with
        /// what other handles of this session wrote so far, where some are still
        /// open - or the close is refused and says why.
        /// </summary>
        public ValueTask CloseAsync(String             Handle,
                                    CancellationToken  CancellationToken = default)

            => Run(async () => {

                   if (!handles.TryRemove(Handle, out var handle))
                       throw new SftpException(SftpStatusCode.Failure, "There is no such handle.");

                   switch (handle)
                   {

                       case ReadHandle read:
                           await read.Content.DisposeAsync().ConfigureAwait(false);
                           break;

                       case DraftHandle { Writing: true } write:
                           try
                           {
                               await Commit(write, CancellationToken).ConfigureAwait(false);
                           }
                           finally
                           {
                               await Leave(write).ConfigureAwait(false);
                           }
                           break;

                       case DraftHandle reading:
                           await Leave(reading).ConfigureAwait(false);
                           break;

                   }

                   return true;

               });

        #endregion

        #region AbandonAsync           (Handle, ...)

        /// <summary>
        /// A handle the client did not close: what was not closed of a file
        /// being written is thrown away, and the file stays as it was.
        /// </summary>
        public async ValueTask AbandonAsync(String             Handle,
                                            CancellationToken  CancellationToken = default)
        {

            if (!handles.TryRemove(Handle, out var handle))
                return;

            switch (handle)
            {

                case ReadHandle read:
                    await read.Content.DisposeAsync().ConfigureAwait(false);
                    break;

                case DraftHandle left:
                    await Leave(left).ConfigureAwait(false);
                    if (left.Writing && left.Draft is { Writers: 0, Removed: false } draft && draft.Changes > draft.Settled)
                        logger.Log(LogLevel.Info, $"'{Login}' left {draft.Path} unfinished over SFTP; it stays as it was.");
                    break;

            }

        }

        #endregion

        #region OpenDirectoryAsync     (Path, ...)

        /// <inheritdoc/>
        public ValueTask<String> OpenDirectoryAsync(String             Path,
                                                    CancellationToken  CancellationToken = default)

            => Run(async () => {

                   var directory = PathOf(Path);

                   var entries  = await View().ListAsync(directory, CancellationToken).ConfigureAwait(false);
                   var written  = drafts.Values.Where(draft => draft.Staged is not null && draft.Path.Parent == directory).ToDictionary(draft => draft.Path.Name, StringComparer.Ordinal);

                   // The files this session is writing: as far as they have got.
                   if (written.Count > 0)
                       entries = [ .. entries.Where  (entry => !written.ContainsKey(entry.Name)).
                                              Concat (written.Values.Select(draft => new FileEntry(draft.Path, false, draft.Content?.Length ?? 0, draft.ModifyTime ?? draft.LastModified, true, true, FileEntryKind.File))).
                                              OrderBy(entry => entry.Name, StringComparer.Ordinal) ];

                   return Add(new DirectoryHandle(entries));

               });

        #endregion

        #region ReadDirectoryAsync     (Handle, ...)

        /// <inheritdoc/>
        public ValueTask<IReadOnlyList<SftpDirectoryEntry>> ReadDirectoryAsync(String             Handle,
                                                                               CancellationToken  CancellationToken = default)
        {

            if (Find(Handle) is not DirectoryHandle directory)
                throw new SftpException(SftpStatusCode.Failure, "That is not a directory being listed.");

            var batch = directory.Entries.Skip(directory.Next).Take(EntriesPerRead).ToArray();

            directory.Next += batch.Length;

            return ValueTask.FromResult<IReadOnlyList<SftpDirectoryEntry>>([ .. batch.Select(entry => new SftpDirectoryEntry(entry.Name, Attributes(entry))) ]);

        }

        #endregion

        #region StatAsync              (Path, ...)

        /// <inheritdoc/>
        public ValueTask<SftpFileAttributes> StatAsync(String             Path,
                                                       CancellationToken  CancellationToken = default)

            => Run(async () => {

                   var path  = PathOf(Path);
                   var view  = View();

                   // A file this session is writing: as far as it has got.
                   if (await DraftAt(path, view, CancellationToken).ConfigureAwait(false) is { Staged: not null } draft)
                   {

                       await view.StatAsync(path.Parent, CancellationToken).ConfigureAwait(false);

                       return new SftpFileAttributes {
                                  Size         = (draft.Content ?? throw Gone(draft)).Length,
                                  Permissions  = fileMode,
                                  ModifyTime   = draft.ModifyTime ?? draft.LastModified
                              };

                   }

                   return Attributes(await view.StatAsync(path, CancellationToken).ConfigureAwait(false));

               });

        #endregion

        #region MakeDirectoryAsync     (Path, ...)

        /// <inheritdoc/>
        public ValueTask MakeDirectoryAsync(String             Path,
                                            CancellationToken  CancellationToken = default)

            => Run(async () => {

                   var directory = PathOf(Path, Creating: true);

                   if (drafts.TryGetValue(directory, out var draft) && draft.Staged is not null)
                       throw new SftpException(SftpStatusCode.Failure, $"There is something at '{directory}' already.");

                   await View().CreateDirectoryAsync(directory, CancellationToken).ConfigureAwait(false);

                   logger.Log(LogLevel.Info, $"'{Login}' made the directory {directory} over SFTP.");

                   return true;

               });

        #endregion

        #region RemoveAsync            (Path, ...)

        /// <summary>
        /// The file gone - also one this session is still writing, of which
        /// nothing is kept then: a CLOSE that comes late does not bring it back.
        /// </summary>
        public ValueTask RemoveAsync(String             Path,
                                     CancellationToken  CancellationToken = default)

            => Run(async () => {

                   var file   = PathOf(Path);
                   var view   = View();
                   var draft  = await DraftAt(file, view, CancellationToken).ConfigureAwait(false);

                   // Where only this session knows the file, there is nothing to
                   // delete yet.
                   if (draft is not null && await StatOrNull(view, file, CancellationToken).ConfigureAwait(false) is null)
                       await view.RequireWritableAsync(file, CancellationToken).ConfigureAwait(false);

                   else
                   {

                       if ((await view.StatAsync(file, CancellationToken).ConfigureAwait(false)).IsDirectory)
                           throw new SftpException(SftpStatusCode.Failure, $"'{file}' is a directory - rmdir removes it, once it is empty.");

                       await view.DeleteAsync(file, Recursive: false, CancellationToken).ConfigureAwait(false);

                   }

                   if (draft is not null)
                       await Forget(draft).ConfigureAwait(false);

                   logger.Log(LogLevel.Info, $"'{Login}' removed {file} over SFTP.");

                   return true;

               });

        #endregion

        #region RemoveDirectoryAsync   (Path, ...)

        /// <inheritdoc/>
        public ValueTask RemoveDirectoryAsync(String             Path,
                                              CancellationToken  CancellationToken = default)

            => Run(async () => {

                   var directory  = PathOf(Path);
                   var view       = View();

                   if (!(await view.StatAsync(directory, CancellationToken).ConfigureAwait(false)).IsDirectory)
                       throw new SftpException(SftpStatusCode.Failure, $"'{directory}' is a file, not a directory.");

                   if (drafts.Values.Any(draft => draft.Staged is not null && draft.Path.StartsWith(directory)))
                       throw new SftpException(SftpStatusCode.Failure, $"'{directory}' is not empty.");

                   await view.DeleteAsync(directory, Recursive: false, CancellationToken).ConfigureAwait(false);

                   logger.Log(LogLevel.Info, $"'{Login}' removed the directory {directory} over SFTP.");

                   return true;

               });

        #endregion

        #region RenameAsync            (OldPath, NewPath, ...)

        /// <summary>
        /// Rename a file or directory - refused where something is at the new
        /// path already, as SFTP has it.
        /// </summary>
        public ValueTask RenameAsync(String             OldPath,
                                     String             NewPath,
                                     CancellationToken  CancellationToken = default)

            => Rename(OldPath, NewPath, Overwrite: false, CancellationToken);

        #endregion

        #region RenameReplacingAsync   (OldPath, NewPath, ...)

        /// <summary>
        /// Rename a file or directory, a file replacing the file at the new path
        /// in one step - <c>posix-rename@openssh.com</c>.
        /// </summary>
        public ValueTask RenameReplacingAsync(String             OldPath,
                                              String             NewPath,
                                              CancellationToken  CancellationToken = default)

            => Rename(OldPath, NewPath, Overwrite: true, CancellationToken);

        #endregion

        #region RealPathAsync          (Path, ...)

        /// <inheritdoc/>
        public ValueTask<String> RealPathAsync(String             Path,
                                               CancellationToken  CancellationToken = default)

            => Run(() => ValueTask.FromResult(PathOf(Path, Creating: true).ToString()));

        #endregion

        #region FlushAsync             (Handle, ...)

        /// <summary>
        /// What was written through the handle, on the disk - under the name of
        /// its own it has until the client closes the file.
        /// </summary>
        public ValueTask FlushAsync(String             Handle,
                                    CancellationToken  CancellationToken = default)

            => Find(Handle) is DraftHandle { Writing: true, Draft.Staged: StagedWrite staged }
                   ? staged.FlushAsync(CancellationToken)
                   : ValueTask.CompletedTask;

        #endregion

        #region LengthAsync            (Handle, ...)

        /// <inheritdoc/>
        public ValueTask<Int64?> LengthAsync(String             Handle,
                                             CancellationToken  CancellationToken = default)

            => ValueTask.FromResult(Find(Handle) switch {
                                        ReadHandle  read   => read. Content.       Length,
                                        DraftHandle draft  => draft.Draft.Content?.Length,
                                        _                  => (Int64?) null
                                    });

        #endregion

        #region IsSameFileAsync        (Handle, OtherHandle, ...)

        /// <inheritdoc/>
        public ValueTask<Boolean> IsSameFileAsync(String             Handle,
                                                  String             OtherHandle,
                                                  CancellationToken  CancellationToken = default)

            => ValueTask.FromResult(
                   Find(Handle)      is DraftHandle one &&
                   Find(OtherHandle) is DraftHandle other &&
                   ReferenceEquals(one.Draft, other.Draft)
               );

        #endregion

        #region SetAttributesAsync     (Path, Attributes, ...)

        /// <summary>
        /// The size of a file, and the time of the last change. Mimir keeps no
        /// owners, and no permissions but who may write: a change of the owner is
        /// refused, and then nothing of the request is done. A mode other than
        /// the one STAT tells is passed over where the login may write, and
        /// refused where it may not.
        /// </summary>
        public ValueTask SetAttributesAsync(String              Path,
                                            SftpFileAttributes  Attributes,
                                            CancellationToken   CancellationToken = default)

            => Run(async () => {

                   var path   = PathOf(Path);
                   var view   = View();
                   var draft  = await DraftAt(path, view, CancellationToken).ConfigureAwait(false);
                   var entry  = draft is null
                                    ? await view.StatAsync(path, CancellationToken).ConfigureAwait(false)
                                    : null;

                   if (Attributes.UserId is not null || Attributes.GroupId is not null)
                       throw new SftpException(SftpStatusCode.OpUnsupported, "Mimir keeps no owners.");

                   // Clients send the mode of the local file along unasked: "put -p"
                   // together with the time, which a refusal would lose, "scp -r" for
                   // every directory it makes, Midnight Commander for every file. A
                   // chmod looks the same as the last two, so it seems to work, too -
                   // STAT goes on telling the mode Mimir shows.
                   if (Attributes.Permissions is UInt32 permissions && entry is { CanWrite: false })
                   {

                       var shown = this.Attributes(entry).Permissions!.Value;

                       if ((permissions & 0xFFF) != (shown & 0xFFF))
                           throw new SftpException(SftpStatusCode.PermissionDenied, $"'{Login}' may not change '{path}'.");

                   }

                   if (Attributes.Size is Int64 size && (size < 0 || entry is { IsDirectory: true }))
                       throw new SftpException(SftpStatusCode.Failure, size < 0 ? "A size must not be negative." : $"'{path}' is a directory, which has no size to set.");

                   if (Attributes.Size is Int64 newSize)
                   {

                       if (draft is not null)
                       {

                           var closed = draft.Staged is null;

                           (await ToBeChanged(draft, KeepContent: newSize > 0, CancellationToken).ConfigureAwait(false)).Content.SetLength(newSize);
                           draft.Changed(null);

                           // Of a file that is closed it is done now, not only
                           // when the handle still open is closed, too.
                           if (closed)
                           {
                               await Store (draft, CancellationToken).ConfigureAwait(false);
                               await Reopen(draft).ConfigureAwait(false);
                           }

                       }

                       else if (entry!.Length != newSize)
                       {

                           await using var staged = await view.OpenWriteAsync(path, KeepContent: true, CancellationToken).ConfigureAwait(false);

                           staged.Content.SetLength(newSize);

                           await staged.CommitAsync(Overwrite: true, CancellationToken).ConfigureAwait(false);

                           logger.Log(LogLevel.Info, $"'{Login}' set the size of {path} to {newSize} bytes over SFTP.");

                       }

                   }

                   if ((Attributes.ModifyTime ?? Attributes.AccessTime) is DateTimeOffset modified)
                   {

                       // Kept for the moment the file is written; set now, it
                       // would be lost on the close.
                       if (draft?.Staged is not null)
                           draft.ModifyTime = modified;

                       else
                       {

                           var changed = await view.SetLastModifiedAsync(path, modified, CancellationToken).ConfigureAwait(false);

                           draft?.LastModified  = changed.LastModified;
                           draft?.ETag          = changed.ETag;

                       }

                   }

                   return true;

               });

        #endregion


        #region DisposeAsync()

        /// <summary>
        /// The session is over: what the client left open is let go of, files
        /// being written thrown away.
        /// </summary>
        public async ValueTask DisposeAsync()
        {

            if (Interlocked.Exchange(ref disposed, 1) == 1)
                return;

            foreach (var handle in handles.Keys.ToArray())
            {
                try
                {
                    await AbandonAsync(handle).ConfigureAwait(false);
                }
                catch
                {
                    // Letting go of the rest matters more.
                }
            }

            ended?.Invoke();

        }

        #endregion


        #region (private) DraftAt(Path, View, CancellationToken)

        /// <summary>
        /// The file this session is writing at the path, or null. One that is
        /// closed, though a handle on it is still open, is no longer this
        /// session's alone: where somebody else changed or removed it since,
        /// what is there now counts, and the open handle has lost its file.
        /// </summary>
        private async ValueTask<Draft?> DraftAt(VirtualPath        Path,
                                                FileSystemView     View,
                                                CancellationToken  CancellationToken)
        {

            if (!drafts.TryGetValue(Path, out var draft))
                return null;

            if (draft.Staged is not null
                    ? draft.Content is not null
                    : await IsStillThere(draft, View, CancellationToken).ConfigureAwait(false))
                return draft;

            drafts.TryRemove(new KeyValuePair<VirtualPath, Draft>(Path, draft));

            return null;

        }

        /// <summary>
        /// Whether the file at the path is the one the draft became.
        /// </summary>
        private static async ValueTask<Boolean> IsStillThere(Draft              Draft,
                                                             FileSystemView     View,
                                                             CancellationToken  CancellationToken)

            => await StatOrNull(View, Draft.Path, CancellationToken).ConfigureAwait(false) is { IsDirectory: false } entry &&
               entry.ETag == Draft.ETag;

        #endregion

        #region (private) Join(Draft, Flags, Writing, View, CancellationToken) / WriterOf(Draft, Flags)

        /// <summary>
        /// One more handle on a file this session is writing already.
        /// </summary>
        private async ValueTask<DraftHandle> Join(Draft              Draft,
                                                  SftpOpenFlags      Flags,
                                                  Boolean            Writing,
                                                  FileSystemView     View,
                                                  CancellationToken  CancellationToken)
        {

            if (!Writing)
            {

                // What is being written only this login has seen; that it may
                // still look into the directory is asked all the same.
                await View.StatAsync(Draft.Path.Parent, CancellationToken).ConfigureAwait(false);

                Draft.Readers++;

                await Reopen(Draft).ConfigureAwait(false);

                return new DraftHandle(Draft) { Readable = true };

            }

            if (Flags.HasFlag(SftpOpenFlags.Create) && Flags.HasFlag(SftpOpenFlags.Exclusive))
                throw new SftpException(SftpStatusCode.Failure, $"There is something at '{Draft.Path}' already.");

            await View.RequireWritableAsync(Draft.Path, CancellationToken).ConfigureAwait(false);

            var handle = WriterOf(Draft, Flags);

            if (Flags.HasFlag(SftpOpenFlags.Truncate))
            {

                (await ToBeChanged(Draft, KeepContent: false, CancellationToken).ConfigureAwait(false)).Content.SetLength(0);

                // What was written before is cut away: closing it makes nothing
                // the file, least of all the half of what comes now.
                Draft.Settled = Draft.Changes;
                Draft.Changed(handle);

            }

            Draft.Writers++;

            return handle;

        }

        private static DraftHandle WriterOf(Draft          Draft,
                                            SftpOpenFlags  Flags)

            => new (Draft) {
                   Writing   = true,
                   Readable  = Flags.HasFlag(SftpOpenFlags.Read),
                   Append    = Flags.HasFlag(SftpOpenFlags.Append)
               };

        #endregion

        #region (private) ToBeChanged(Draft, KeepContent, CancellationToken)

        /// <summary>
        /// Where to write the next change of the file - a new place, where what
        /// was written so far became the file already.
        /// </summary>
        /// <param name="Draft">The file.</param>
        /// <param name="KeepContent">Whether what is in it is needed.</param>
        /// <param name="CancellationToken">Stops the copying of what is in it.</param>
        private async ValueTask<StagedWrite> ToBeChanged(Draft              Draft,
                                                         Boolean            KeepContent,
                                                         CancellationToken  CancellationToken)
        {

            if (Draft.Staged is StagedWrite writing)
                return writing.Content.CanWrite
                           ? writing
                           : throw Gone(Draft);

            var view = View();

            // Somebody else's file is not written on, as if it were the one
            // this handle was opened on.
            if (Draft.Removed || !await IsStillThere(Draft, view, CancellationToken).ConfigureAwait(false))
                throw Gone(Draft);

            Draft.Staged    = await view.OpenWriteAsync(Draft.Path, KeepContent, CancellationToken).ConfigureAwait(false);
            Draft.RoomUpTo  = 0;

            await CloseStored(Draft).ConfigureAwait(false);

            return Draft.Staged;

        }

        #endregion

        #region (private) Commit(Handle, CancellationToken) / Store(Draft, CancellationToken)

        /// <summary>
        /// What was written through the handle, made the file.
        /// </summary>
        private async ValueTask Commit(DraftHandle        Handle,
                                       CancellationToken  CancellationToken)
        {

            var draft = Handle.Draft;

            if (draft.Removed)
                return;

            var view = View();

            if (Math.Max(Handle.LastChange, draft.ChangeByPath) > draft.Settled)
                await Store(draft, CancellationToken).ConfigureAwait(false);

            // Nothing was written, or another handle's close made it the file -
            // or that is still to come, and the time with it.
            else if (draft.ModifyTime is DateTimeOffset modified && draft.Existed && draft.Writers == 1)
                await view.SetLastModifiedAsync(draft.Path, modified, CancellationToken).ConfigureAwait(false);

        }

        /// <summary>
        /// All that was written so far, made the file.
        /// </summary>
        private async ValueTask Store(Draft              Draft,
                                      CancellationToken  CancellationToken)
        {

            var staged   = Draft.Staged ?? throw Gone(Draft);
            var written  = await staged.CommitAsync(Overwrite: !Draft.Exclusive, CancellationToken).ConfigureAwait(false);

            logger.Log(LogLevel.Info, $"'{Login}' {(Draft.Existed ? "replaced" : "uploaded")} {Draft.Path} over SFTP ({written.Length} bytes).");

            Draft.Staged        = null;
            Draft.Settled       = Draft.Changes;
            Draft.Existed       = true;
            Draft.Exclusive     = false;
            Draft.LastModified  = written.LastModified;
            Draft.ETag          = written.ETag;

            await staged.DisposeAsync().ConfigureAwait(false);

            if (Draft.ModifyTime is DateTimeOffset modified)
            {

                written = await View().SetLastModifiedAsync(Draft.Path, modified, CancellationToken).ConfigureAwait(false);

                Draft.LastModified  = written.LastModified;
                Draft.ETag          = written.ETag;
                Draft.ModifyTime    = null;

            }

        }

        #endregion

        #region (private) Leave(Handle) / Forget(Draft) / Reopen(Draft) / CloseStored(Draft) / Gone(Draft)

        /// <summary>
        /// The handle is gone; what nobody closed goes with the last writer.
        /// </summary>
        private async ValueTask Leave(DraftHandle Handle)
        {

            var draft = Handle.Draft;

            if (Handle.Writing)
                draft.Writers--;
            else
                draft.Readers--;

            if (draft.Writers == 0)
            {

                drafts.TryRemove(new KeyValuePair<VirtualPath, Draft>(draft.Path, draft));

                if (draft.Staged is StagedWrite staged)
                {
                    draft.Staged = null;
                    await staged.DisposeAsync().ConfigureAwait(false);
                }

            }

            if (draft.Readers == 0)
                await CloseStored(draft).ConfigureAwait(false);
            else
                await Reopen(draft).ConfigureAwait(false);

        }

        /// <summary>
        /// The file was removed or replaced within this session: nothing of it
        /// is kept, and handles still open have nothing to read or write.
        /// </summary>
        private async ValueTask Forget(Draft Draft)
        {

            Draft.Removed = true;
            drafts.TryRemove(new KeyValuePair<VirtualPath, Draft>(Draft.Path, Draft));

            if (Draft.Staged is StagedWrite staged)
            {
                Draft.Staged = null;
                await staged.DisposeAsync().ConfigureAwait(false);
            }

            await CloseStored(Draft).ConfigureAwait(false);

        }

        /// <summary>
        /// The file it became, for the handles that read it - where it is not to
        /// be had, they are told when they ask for it.
        /// </summary>
        private async ValueTask Reopen(Draft Draft)
        {

            if (Draft.Readers == 0 || Draft.Staged is not null || Draft.Stored is not null || Draft.Removed || !Draft.Existed)
                return;

            try
            {
                Draft.Stored = await View().OpenReadAsync(Draft.Path).ConfigureAwait(false);
            }
            catch (Exception e) when (e is VirtualFileSystemException or SftpException)
            { }

        }

        private static async ValueTask CloseStored(Draft Draft)
        {
            if (Draft.Stored is Stream stored)
            {
                Draft.Stored = null;
                await stored.DisposeAsync().ConfigureAwait(false);
            }
        }

        private static SftpException Gone(Draft Draft)

            => new (SftpStatusCode.Failure, $"'{Draft.Path}' was removed or replaced since it was opened.");

        #endregion

        #region (private) Rename(OldPath, NewPath, Overwrite, CancellationToken)

        private ValueTask Rename(String             OldPath,
                                 String             NewPath,
                                 Boolean            Overwrite,
                                 CancellationToken  CancellationToken)

            => Run(async () => {

                   var from  = PathOf(OldPath);
                   var to    = PathOf(NewPath, Creating: true);

                   var view      = View();
                   var moving    = drafts.Values.Where(draft => draft.Path.StartsWith(from)).ToArray();
                   var replaced  = from == to ? null : drafts.GetValueOrDefault(to);

                   if (replaced is not null && !Overwrite)
                       throw new SftpException(SftpStatusCode.Failure, $"There is something at '{to}' already.");

                   try
                   {

                       // What this session is writing there moves along, and so has
                       // to be there first: the CLOSE may only be late.
                       foreach (var draft in moving)
                           await Settle(draft, CancellationToken).ConfigureAwait(false);

                       await view.MoveAsync(from, to, Overwrite, CancellationToken).ConfigureAwait(false);

                       if (replaced is not null)
                           await Forget(replaced).ConfigureAwait(false);

                       foreach (var draft in moving)
                       {
                           drafts.TryRemove(draft.Path, out _);
                           draft.Path          = to.Append(draft.Path.RelativeTo(from));
                           drafts[draft.Path]  = draft;
                       }

                   }
                   finally
                   {
                       foreach (var draft in moving)
                           await Reopen(draft).ConfigureAwait(false);
                   }

                   logger.Log(LogLevel.Info, $"'{Login}' moved {from} to {to} over SFTP.");

                   return true;

               });

        #endregion

        #region (private) Settle(Draft, CancellationToken)

        /// <summary>
        /// All that was written so far the file, and nothing of it open: Windows
        /// moves no directory with an open file in it.
        /// </summary>
        private async ValueTask Settle(Draft              Draft,
                                       CancellationToken  CancellationToken)
        {

            if (Draft.Changes > Draft.Settled)
                await Store(Draft, CancellationToken).ConfigureAwait(false);

            if (Draft.Staged is StagedWrite staged)
            {
                Draft.Staged = null;
                await staged.DisposeAsync().ConfigureAwait(false);
            }

            await CloseStored(Draft).ConfigureAwait(false);

        }

        #endregion

        #region (private) View() / Find(Handle) / Add(Handle)

        /// <summary>
        /// The login's view - the login looked up anew.
        /// </summary>
        private FileSystemView View()

            => fileSystem.Accounts.Find(Login) is Account account
                   ? fileSystem.For(account)
                   : throw new SftpException(SftpStatusCode.PermissionDenied, $"There is no login '{Login}' any more.");

        private Handle? Find(String Handle)

            => handles.TryGetValue(Handle, out var handle)
                   ? handle
                   : throw new SftpException(SftpStatusCode.Failure, "There is no such handle.");

        private String Add(Handle Handle)
        {

            var id = Interlocked.Increment(ref lastHandle).ToString("x");

            handles[id] = Handle;

            return id;

        }

        #endregion

        #region (private) Attributes(Entry)

        private SftpFileAttributes Attributes(FileEntry Entry)

            => Entry.IsDirectory
                   ? new SftpFileAttributes {
                         Permissions  = Entry.CanWrite ? directoryMode : readOnlyDirectoryMode,
                         ModifyTime   = Entry.LastModified
                     }
                   : new SftpFileAttributes {
                         Size         = Entry.Length,
                         Permissions  = Entry.CanWrite ? fileMode      : readOnlyFileMode,
                         ModifyTime   = Entry.LastModified
                     };

        #endregion

        #region (private static) PathOf(Text, Creating)

        /// <summary>
        /// The path an SFTP client names: relative ones taken from
        /// <see cref="StartDirectory"/>, "." and ".." resolved - ".." stops at
        /// the root, as it does on every file system.
        /// </summary>
        /// <param name="Text">The path, as the client sent it.</param>
        /// <param name="Creating">Whether something is to be made there: a name no file may have is then a failure, rather than nothing there.</param>
        internal static VirtualPath PathOf(String   Text,
                                           Boolean  Creating = false)
        {

            var names = new List<String>();

            if (!Text.StartsWith('/'))
                names.AddRange(StartDirectory.Segments);

            foreach (var name in Text.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {

                if (name == ".")
                    continue;

                if (name == "..")
                {
                    if (names.Count > 0)
                        names.RemoveAt(names.Count - 1);
                    continue;
                }

                names.Add(name);

            }

            return VirtualPath.TryParse(String.Join('/', names), out var path, out var problem)
                       ? path
                       : throw new SftpException(Creating ? SftpStatusCode.Failure : SftpStatusCode.NoSuchFile, problem);

        }

        #endregion

        #region (private static) StatOrNull(View, Path, CancellationToken)

        private static async ValueTask<FileEntry?> StatOrNull(FileSystemView     View,
                                                              VirtualPath        Path,
                                                              CancellationToken  CancellationToken)
        {
            try
            {
                return await View.StatAsync(Path, CancellationToken).ConfigureAwait(false);
            }
            catch (VirtualFileSystemException e) when (e.Error == VirtualFileSystemError.NotFound)
            {
                return null;
            }
        }

        #endregion

        #region (private static) Run(...)

        /// <summary>
        /// What the operation returns, with what the virtual file system threw
        /// said as SFTP says it.
        /// </summary>
        private static async ValueTask<T> Run<T>(Func<ValueTask<T>> Operation)
        {
            try
            {
                return await Operation().ConfigureAwait(false);
            }
            catch (VirtualFileSystemException e)
            {
                throw Translate(e);
            }
        }

        private static async ValueTask Run(Func<ValueTask<Boolean>> Operation)
        {
            try
            {
                await Operation().ConfigureAwait(false);
            }
            catch (VirtualFileSystemException e)
            {
                throw Translate(e);
            }
        }

        /// <summary>
        /// SFTP's version 3 knows few answers: what is not there, what may not
        /// be done - locked, too, by somebody else - and that it failed. The
        /// message says the rest.
        /// </summary>
        internal static SftpException Translate(VirtualFileSystemException Exception)

            => new (Exception.Error switch {
                        VirtualFileSystemError.NotFound      => SftpStatusCode.NoSuchFile,
                        VirtualFileSystemError.AccessDenied  => SftpStatusCode.PermissionDenied,
                        VirtualFileSystemError.Locked        => SftpStatusCode.PermissionDenied,
                        _                                    => SftpStatusCode.Failure
                    },
                    Exception.Message);

        #endregion

    }

}
