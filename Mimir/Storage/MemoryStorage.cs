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
    /// A storage in memory, gone with the process: for the tests, and for
    /// trying something out without touching a disk.
    /// </summary>
    /// <remarks>
    /// It answers as <see cref="LocalStorage"/> does - the same errors for the
    /// same mistakes - so that what is tested against it holds for the disk.
    /// </remarks>
    public sealed class MemoryStorage : IStorage
    {

        #region (private class) Node

        private sealed class Node(String Name, Boolean IsDirectory)
        {

            public String                    Name          { get; set; } = Name;
            public Boolean                   IsDirectory   { get; }      = IsDirectory;
            public Byte[]                    Content       { get; set; } = [];
            public DateTimeOffset            LastModified  { get; set; } = DateTimeOffset.UtcNow;
            public Dictionary<String, Node>  Children      { get; }      = new (StringComparer.Ordinal);

            public StorageEntry Entry()

                => new (Name, IsDirectory, IsDirectory ? 0 : Content.LongLength, LastModified);

        }

        #endregion

        #region Data

        private readonly Lock  padlock  = new();
        private readonly Node  root     = new ("", true);

        #endregion

        #region Properties

        /// <inheritdoc/>
        public String   Description
            => "memory";

        /// <summary>
        /// Whether the storage can be reached; settable, to try out what a disk
        /// that went away does to the rest.
        /// </summary>
        public Boolean  IsAvailable    { get; set; } = true;

        #endregion


        #region StatAsync           (Path, ...)

        /// <inheritdoc/>
        public ValueTask<StorageEntry?> StatAsync(VirtualPath        Path,
                                                  CancellationToken  CancellationToken = default)

            => Locked(() => Find(Path)?.Entry());

        #endregion

        #region ListAsync           (Directory, ...)

        /// <inheritdoc/>
        public ValueTask<IReadOnlyList<StorageEntry>> ListAsync(VirtualPath        Directory,
                                                                CancellationToken  CancellationToken = default)

            => Locked<IReadOnlyList<StorageEntry>>(() => {

                   var node = Find(Directory) ?? throw NotFound(Directory);

                   if (!node.IsDirectory)
                       throw Error(VirtualFileSystemError.NotADirectory, "'{0}' is a file, not a directory.", Directory);

                   return [.. node.Children.Values.Select(child => child.Entry())];

               });

        #endregion

        #region OpenReadAsync       (File, ...)

        /// <inheritdoc/>
        public ValueTask<Stream> OpenReadAsync(VirtualPath        File,
                                               CancellationToken  CancellationToken = default)

            => Locked<Stream>(() => {

                   var node = Find(File) ?? throw NotFound(File);

                   if (node.IsDirectory)
                       throw Error(VirtualFileSystemError.IsADirectory, "'{0}' is a directory, not a file.", File);

                   // The array is replaced, never changed, by a write: the
                   // stream goes on reading what it was opened on.
                   return new MemoryStream(node.Content, writable: false);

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

            // Checked before and after reading the content: before, so that a
            // mistake does not cost the upload; after, because that is when it
            // counts.
            await Locked(() => WritableTarget(File, Overwrite)).ConfigureAwait(false);

            using var buffer = new MemoryStream();
            await Content.CopyToAsync(buffer, CancellationToken).ConfigureAwait(false);

            if (BeforeReplace is not null)
                await BeforeReplace(await StatAsync(File, CancellationToken).ConfigureAwait(false) is { IsDirectory: false } current ? current : null).ConfigureAwait(false);

            return await Locked(() => {

                       var (parent, existing) = WritableTarget(File, Overwrite);

                       var node = existing ?? new Node(File.Name, false);
                       node.Content       = buffer.ToArray();
                       node.LastModified  = DateTimeOffset.UtcNow;

                       parent.Children[File.Name] = node;

                       return node.Entry();

                   }).ConfigureAwait(false);

        }

        #endregion

        #region CreateDirectoryAsync(Directory, ...)

        /// <inheritdoc/>
        public ValueTask<StorageEntry> CreateDirectoryAsync(VirtualPath        Directory,
                                                            CancellationToken  CancellationToken = default)

            => Locked(() => {

                   if (Directory.IsRoot || Find(Directory) is not null)
                       throw AlreadyExists(Directory);

                   var parent = ParentOf(Directory, $"make '{Directory.Name}' in");
                   var node   = new Node(Directory.Name, true);

                   parent.Children[Directory.Name] = node;
                   parent.LastModified = DateTimeOffset.UtcNow;

                   return node.Entry();

               });

        #endregion

        #region DeleteAsync         (Path, Recursive, ...)

        /// <inheritdoc/>
        public async ValueTask DeleteAsync(VirtualPath        Path,
                                           Boolean            Recursive,
                                           CancellationToken  CancellationToken = default)

            => await Locked(() => {

                   if (Path.IsRoot)
                       throw Error(VirtualFileSystemError.AccessDenied, "The root of a storage cannot be removed.");

                   var node = Find(Path) ?? throw NotFound(Path);

                   if (node.IsDirectory && !Recursive && node.Children.Count > 0)
                       throw Error(VirtualFileSystemError.NotEmpty, "'{0}' is not empty.", Path);

                   var parent = Find(Path.Parent)!;

                   parent.Children.Remove(Path.Name);
                   parent.LastModified = DateTimeOffset.UtcNow;

                   return true;

               }).ConfigureAwait(false);

        #endregion

        #region MoveAsync           (From, To, Overwrite, ...)

        /// <inheritdoc/>
        public ValueTask<StorageEntry> MoveAsync(VirtualPath        From,
                                                 VirtualPath        To,
                                                 Boolean            Overwrite,
                                                 CancellationToken  CancellationToken = default)

            => Locked(() => {

                   if (From.IsRoot || To.IsRoot)
                       throw Error(VirtualFileSystemError.AccessDenied, "The root of a storage cannot be moved, nor replaced.");

                   if (To.StartsWith(From) && To != From)
                       throw Error(VirtualFileSystemError.InvalidPath, "'{0}' cannot move into itself.", From);

                   var node    = Find(From) ?? throw NotFound(From);
                   var parent  = ParentOf(To, $"move '{From.Name}' into");

                   if (From == To)
                       return node.Entry();

                   if (parent.Children.TryGetValue(To.Name, out var existing) &&
                       (existing.IsDirectory || node.IsDirectory || !Overwrite))
                       throw AlreadyExists(To);

                   var oldParent = Find(From.Parent)!;

                   oldParent.Children.Remove(From.Name);
                   oldParent.LastModified = DateTimeOffset.UtcNow;

                   node.Name = To.Name;
                   parent.Children[To.Name] = node;
                   parent.LastModified = DateTimeOffset.UtcNow;

                   return node.Entry();

               });

        #endregion


        #region SetLastModifiedAsync(Path, LastModified, ...)

        /// <inheritdoc/>
        public ValueTask<StorageEntry> SetLastModifiedAsync(VirtualPath        Path,
                                                            DateTimeOffset     LastModified,
                                                            CancellationToken  CancellationToken = default)

            => Locked(() => {

                   var node = Find(Path) ?? throw NotFound(Path);

                   node.LastModified = LastModified;

                   return node.Entry();

               });

        #endregion


        #region StageAsync          (File, KeepContent, ...)

        /// <inheritdoc/>
        public async ValueTask<IStagedFile> StageAsync(VirtualPath        File,
                                                       Boolean            KeepContent,
                                                       CancellationToken  CancellationToken = default)
        {

            var existing = await Locked(() => {

                               var (_, node) = WritableTarget(File, Overwrite: true);

                               return KeepContent && node?.Content is Byte[] content
                                          ? content.ToArray()
                                          : [];

                           }).ConfigureAwait(false);

            var buffer = new MemoryStream();
            buffer.Write(existing);
            buffer.Position = 0;

            return new StagedFile(this, File, buffer);

        }

        private sealed class StagedFile(MemoryStorage  Storage,
                                        VirtualPath    File,
                                        MemoryStream   Content) : IStagedFile
        {

            public VirtualPath  File     { get; } = File;

            public Stream       Content  { get; } = Content;

            public ValueTask FlushAsync(CancellationToken CancellationToken = default)
                => ValueTask.CompletedTask;

            public ValueTask<StorageEntry> CommitAsync(Boolean            Overwrite,
                                                       CancellationToken  CancellationToken = default)
            {
                Content.Position = 0;
                return Storage.WriteAsync(File, Content, Overwrite, CancellationToken: CancellationToken);
            }

            public ValueTask DisposeAsync()
            {
                Content.Dispose();
                return ValueTask.CompletedTask;
            }

        }

        #endregion


        #region (private) Find(Path) / ParentOf(Path, Doing) / WritableTarget(File, Overwrite)

        private Node? Find(VirtualPath Path)
        {

            var node = root;

            foreach (var segment in Path.Segments)
            {
                if (!node.IsDirectory || !node.Children.TryGetValue(segment, out var child))
                    return null;

                node = child;
            }

            return node;

        }

        private Node ParentOf(VirtualPath  Path,
                              String       Doing)
        {

            var parent = Find(Path.Parent);

            if (parent is null)
                throw VirtualFileSystemException.NoDirectory(Path.Parent, Doing);

            if (!parent.IsDirectory)
                throw Error(VirtualFileSystemError.NotADirectory, "'{0}' is a file, not a directory.", Path.Parent);

            return parent;

        }

        private (Node Parent, Node? Existing) WritableTarget(VirtualPath  File,
                                                             Boolean      Overwrite)
        {

            if (File.IsRoot)
                throw Error(VirtualFileSystemError.IsADirectory, "The root is a directory, not a file.");

            var parent = ParentOf(File, $"write '{File.Name}' into");

            parent.Children.TryGetValue(File.Name, out var existing);

            if (existing is { IsDirectory: true })
                throw Error(VirtualFileSystemError.IsADirectory, "'{0}' is a directory, not a file.", File);

            if (existing is not null && !Overwrite)
                throw AlreadyExists(File);

            return (parent, existing);

        }

        #endregion

        #region (private) Locked(Action)

        private ValueTask<T> Locked<T>(Func<T> Action)
        {

            if (!IsAvailable)
                return ValueTask.FromException<T>(Error(VirtualFileSystemError.Unavailable, "The storage is not available."));

            try
            {
                lock (padlock)
                {
                    return ValueTask.FromResult(Action());
                }
            }
            catch (VirtualFileSystemException e)
            {
                return ValueTask.FromException<T>(e);
            }

        }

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
