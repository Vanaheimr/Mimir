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
using System.Security.Cryptography;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// The SHA-256 of files, as far as Mimir knows them: of every file written
    /// through it - hashed on the way to the disk, for nothing - and of every
    /// file somebody asked it to hash. In memory only.
    /// </summary>
    /// <remarks>
    /// A hash is kept with the length and the time of change the file had,
    /// and counts only while the file still has both: a file changed behind
    /// Mimir's back - on the disk itself, by another program - is hashed anew
    /// when the hash is asked for again.
    /// </remarks>
    public sealed class ContentHashes
    {

        #region (private record) Known

        private sealed record Known(Int64   Length,
                                    Int64   Ticks,
                                    String  Sha256);

        #endregion

        #region Data

        /// <summary>
        /// The most hashes kept; past it, the oldest half is forgotten.
        /// </summary>
        public const Int32 Capacity = 1_000_000;

        private readonly ConcurrentDictionary<String, Known> known = new (StringComparer.Ordinal);

        #endregion

        #region Properties

        /// <summary>
        /// How many hashes are known.
        /// </summary>
        public Int32 Count
            => known.Count;

        #endregion


        #region (internal) Find(Storage, Inside, Entry)

        /// <summary>
        /// The hash of the file, where it is known for it as it is now.
        /// </summary>
        internal String? Find(IStorage      Storage,
                              VirtualPath   Inside,
                              StorageEntry  Entry)

            => !Entry.IsDirectory &&
               known.TryGetValue(StorageKeys.Key(Storage, Inside), out var hash) &&
               hash.Length == Entry.Length &&
               hash.Ticks  == Entry.LastModified.UtcTicks
                   ? hash.Sha256
                   : null;

        #endregion

        #region (internal) Remember(Storage, Inside, Entry, Sha256)

        /// <summary>
        /// The hash of the file as it is now.
        /// </summary>
        internal void Remember(IStorage      Storage,
                               VirtualPath   Inside,
                               StorageEntry  Entry,
                               String?       Sha256)
        {

            var key = StorageKeys.Key(Storage, Inside);

            if (Sha256 is null || Entry.IsDirectory)
            {
                known.TryRemove(key, out _);
                return;
            }

            if (known.Count >= Capacity)
                foreach (var old in known.Keys.Take(Capacity / 2))
                    known.TryRemove(old, out _);

            known[key] = new Known(Entry.Length, Entry.LastModified.UtcTicks, Sha256);

        }

        #endregion

        #region (internal) Carry(Storage, From, To, Entry)

        /// <summary>
        /// The hash a file had at one path, for the same content at another:
        /// moved, or copied with its time of change.
        /// </summary>
        internal void Carry(IStorage      Storage,
                            VirtualPath   From,
                            StorageEntry  Before,
                            IStorage      ToStorage,
                            VirtualPath   To,
                            StorageEntry  After)
        {

            if (Find(Storage, From, Before) is String hash && Before.Length == After.Length)
                Remember(ToStorage, To, After, hash);

        }

        #endregion

        #region (internal) ComputeAsync(Storage, Inside, Entry, ...)

        /// <summary>
        /// The hash of the file - the known one, or one read from it now. One
        /// that changed while it was read is not remembered: the hash then is
        /// of no version the file ever had as a whole.
        /// </summary>
        internal async ValueTask<String> ComputeAsync(IStorage           Storage,
                                                      VirtualPath        Inside,
                                                      StorageEntry       Entry,
                                                      CancellationToken  CancellationToken)
        {

            if (Find(Storage, Inside, Entry) is String known)
                return known;

            String hash;

            await using (var content = await Storage.OpenReadAsync(Inside, CancellationToken).ConfigureAwait(false))
                hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(content, CancellationToken).ConfigureAwait(false));

            if (await Storage.StatAsync(Inside, CancellationToken).ConfigureAwait(false) is StorageEntry after &&
                after.Length == Entry.Length &&
                after.LastModified == Entry.LastModified)
                Remember(Storage, Inside, Entry, hash);

            return hash;

        }

        #endregion

    }

}
