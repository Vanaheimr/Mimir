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
    /// A file being written piece by piece, in any order - see
    /// <see cref="FileSystemView.OpenWriteAsync"/>. It becomes the file on
    /// <see cref="CommitAsync"/>; disposed of without, it is thrown away.
    /// </summary>
    public sealed class StagedWrite : IAsyncDisposable
    {

        #region Data

        private readonly FileSystemView  view;
        private readonly IStorage        storage;
        private readonly IStagedFile     staged;

        #endregion

        #region Properties

        /// <summary>
        /// The file, in the virtual file system.
        /// </summary>
        public VirtualPath  File       { get; }

        /// <summary>
        /// What it holds so far: to be read, written and sought in.
        /// </summary>
        public Stream       Content
            => staged.Content;

        /// <summary>
        /// Whether it became the file.
        /// </summary>
        public Boolean      Committed  { get; private set; }

        #endregion

        #region Constructor(s)

        internal StagedWrite(FileSystemView  View,
                             VirtualPath     File,
                             IStorage        Storage,
                             IStagedFile     Staged)
        {

            this.view     = View;
            this.File     = File;
            this.storage  = Storage;
            this.staged   = Staged;

        }

        #endregion


        #region FlushAsync(...)

        /// <summary>
        /// Everything written so far on the disk, not only in a cache - still
        /// under a name of Mimir's own until the commit.
        /// </summary>
        public ValueTask FlushAsync(CancellationToken CancellationToken = default)

            => staged.FlushAsync(CancellationToken);

        #endregion

        #region CommitAsync(Overwrite, ...)

        /// <summary>
        /// Make it the file, all of it at once - after asking again whether the
        /// login may, and whether somebody locked the file meanwhile.
        /// </summary>
        /// <param name="Overwrite">Whether a file that is there by now is replaced.</param>
        /// <param name="CancellationToken">Stops the commit; the file then stays as it was.</param>
        public ValueTask<FileEntry> CommitAsync(Boolean            Overwrite,
                                                CancellationToken  CancellationToken = default)

            => CommitAsync(Overwrite, null, null, null, CancellationToken);

        /// <summary>
        /// Make it the file, all of it at once - after asking again whether the
        /// login may, whether somebody locked the file meanwhile, whether it
        /// still fits, and whether the precondition holds for the file as it
        /// is then.
        /// </summary>
        /// <param name="Overwrite">Whether a file that is there by now is replaced.</param>
        /// <param name="Precondition">What has to hold for the file as it is right before it is replaced.</param>
        /// <param name="Sha256">The SHA-256 of what was written, where the writer knows it - for one written from the start to the end.</param>
        /// <param name="LastModified">The time of the last change the file is to have, where the writer says.</param>
        /// <param name="CancellationToken">Stops the commit; the file then stays as it was.</param>
        public async ValueTask<FileEntry> CommitAsync(Boolean            Overwrite,
                                                      Precondition?      Precondition,
                                                      String?            Sha256,
                                                      DateTimeOffset?    LastModified       = null,
                                                      CancellationToken  CancellationToken  = default)
        {

            var entry = await view.CommitAsync(File, storage, staged, Overwrite, Precondition, Sha256, LastModified, CancellationToken).ConfigureAwait(false);

            Committed = true;

            return entry;

        }

        #endregion

        #region EnsureRoomAsync(Length, ...)

        /// <summary>
        /// Nothing, where the file may grow to the given length and still fit
        /// into what the login may keep; QuotaExceeded otherwise - to be asked
        /// while it is written, so that what does not fit stops early. The
        /// commit asks once more.
        /// </summary>
        public ValueTask EnsureRoomAsync(Int64              Length,
                                         CancellationToken  CancellationToken = default)

            => view.RequireRoomAsync(File, Length, CancellationToken);

        #endregion

        #region DisposeAsync()

        /// <summary>
        /// Done with it: thrown away, where it was not committed.
        /// </summary>
        public ValueTask DisposeAsync()

            => staged.DisposeAsync();

        #endregion

    }

}
