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
    /// A file or directory as a storage knows it: no virtual path, no rights -
    /// those are the virtual file system's.
    /// </summary>
    /// <param name="Name">Its name; empty for the storage's root.</param>
    /// <param name="IsDirectory">Whether it is a directory.</param>
    /// <param name="Length">Its length in bytes; 0 for a directory.</param>
    /// <param name="LastModified">When its content last changed.</param>
    public sealed record StorageEntry(String          Name,
                                      Boolean         IsDirectory,
                                      Int64           Length,
                                      DateTimeOffset  LastModified);


    /// <summary>
    /// A file being written piece by piece, in any order, as SFTP writes it:
    /// a place of its own, which becomes the file only when it is committed -
    /// until then, whoever reads the file reads what it was before.
    /// </summary>
    /// <remarks>
    /// Disposed of without a commit, it is thrown away and the file stays as
    /// it was.
    /// </remarks>
    public interface IStagedFile : IAsyncDisposable
    {

        /// <summary>
        /// The file it is to become.
        /// </summary>
        VirtualPath  File       { get; }

        /// <summary>
        /// What it holds so far: to be read, written and sought in.
        /// </summary>
        Stream       Content    { get; }

        /// <summary>
        /// Everything written so far on the disk, not only in a cache.
        /// </summary>
        ValueTask FlushAsync(CancellationToken CancellationToken = default);

        /// <summary>
        /// Make it the file - all of it at once.
        /// </summary>
        /// <param name="Overwrite">Whether a file that is there by now is replaced.</param>
        /// <param name="CancellationToken">Stops the commit; the file then stays as it was.</param>
        ValueTask<StorageEntry> CommitAsync(Boolean            Overwrite,
                                            CancellationToken  CancellationToken = default);

    }


    /// <summary>
    /// Where the bytes of one part of the virtual file system are: a directory
    /// on a disk of the server, or memory in the tests.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Paths are relative to the storage's own root, which is <see cref="VirtualPath.Root"/>;
    /// they have passed <see cref="VirtualPath.TryParse"/>, so no storage needs
    /// to fear "..". What a storage still has to see to is that nothing else
    /// leads out of its root - a symbolic link, a junction.
    /// </para>
    /// <para>
    /// Failures are <see cref="VirtualFileSystemException"/>s. Rights are not
    /// checked here: a storage does what it is asked, and the virtual file
    /// system decides what may be asked.
    /// </para>
    /// </remarks>
    public interface IStorage
    {

        /// <summary>
        /// Where the bytes are, as a person reads it: a directory, "memory".
        /// </summary>
        String                                Description    { get; }

        /// <summary>
        /// Whether the storage can be reached at all - false for a directory
        /// that is not there, a disk that is not mounted.
        /// </summary>
        Boolean                               IsAvailable    { get; }


        /// <summary>
        /// What is at the path, or null where there is nothing.
        /// </summary>
        ValueTask<StorageEntry?>              StatAsync           (VirtualPath  Path,
                                                                   CancellationToken  CancellationToken = default);

        /// <summary>
        /// What is in the directory, in no particular order.
        /// </summary>
        ValueTask<IReadOnlyList<StorageEntry>>  ListAsync         (VirtualPath  Directory,
                                                                   CancellationToken  CancellationToken = default);

        /// <summary>
        /// The content of the file, to be read from the start and disposed of.
        /// </summary>
        ValueTask<Stream>                     OpenReadAsync       (VirtualPath  File,
                                                                   CancellationToken  CancellationToken = default);

        /// <summary>
        /// The file, with the given content - all of it, or none: until the last
        /// byte is written, whoever reads the file reads what it was before.
        /// </summary>
        /// <param name="File">The file.</param>
        /// <param name="Content">Its new content, read to its end.</param>
        /// <param name="Overwrite">Whether a file that is there already is replaced.</param>
        /// <param name="BeforeReplace">Called once the last byte is written, right before the file is replaced - with the file as it is then, or null. Throwing there leaves the file as it was.</param>
        /// <param name="CancellationToken">Stops the writing; the file then stays as it was.</param>
        ValueTask<StorageEntry>               WriteAsync          (VirtualPath  File,
                                                                   Stream       Content,
                                                                   Boolean      Overwrite,
                                                                   Func<StorageEntry?, ValueTask>?  BeforeReplace     = null,
                                                                   CancellationToken  CancellationToken = default);

        /// <summary>
        /// A new directory, in a directory that is there.
        /// </summary>
        ValueTask<StorageEntry>               CreateDirectoryAsync(VirtualPath  Directory,
                                                                   CancellationToken  CancellationToken = default);

        /// <summary>
        /// The file or directory gone; a directory with what is in it only when
        /// it is to be recursive.
        /// </summary>
        ValueTask                             DeleteAsync         (VirtualPath  Path,
                                                                   Boolean      Recursive,
                                                                   CancellationToken  CancellationToken = default);

        /// <summary>
        /// The file or directory under another path, in a directory that is there.
        /// Only a file replaces another, and only when it is to overwrite.
        /// </summary>
        ValueTask<StorageEntry>               MoveAsync           (VirtualPath  From,
                                                                   VirtualPath  To,
                                                                   Boolean      Overwrite,
                                                                   CancellationToken  CancellationToken = default);

        /// <summary>
        /// The file or directory, with the given time of its last change - as
        /// the client had it, for a copy that is to keep it.
        /// </summary>
        ValueTask<StorageEntry>               SetLastModifiedAsync(VirtualPath     Path,
                                                                   DateTimeOffset  LastModified,
                                                                   CancellationToken  CancellationToken = default);

        /// <summary>
        /// A place to write the file in, piece by piece, in a directory that is
        /// there - empty, or holding what the file holds now.
        /// </summary>
        /// <param name="File">The file it is to become.</param>
        /// <param name="KeepContent">Whether it begins with what the file holds now, where there is one.</param>
        /// <param name="CancellationToken">Stops the copying of what the file holds now.</param>
        ValueTask<IStagedFile>                StageAsync          (VirtualPath  File,
                                                                   Boolean      KeepContent,
                                                                   CancellationToken  CancellationToken = default);

    }

}
