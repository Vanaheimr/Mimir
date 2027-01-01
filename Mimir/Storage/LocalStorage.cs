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

using System.Security.Cryptography;
using System.Text.RegularExpressions;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// A directory on a disk of the server, and nothing outside it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The paths coming in cannot climb ("..", see <see cref="VirtualPath"/>),
    /// so what is left to lead out of the directory is a link inside it: a
    /// symbolic link, a junction, any reparse point. Those are neither listed
    /// nor followed - not even ones that point back inside, because whether
    /// one does is a question asked again on every access, and answered
    /// differently the moment somebody changes the link. The directory itself
    /// may well be a link: where it points is the administrator's choice.
    /// </para>
    /// <para>
    /// A file is written next to where it belongs under a name of Mimir's own
    /// and renamed over it once the last byte is on the disk, so that nobody
    /// ever reads half an upload, and a broken one leaves the old file as it
    /// was.
    /// </para>
    /// <para>
    /// Hidden files are listed - a sync client wants its .gitignore - but
    /// files with the system attribute are not: on the root of a Windows drive
    /// those are "System Volume Information" and "$RECYCLE.BIN", which nobody
    /// may read anyway. Names <see cref="VirtualPath.IsValidName"/> refuses -
    /// made by something other than Mimir - are not listed either, since no
    /// path could name them.
    /// </para>
    /// </remarks>
    public sealed partial class LocalStorage : IStorage
    {

        #region Data

        private const Int32 bufferSize = 81920;

        private static readonly EnumerationOptions listing = new() {
                                                                 AttributesToSkip          = FileAttributes.System,
                                                                 IgnoreInaccessible        = true,
                                                                 RecurseSubdirectories     = false,
                                                                 ReturnSpecialDirectories  = false
                                                             };

        #endregion

        #region Properties

        /// <summary>
        /// The directory, as a full path.
        /// </summary>
        public String   RootDirectory    { get; }

        /// <summary>
        /// Whether the directory is made when it is not there - for the private
        /// directory of a login, which nobody makes by hand. Never for a mount:
        /// a disk that is not mounted would otherwise be replaced, silently, by
        /// an empty directory on the disk below it.
        /// </summary>
        public Boolean  CreateRoot       { get; }

        /// <inheritdoc/>
        public String   Description
            => RootDirectory;

        /// <inheritdoc/>
        public Boolean  IsAvailable
            => CreateRoot || Directory.Exists(RootDirectory);

        #endregion

        #region Constructor(s)

        /// <summary>
        /// The given directory.
        /// </summary>
        /// <param name="RootDirectory">The directory.</param>
        /// <param name="CreateRoot">Whether to make it when it is not there.</param>
        public LocalStorage(String   RootDirectory,
                            Boolean  CreateRoot   = false)
        {

            this.RootDirectory  = Path.GetFullPath(RootDirectory);
            this.CreateRoot     = CreateRoot;

        }

        #endregion


        #region StatAsync           (Path, ...)

        /// <inheritdoc/>
        public ValueTask<StorageEntry?> StatAsync(VirtualPath        Path,
                                                  CancellationToken  CancellationToken = default)

            => Run(Path, () => Stat(Path, Physical(Path)));

        #endregion

        #region ListAsync           (Directory, ...)

        /// <inheritdoc/>
        public ValueTask<IReadOnlyList<StorageEntry>> ListAsync(VirtualPath        Directory,
                                                                CancellationToken  CancellationToken = default)

            => Run<IReadOnlyList<StorageEntry>>(Directory, () => {

                   var physical = Physical(Directory);

                   if (!System.IO.Directory.Exists(physical))
                       throw File.Exists(physical)
                                 ? Error(VirtualFileSystemError.NotADirectory, "'{0}' is a file, not a directory.", Directory)
                                 : NotFound(Directory);

                   var entries = new List<StorageEntry>();

                   foreach (var info in new DirectoryInfo(physical).EnumerateFileSystemInfos("*", listing))
                   {

                       RemoveLeftover(info);

                       if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                           !VirtualPath.IsValidName(info.Name, out _))
                           continue;

                       entries.Add(Entry(info.Name, info));

                   }

                   return entries;

               });

        #endregion

        #region OpenReadAsync       (File, ...)

        /// <inheritdoc/>
        public ValueTask<Stream> OpenReadAsync(VirtualPath        File,
                                               CancellationToken  CancellationToken = default)

            => Run<Stream>(File, () => {

                   var physical = Physical(File);

                   if (Directory.Exists(physical))
                       throw Error(VirtualFileSystemError.IsADirectory, "'{0}' is a directory, not a file.", File);

                   if (!System.IO.File.Exists(physical))
                       throw NotFound(File);

                   // ReadWrite and Delete: a download does not keep anybody
                   // from replacing the file, which renames over it, while it
                   // runs - the download simply goes on reading the old one.
                   return new FileStream(physical,
                                         FileMode.Open,
                                         FileAccess.Read,
                                         FileShare.ReadWrite | FileShare.Delete,
                                         bufferSize,
                                         FileOptions.Asynchronous | FileOptions.SequentialScan);

               });

        #endregion

        #region WriteAsync          (File, Content, Overwrite, ...)

        /// <inheritdoc/>
        public async ValueTask<StorageEntry> WriteAsync(VirtualPath                      File,
                                                        Stream                           Content,
                                                        Boolean                          Overwrite,
                                                        Func<StorageEntry?, ValueTask>?  BeforeReplace      = null,
                                                        CancellationToken                CancellationToken  = default)
        {

            String? temporary = null;

            try
            {

                if (File.IsRoot)
                    throw Error(VirtualFileSystemError.IsADirectory, "The root is a directory, not a file.");

                var target  = Physical(File);
                var parent  = Path.GetDirectoryName(target)!;

                if (!Directory.Exists(parent))
                    throw System.IO.File.Exists(parent)
                              ? Error(VirtualFileSystemError.NotADirectory, "'{0}' is a file, not a directory.", File.Parent)
                              : VirtualFileSystemException.NoDirectory(File.Parent, $"write '{File.Name}' into");

                if (Directory.Exists(target))
                    throw Error(VirtualFileSystemError.IsADirectory, "'{0}' is a directory, not a file.", File);

                if (!Overwrite && System.IO.File.Exists(target))
                    throw AlreadyExists(File);

                temporary = Path.Join(parent, NewPartName());

                await using (var stream = new FileStream(temporary,
                                                         FileMode.CreateNew,
                                                         FileAccess.Write,
                                                         FileShare.None,
                                                         bufferSize,
                                                         FileOptions.Asynchronous))
                {

                    await Content.CopyToAsync(stream, bufferSize, CancellationToken).ConfigureAwait(false);
                    await stream. FlushAsync (CancellationToken).ConfigureAwait(false);

                    // On the disk, not only in the operating system's cache,
                    // before the rename makes it the file: a power cut after the
                    // rename must not leave an empty file where a good one was.
                    stream.Flush(flushToDisk: true);

                }

                if (BeforeReplace is not null)
                    await BeforeReplace(Stat(File, target)).ConfigureAwait(false);

                try
                {
                    FileReplace.Move(temporary, target, Overwrite);
                }
                catch (IOException) when (!Overwrite && System.IO.File.Exists(target))
                {
                    // Somebody else was quicker since the look above.
                    throw AlreadyExists(File);
                }

                temporary = null;

                return Stat(File, target)!;

            }
            catch (Exception e) when (Translate(File, e) is VirtualFileSystemException translated)
            {
                throw translated;
            }
            finally
            {

                if (temporary is not null)
                {
                    try
                    {
                        System.IO.File.Delete(temporary);
                    }
                    catch
                    {
                        // A leftover with a name nobody sees; better than an
                        // exception that hides the one that matters.
                    }
                }

            }

        }

        #endregion

        #region CreateDirectoryAsync(Directory, ...)

        /// <inheritdoc/>
        public ValueTask<StorageEntry> CreateDirectoryAsync(VirtualPath        Directory,
                                                            CancellationToken  CancellationToken = default)

            => Run(Directory, () => {

                   var physical = Physical(Directory);

                   if (Directory.IsRoot || System.IO.Directory.Exists(physical) || File.Exists(physical))
                       throw AlreadyExists(Directory);

                   var parent = Path.GetDirectoryName(physical)!;

                   if (!System.IO.Directory.Exists(parent))
                       throw File.Exists(parent)
                                 ? Error(VirtualFileSystemError.NotADirectory, "'{0}' is a file, not a directory.", Directory.Parent)
                                 : VirtualFileSystemException.NoDirectory(Directory.Parent, $"make '{Directory.Name}' in");

                   System.IO.Directory.CreateDirectory(physical);

                   return Stat(Directory, physical)!;

               });

        #endregion

        #region DeleteAsync         (Path, Recursive, ...)

        /// <inheritdoc/>
        public ValueTask DeleteAsync(VirtualPath        Path,
                                     Boolean            Recursive,
                                     CancellationToken  CancellationToken = default)
        {

            var deleted = Run(Path, () => {

                if (Path.IsRoot)
                    throw Error(VirtualFileSystemError.AccessDenied, "The root of a storage cannot be removed.");

                var physical = Physical(Path);

                if (Directory.Exists(physical))
                {

                    // What a crash left of an upload is nothing anybody could
                    // see, and no reason to keep the directory.
                    if (!Recursive && new DirectoryInfo(physical).EnumerateFileSystemInfos().Any(info => !RemoveLeftover(info)))
                        throw Error(VirtualFileSystemError.NotEmpty, "'{0}' is not empty.", Path);

                    // Does not follow links inside it: a link is removed, not
                    // what it points to.
                    Directory.Delete(physical, Recursive);

                }

                else if (File.Exists(physical))
                    File.Delete(physical);

                else
                    throw NotFound(Path);

                return true;

            });

            return deleted.IsCompletedSuccessfully
                       ? ValueTask.CompletedTask
                       : new ValueTask(deleted.AsTask());

        }

        #endregion

        #region MoveAsync           (From, To, Overwrite, ...)

        /// <inheritdoc/>
        public ValueTask<StorageEntry> MoveAsync(VirtualPath        From,
                                                 VirtualPath        To,
                                                 Boolean            Overwrite,
                                                 CancellationToken  CancellationToken = default)

            => Run(From, () => {

                   if (From.IsRoot || To.IsRoot)
                       throw Error(VirtualFileSystemError.AccessDenied, "The root of a storage cannot be moved, nor replaced.");

                   if (To.StartsWith(From) && To != From)
                       throw Error(VirtualFileSystemError.InvalidPath, "'{0}' cannot move into itself.", From);

                   var source  = Physical(From);
                   var target  = Physical(To);
                   var parent  = Path.GetDirectoryName(target)!;

                   var isDirectory = Directory.Exists(source);

                   if (!isDirectory && !File.Exists(source))
                       throw NotFound(From);

                   if (!Directory.Exists(parent))
                       throw File.Exists(parent)
                                 ? Error(VirtualFileSystemError.NotADirectory, "'{0}' is a file, not a directory.", To.Parent)
                                 : VirtualFileSystemException.NoDirectory(To.Parent, $"move '{From.Name}' into");

                   if (From == To)
                       return Stat(To, target)!;

                   // Another case of the same name, on a disk that does not
                   // tell them apart: what is there is what moves.
                   var isItself           = StorageKeys.IsSamePlace(source, target);
                   var targetIsDirectory  = !isItself && Directory.Exists(target);
                   var targetIsFile       = !isItself && File.Exists(target);

                   if (targetIsDirectory || (targetIsFile && (isDirectory || !Overwrite)))
                       throw AlreadyExists(To);

                   if (isDirectory)
                       Directory.Move(source, target);

                   else
                       FileReplace.Move(source, target, Overwrite);

                   return Stat(To, target)!;

               });

        #endregion


        #region SetLastModifiedAsync(Path, LastModified, ...)

        /// <inheritdoc/>
        public ValueTask<StorageEntry> SetLastModifiedAsync(VirtualPath        Path,
                                                            DateTimeOffset     LastModified,
                                                            CancellationToken  CancellationToken = default)

            => Run(Path, () => {

                   var physical = Physical(Path);

                   if (Directory.Exists(physical))
                       Directory.SetLastWriteTimeUtc(physical, LastModified.UtcDateTime);

                   else if (File.Exists(physical))
                       File.SetLastWriteTimeUtc(physical, LastModified.UtcDateTime);

                   else
                       throw NotFound(Path);

                   return Stat(Path, physical)!;

               });

        #endregion


        #region StageAsync          (File, KeepContent, ...)

        /// <inheritdoc/>
        public async ValueTask<IStagedFile> StageAsync(VirtualPath        File,
                                                       Boolean            KeepContent,
                                                       CancellationToken  CancellationToken = default)
        {

            String? temporary = null;

            try
            {

                if (File.IsRoot)
                    throw Error(VirtualFileSystemError.IsADirectory, "The root is a directory, not a file.");

                var target  = Physical(File);
                var parent  = Path.GetDirectoryName(target)!;

                if (!Directory.Exists(parent))
                    throw System.IO.File.Exists(parent)
                              ? Error(VirtualFileSystemError.NotADirectory, "'{0}' is a file, not a directory.", File.Parent)
                              : VirtualFileSystemException.NoDirectory(File.Parent, $"write '{File.Name}' into");

                if (Directory.Exists(target))
                    throw Error(VirtualFileSystemError.IsADirectory, "'{0}' is a directory, not a file.", File);

                // Next to the file, as WriteAsync writes it: the commit is a
                // rename on the same disk.
                temporary = Path.Join(parent, NewPartName());

                var content = new FileStream(temporary,
                                             FileMode.CreateNew,
                                             FileAccess.ReadWrite,
                                             FileShare.None,
                                             bufferSize,
                                             FileOptions.Asynchronous);

                try
                {

                    if (KeepContent && System.IO.File.Exists(target))
                    {

                        await using var existing = new FileStream(target,
                                                                  FileMode.Open,
                                                                  FileAccess.Read,
                                                                  FileShare.ReadWrite | FileShare.Delete,
                                                                  bufferSize,
                                                                  FileOptions.Asynchronous | FileOptions.SequentialScan);

                        await existing.CopyToAsync(content, bufferSize, CancellationToken).ConfigureAwait(false);

                        content.Position = 0;

                    }

                }
                catch
                {
                    await content.DisposeAsync().ConfigureAwait(false);
                    throw;
                }

                var staged = new StagedFile(File, target, temporary, content);

                temporary = null;

                return staged;

            }
            catch (Exception e) when (Translate(File, e) is VirtualFileSystemException translated)
            {
                throw translated;
            }
            finally
            {
                if (temporary is not null)
                    try { System.IO.File.Delete(temporary); } catch { }
            }

        }

        #endregion

        #region (private class) StagedFile

        /// <summary>
        /// A file of Mimir's own next to the one it is to become, renamed over
        /// it on the commit.
        /// </summary>
        private sealed class StagedFile(VirtualPath  File,
                                        String       Target,
                                        String       Temporary,
                                        FileStream   Stream) : IStagedFile
        {

            private Boolean done;

            public VirtualPath  File     { get; } = File;

            public Stream       Content
                => Stream;

            public async ValueTask FlushAsync(CancellationToken CancellationToken = default)
            {
                await Stream.FlushAsync(CancellationToken).ConfigureAwait(false);
                Stream.Flush(flushToDisk: true);
            }

            public async ValueTask<StorageEntry> CommitAsync(Boolean            Overwrite,
                                                             CancellationToken  CancellationToken = default)
            {

                if (done)
                    throw new InvalidOperationException("The file was committed or thrown away already.");

                try
                {

                    await FlushAsync(CancellationToken).ConfigureAwait(false);
                    await Content.DisposeAsync().ConfigureAwait(false);

                    if (Directory.Exists(Target))
                        throw Error(VirtualFileSystemError.IsADirectory, "'{0}' is a directory, not a file.", File);

                    try
                    {
                        FileReplace.Move(Temporary, Target, Overwrite);
                    }
                    catch (IOException) when (!Overwrite && System.IO.File.Exists(Target))
                    {
                        throw AlreadyExists(File);
                    }

                    done = true;

                    return Stat(File, Target)!;

                }
                catch (Exception e) when (Translate(File, e) is VirtualFileSystemException translated)
                {
                    throw translated;
                }

            }

            public async ValueTask DisposeAsync()
            {

                if (done)
                    return;

                done = true;

                await Content.DisposeAsync().ConfigureAwait(false);

                try
                {
                    System.IO.File.Delete(Temporary);
                }
                catch
                {
                    // A leftover with a name nobody sees.
                }

            }

        }

        #endregion


        #region (private static) RemoveLeftover(Info)

        /// <summary>
        /// The name a file is written under first.
        /// </summary>
        [GeneratedRegex(@"^\.mimir-[0-9a-f]{32}\.part$")]
        private static partial Regex PartName();

        /// <summary>
        /// How the names of this process begin: 32 bits made up at its start.
        /// </summary>
        private static readonly String ownParts = $"{VirtualPath.ReservedPrefix}{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}";

        private static String NewPartName()

            => $"{ownParts}{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12))}.part";

        /// <summary>
        /// Remove what a server that was killed in the middle of an upload left:
        /// a file of Mimir's own, but not of this process, and open in no other
        /// one. Whether it was one, and is gone.
        /// </summary>
        /// <remarks>
        /// By the name, and not by the time this process began: systemd starts a
        /// server that was killed again within the second. One written just now
        /// is left alone, as another Mimir may be about to rename it.
        /// </remarks>
        private static Boolean RemoveLeftover(FileSystemInfo Info)
        {

            if (Info is not FileInfo file ||
                !PartName().IsMatch(file.Name) ||
                file.Name.StartsWith(ownParts, StringComparison.Ordinal) ||
                (DateTime.UtcNow - file.LastWriteTimeUtc).Duration() < TimeSpan.FromSeconds(3))
                return false;

            try
            {

                // Another Mimir writing to the same directory has it open, for
                // itself alone.
                using (file.Open(FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }

                file.Delete();

                return true;

            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }

        }

        #endregion

        #region (internal) PhysicalOf(Path)

        /// <summary>
        /// Where on the disk the path is; NotFound where a link is on the way.
        /// </summary>
        internal String PhysicalOf(VirtualPath Path)

            => Physical(Path);

        #endregion

        #region (private) Physical(Path)

        /// <summary>
        /// Where on the disk the path is - after making sure that nothing on
        /// the way there below the root is a link.
        /// </summary>
        private String Physical(VirtualPath Path)
        {

            if (!Directory.Exists(RootDirectory))
            {

                if (!CreateRoot)
                    throw Error(VirtualFileSystemError.Unavailable, "The directory '{0}' is not there - a disk not mounted?", RootDirectory);

                // The private directory of a login: nobody else's on this machine either.
                PrivateFiles.CreateDirectory(RootDirectory);

            }

            var current = RootDirectory;

            foreach (var segment in Path.Segments)
            {

                current = System.IO.Path.Join(current, segment);

                FileAttributes attributes;

                try
                {
                    // Of the link itself, not of what it points to.
                    attributes = File.GetAttributes(current);
                }
                catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
                {
                    // Nothing here, and so nothing further down either.
                    continue;
                }

                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw NotFound(Path);

            }

            return current;

        }

        #endregion

        #region (private static) Stat(Path, Physical) / Entry(Name, Info)

        private static StorageEntry? Stat(VirtualPath  Path,
                                          String       Physical)
        {

            var directory = new DirectoryInfo(Physical);

            if (directory.Exists)
                return Entry(Path.Name, directory);

            var file = new FileInfo(Physical);

            return file.Exists
                       ? Entry(Path.Name, file)
                       : null;

        }

        private static StorageEntry Entry(String          Name,
                                          FileSystemInfo  Info)

            => new (Name,
                    Info is DirectoryInfo,
                    Info is FileInfo file ? file.Length : 0,
                    new DateTimeOffset(Info.LastWriteTimeUtc, TimeSpan.Zero));

        #endregion

        #region (private static) Run(Path, Action)

        /// <summary>
        /// What the action returns, with what the disk threw said as what it
        /// means for the path.
        /// </summary>
        private static ValueTask<T> Run<T>(VirtualPath  Path,
                                           Func<T>      Action)
        {

            try
            {
                return ValueTask.FromResult(Action());
            }
            catch (Exception e) when (Translate(Path, e) is VirtualFileSystemException translated)
            {
                return ValueTask.FromException<T>(translated);
            }

        }

        private static VirtualFileSystemException? Translate(VirtualPath  Path,
                                                             Exception    Exception)

            => Exception switch {
                   VirtualFileSystemException translated                    => translated,
                   FileNotFoundException or DirectoryNotFoundException      => NotFound(Path),
                   UnauthorizedAccessException                              => Error(VirtualFileSystemError.AccessDenied, "The server may not do that with '{0}': {1}", Path, Exception.Message),
                   _                                                        => null
               };

        #endregion

        #region (private static) Error(...) / NotFound(...) / AlreadyExists(...)

        private static VirtualFileSystemException Error(VirtualFileSystemError  Error,
                                                        String                  Template,
                                                        params Object?[]        Arguments)

            => VirtualFileSystemException.About(Error, Template, Arguments);

        private static VirtualFileSystemException NotFound(VirtualPath Path)

            => Error(VirtualFileSystemError.NotFound, "There is nothing at '{0}'.", Path);

        private static VirtualFileSystemException AlreadyExists(VirtualPath Path)

            => Error(VirtualFileSystemError.AlreadyExists, "There is something at '{0}' already.", Path);

        #endregion

    }

}
