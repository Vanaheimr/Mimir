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

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// How much each login keeps in its private directory - counted once by
    /// going through all of it, and from then on kept up to date by every
    /// change made through Mimir.
    /// </summary>
    /// <remarks>
    /// What is changed behind Mimir's back - on the disk itself, or through
    /// a mount of the private directories - is seen when the directory is
    /// counted again: at the latest <see cref="RecountAfter"/> after the last
    /// count, when it is asked for next.
    /// </remarks>
    public sealed class Quotas
    {

        #region (private record) Count

        private sealed record Count(Int64           Bytes,
                                    DateTimeOffset  Counted);

        #endregion

        #region Data

        private readonly ConcurrentDictionary<String, Count>  counts  = new (StringComparer.Ordinal);
        private readonly VirtualFileSystem                    fileSystem;
        private readonly TimeProvider                         clock;

        #endregion

        #region Properties

        /// <summary>
        /// How long a count is trusted before the directory is counted again.
        /// </summary>
        public TimeSpan  RecountAfter  { get; init; } = TimeSpan.FromMinutes(10);

        #endregion

        #region Constructor(s)

        internal Quotas(VirtualFileSystem  FileSystem,
                        TimeProvider?      Clock)
        {
            this.fileSystem  = FileSystem;
            this.clock       = Clock ?? TimeProvider.System;
        }

        #endregion


        #region UsedAsync(Login, ...)

        /// <summary>
        /// How many bytes the login keeps in its private directory.
        /// </summary>
        public async ValueTask<Int64> UsedAsync(String             Login,
                                                CancellationToken  CancellationToken = default)
        {

            var now = clock.GetUtcNow();

            if (counts.TryGetValue(Login, out var count) && now - count.Counted < RecountAfter)
                return count.Bytes;

            var storage  = fileSystem.HomeOf(Login);
            var bytes    = storage.IsAvailable
                               ? await SizeAsync(storage, VirtualPath.Root, CancellationToken).ConfigureAwait(false)
                               : 0;

            counts[Login] = new Count(bytes, now);

            return bytes;

        }

        #endregion

        #region (internal) Adjust(Login, Bytes) / Forget(Login)

        /// <summary>
        /// The login keeps so many bytes more - or fewer, for a negative number.
        /// </summary>
        internal void Adjust(String  Login,
                             Int64   Bytes)
        {

            while (counts.TryGetValue(Login, out var count))
            {
                if (counts.TryUpdate(Login, count with { Bytes = Math.Max(0, count.Bytes + Bytes) }, count))
                    return;
            }

        }

        /// <summary>
        /// Count the login's directory again when it is asked for next.
        /// </summary>
        internal void Forget(String Login)

            => counts.TryRemove(Login, out _);

        #endregion

        #region (internal static) SizeAsync(Storage, Path, ...)

        /// <summary>
        /// How many bytes are at the path - all files below it, for a directory.
        /// </summary>
        internal static async ValueTask<Int64> SizeAsync(IStorage           Storage,
                                                         VirtualPath        Path,
                                                         CancellationToken  CancellationToken)
        {

            var entry = await Storage.StatAsync(Path, CancellationToken).ConfigureAwait(false);

            if (entry is null)
                return 0;

            if (!entry.IsDirectory)
                return entry.Length;

            var bytes    = 0L;
            var pending  = new Stack<VirtualPath>([ Path ]);

            while (pending.TryPop(out var directory))
            {

                CancellationToken.ThrowIfCancellationRequested();

                IReadOnlyList<StorageEntry> children;

                try
                {
                    children = await Storage.ListAsync(directory, CancellationToken).ConfigureAwait(false);
                }
                catch (VirtualFileSystemException e) when (e.Error is VirtualFileSystemError.NotFound or VirtualFileSystemError.NotADirectory)
                {
                    // Gone while it was counted.
                    continue;
                }

                foreach (var child in children)
                {
                    if (child.IsDirectory)
                        pending.Push(directory.Combine(child.Name));
                    else
                        bytes += child.Length;
                }

            }

            return bytes;

        }

        #endregion

    }

}
