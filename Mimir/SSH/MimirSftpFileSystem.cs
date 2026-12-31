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
    /// it at once. Until then everybody else, this session's other handles
    /// too, reads what the file was before; only STAT here already tells the
    /// size written so far. A session that ends with a file still open - the
    /// connection gone, the session ended - throws what was written away.
    /// </para>
    /// <para>
    /// A relative path is taken from <see cref="StartDirectory"/>, the login's
    /// private directory, where a client begins.
    /// </para>
    /// </remarks>
    public sealed class MimirSftpFileSystem : ISftpFileSystem, IAsyncDisposable
    {

        #region (private classes) Handles

        private abstract class Handle(VirtualPath Path)
        {
            public VirtualPath Path { get; } = Path;
        }

        private sealed class ReadHandle(VirtualPath Path, Stream Content) : Handle(Path)
        {
            public Stream Content { get; } = Content;
        }

        private sealed class WriteHandle(VirtualPath Path, StagedWrite Staged) : Handle(Path)
        {
            public StagedWrite      Staged      { get; } = Staged;
            public Boolean          Readable    { get; init; }
            public Boolean          Append      { get; init; }
            public Boolean          Exclusive   { get; init; }
            public Boolean          Existed     { get; init; }
            public Boolean          Changed     { get; set; }
            public DateTimeOffset?  ModifyTime  { get; set; }
            public Int64            RoomUpTo    { get; set; }
        }

        private sealed class DirectoryHandle(VirtualPath Path, IReadOnlyList<FileEntry> Entries) : Handle(Path)
        {
            public IReadOnlyList<FileEntry>  Entries  { get; } = Entries;
            public Int32                     Next     { get; set; }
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

        private readonly VirtualFileSystem                     fileSystem;
        private readonly ILogger                               logger;
        private readonly Action?                               ended;
        private readonly ConcurrentDictionary<String, Handle>  handles = new (StringComparer.Ordinal);
        private          Int64                                 lastHandle;
        private          Int32                                 disposed;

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

                   return Add(new WriteHandle(file, staged) {
                                  Readable   = Flags.HasFlag(SftpOpenFlags.Read),
                                  Append     = Flags.HasFlag(SftpOpenFlags.Append),
                                  Exclusive  = exclusive,
                                  Existed    = existing is not null,
                                  Changed    = existing is null || truncate
                              });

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
                                     WriteHandle { Readable: true } both => both.Staged.Content,
                                     WriteHandle                         => throw new SftpException(SftpStatusCode.PermissionDenied, "The file was opened for writing only."),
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

                   if (Find(Handle) is not WriteHandle write)
                       throw new SftpException(SftpStatusCode.PermissionDenied, "The file was not opened for writing.");

                   if (Offset < 0)
                       throw new SftpException(SftpStatusCode.BadMessage, "The offset must not be negative.");

                   var content = write.Staged.Content;

                   content.Position = write.Append ? content.Length : Offset;

                   // A file that would not fit stops here, not only when it is
                   // closed - asked again every MiB, and exactly on the close.
                   var end = Math.Max(content.Length, content.Position + Data.Length);

                   if (end > write.RoomUpTo)
                   {
                       await write.Staged.EnsureRoomAsync(end, CancellationToken).ConfigureAwait(false);
                       write.RoomUpTo = end + RoomStep;
                   }

                   await content.WriteAsync(Data, CancellationToken).ConfigureAwait(false);

                   write.Changed = true;

                   return true;

               });

        #endregion

        #region CloseAsync             (Handle, ...)

        /// <inheritdoc/>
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

                       case WriteHandle write:
                           await using (write.Staged)
                               await Commit(write, CancellationToken).ConfigureAwait(false);
                           break;

                   }

                   return true;

               });

        #endregion

        #region AbandonAsync           (Handle, ...)

        /// <summary>
        /// A handle the client did not close: a file being written is thrown
        /// away, and stays as it was.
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

                case WriteHandle write:
                    await write.Staged.DisposeAsync().ConfigureAwait(false);
                    if (write.Changed)
                        logger.Log(LogLevel.Info, $"'{Login}' left {write.Path} unfinished over SFTP; it stays as it was.");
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

                   return Add(new DirectoryHandle(directory, await View().ListAsync(directory, CancellationToken).ConfigureAwait(false)));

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

                   var path = PathOf(Path);

                   // A file this session is writing: as far as it has got.
                   if (Writing(path) is WriteHandle write)
                       return new SftpFileAttributes {
                                  Size         = write.Staged.Content.Length,
                                  Permissions  = fileMode,
                                  ModifyTime   = write.ModifyTime ?? DateTimeOffset.UtcNow
                              };

                   return Attributes(await View().StatAsync(path, CancellationToken).ConfigureAwait(false));

               });

        #endregion

        #region MakeDirectoryAsync     (Path, ...)

        /// <inheritdoc/>
        public ValueTask MakeDirectoryAsync(String             Path,
                                            CancellationToken  CancellationToken = default)

            => Run(async () => {

                   var directory = PathOf(Path, Creating: true);

                   await View().CreateDirectoryAsync(directory, CancellationToken).ConfigureAwait(false);

                   logger.Log(LogLevel.Info, $"'{Login}' made the directory {directory} over SFTP.");

                   return true;

               });

        #endregion

        #region RemoveAsync            (Path, ...)

        /// <inheritdoc/>
        public ValueTask RemoveAsync(String             Path,
                                     CancellationToken  CancellationToken = default)

            => Run(async () => {

                   var file  = PathOf(Path);
                   var view  = View();

                   if ((await view.StatAsync(file, CancellationToken).ConfigureAwait(false)).IsDirectory)
                       throw new SftpException(SftpStatusCode.Failure, $"'{file}' is a directory - rmdir removes it, once it is empty.");

                   await view.DeleteAsync(file, Recursive: false, CancellationToken).ConfigureAwait(false);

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

            => Find(Handle) is WriteHandle write
                   ? write.Staged.FlushAsync(CancellationToken)
                   : ValueTask.CompletedTask;

        #endregion

        #region SetAttributesAsync     (Path, Attributes, ...)

        /// <summary>
        /// The size of a file, and the time of the last change. Mimir keeps no
        /// owners, and no permissions but who may write: a change of the owner is
        /// refused, and then nothing of the request is done. A mode other than
        /// the one STAT tells is refused where nothing else is asked for, and
        /// passed over where a size or a time comes with it.
        /// </summary>
        public ValueTask SetAttributesAsync(String              Path,
                                            SftpFileAttributes  Attributes,
                                            CancellationToken   CancellationToken = default)

            => Run(async () => {

                   var path   = PathOf(Path);
                   var view   = View();
                   var write  = Writing(path);
                   var entry  = write is null
                                    ? await view.StatAsync(path, CancellationToken).ConfigureAwait(false)
                                    : null;

                   if (Attributes.UserId is not null || Attributes.GroupId is not null)
                       throw new SftpException(SftpStatusCode.OpUnsupported, "Mimir keeps no owners.");

                   // OpenSSH's "put -p" and "scp -p" send the mode and the time of
                   // the local file in one request: refused for the mode, the time
                   // would be lost. A mode alone is a chmod, and whoever asks for
                   // that has to hear that it is not kept.
                   if (Attributes.Permissions is UInt32 permissions &&
                       Attributes.Size        is null &&
                       Attributes.ModifyTime  is null &&
                       Attributes.AccessTime  is null)
                   {

                       var shown = entry is null ? fileMode : this.Attributes(entry).Permissions!.Value;

                       if ((permissions & 0xFFF) != (shown & 0xFFF))
                           throw new SftpException(SftpStatusCode.OpUnsupported, $"Mimir keeps no permissions but who may write; '{path}' is {Convert.ToString(shown & 0xFFF, 8)}.");

                   }

                   if (Attributes.Size is Int64 size && (size < 0 || entry is { IsDirectory: true }))
                       throw new SftpException(SftpStatusCode.Failure, size < 0 ? "A size must not be negative." : $"'{path}' is a directory, which has no size to set.");

                   if (Attributes.Size is Int64 newSize)
                   {

                       if (write is not null)
                       {
                           write.Staged.Content.SetLength(newSize);
                           write.Changed = true;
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
                       if (write is not null)
                           write.ModifyTime = modified;

                       else
                           await view.SetLastModifiedAsync(path, modified, CancellationToken).ConfigureAwait(false);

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


        #region (private) Commit(Write, CancellationToken)

        private async ValueTask Commit(WriteHandle        Write,
                                       CancellationToken  CancellationToken)
        {

            var view = View();

            if (Write.Changed)
            {

                var written = await Write.Staged.CommitAsync(Overwrite: !Write.Exclusive, CancellationToken).ConfigureAwait(false);

                logger.Log(LogLevel.Info, $"'{Login}' {(Write.Existed ? "replaced" : "uploaded")} {Write.Path} over SFTP ({written.Length} bytes).");

            }

            if (Write.ModifyTime is DateTimeOffset modified)
                await view.SetLastModifiedAsync(Write.Path, modified, CancellationToken).ConfigureAwait(false);

        }

        #endregion

        #region (private) Rename(OldPath, NewPath, Overwrite, CancellationToken)

        private ValueTask Rename(String             OldPath,
                                 String             NewPath,
                                 Boolean            Overwrite,
                                 CancellationToken  CancellationToken)

            => Run(async () => {

                   var from  = PathOf(OldPath);
                   var to    = PathOf(NewPath, Creating: true);

                   await View().MoveAsync(from, to, Overwrite, CancellationToken).ConfigureAwait(false);

                   logger.Log(LogLevel.Info, $"'{Login}' moved {from} to {to} over SFTP.");

                   return true;

               });

        #endregion

        #region (private) View() / Find(Handle) / Writing(Path) / Add(Handle)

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

        private WriteHandle? Writing(VirtualPath Path)

            => handles.Values.OfType<WriteHandle>().FirstOrDefault(write => write.Path == Path);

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
