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
    /// The trash and the old versions, as a login sees them: whoever may read
    /// a place may read what was there; whoever may write there may bring it
    /// back, and remove it for good.
    /// </summary>
    public sealed partial class FileSystemView
    {

        #region VersionsAsync         (File, ...)

        /// <summary>
        /// The old versions of a file, the newest first - also of one that was
        /// removed. None is no error.
        /// </summary>
        public ValueTask<IReadOnlyList<KeptEntry>> VersionsAsync(VirtualPath        File,
                                                                 CancellationToken  CancellationToken = default)
        {

            var stored = InStorage(File);

            // A disk that is not there, or a link on the way, says so.
            _ = (stored.Storage as LocalStorage)?.PhysicalOf(stored.Inside);

            return ValueTask.FromResult<IReadOnlyList<KeptEntry>>(
                       [ .. fileSystem.Versions.History(stored.Storage, stored.Inside).
                                                Select(item => new KeptEntry(File, item, stored.MayWrite)) ]
                   );

        }

        #endregion

        #region OpenVersionAsync      (File, Id, ...)

        /// <summary>
        /// An old version of the file, and its content - to be read from the
        /// start and disposed of.
        /// </summary>
        public ValueTask<(KeptEntry Entry, Stream Content)> OpenVersionAsync(VirtualPath        File,
                                                                             String             Id,
                                                                             CancellationToken  CancellationToken = default)
        {

            var (stored, store, item) = Version(File, Id);

            return ValueTask.FromResult((new KeptEntry(File, item, stored.MayWrite), Versions.Open(store, item)));

        }

        #endregion

        #region RestoreVersionAsync   (File, Id, ...)

        /// <summary>
        /// The file with the content of an old version. What it is now becomes
        /// an old version itself: nothing is lost by it.
        /// </summary>
        public async ValueTask<FileEntry> RestoreVersionAsync(VirtualPath        File,
                                                              String             Id,
                                                              CancellationToken  CancellationToken = default)
        {

            var (stored, store, item) = Version(File, Id);

            Writable(stored, "bring things back");

            await EnsureDirectoryAsync(File.Parent, CancellationToken).ConfigureAwait(false);

            await using var content = Versions.Open(store, item);

            return await WriteAsync(File, content, new WriteConditions { Overwrite = true, Length = item.Length }, CancellationToken).ConfigureAwait(false);

        }

        #endregion


        #region TrashAsync            (Directory, ...)

        /// <summary>
        /// What was removed below the directory and is still kept, the newest
        /// first - below the root, everywhere this login may read.
        /// </summary>
        public ValueTask<IReadOnlyList<KeptEntry>> TrashAsync(VirtualPath        Directory,
                                                              CancellationToken  CancellationToken = default)

            => ValueTask.FromResult<IReadOnlyList<KeptEntry>>([ .. TrashBelow(Directory).Select(found => found.Entry) ]);

        #endregion

        #region RestoreAsync          (Directory, Id, ...)

        /// <summary>
        /// Something from the trash, back where it was - with the directories
        /// it was in, where they are gone as well. Where something else is by
        /// now it gets a name beside it: "plan (restored).txt".
        /// </summary>
        /// <param name="Directory">Where to look for it: the directory it was in, or one above.</param>
        /// <param name="Id">Its id in the trash.</param>
        /// <param name="CancellationToken">Stops it before anything happened.</param>
        /// <returns>What it is now, and where.</returns>
        public async ValueTask<FileEntry> RestoreAsync(VirtualPath        Directory,
                                                       String             Id,
                                                       CancellationToken  CancellationToken = default)
        {

            var (stored, store, entry) = InTrash(Directory, Id);

            Writable(stored, "bring things back");

            var path = entry.Path;

            await EnsureDirectoryAsync(path.Parent, CancellationToken).ConfigureAwait(false);

            for (var number = 1; await stored.Storage.StatAsync(path.RelativeTo(stored.ShownAt), CancellationToken).ConfigureAwait(false) is not null; number++)
            {

                if (number > 99)
                    throw new VirtualFileSystemException(VirtualFileSystemError.AlreadyExists, $"There is something at '{entry.Path}' already.");

                path = Beside(entry.Path, entry.Item.IsDirectory, number);

            }

            var target = Writable(ResolveForCreate(path, $"bring '{path.Name}' back into"), "bring things back");

            RequireUnlocked(target, Descendants: false, Membership: true);

            await RequireRoom(target, path, entry.Item.Length, CancellationToken).ConfigureAwait(false);

            StorageEntry back;

            using (await fileSystem.Gates.EnterAsync(Key(target), CancellationToken).ConfigureAwait(false))
            {

                back = await Shown(target, async () => {

                           fileSystem.Versions.Restore(store, entry.Item, (LocalStorage) target.Storage, target.Inside);

                           return await target.Storage.StatAsync(target.Inside, CancellationToken.None).ConfigureAwait(false)
                                      ?? throw NotFound(path);

                       }).ConfigureAwait(false);

            }

            fileSystem.Hashes.Remember(target.Storage, target.Inside, back, entry.Item.Sha256);

            if (QuotaFor(target) is not null)
                fileSystem.Quotas.Adjust(Account.Login, entry.Item.Length);

            Record(ChangeKind.Created, target, target.Inside, null, back);

            return Entry(target, path, back);

        }

        #endregion

        #region PurgeAsync            (Directory, Id = null, ...)

        /// <summary>
        /// Something in the trash gone for good, with the old versions of it -
        /// or, without an id, everything in it from below the directory that
        /// this login may remove.
        /// </summary>
        /// <returns>How much of the trash is gone.</returns>
        public ValueTask<Int32> PurgeAsync(VirtualPath        Directory,
                                           String?            Id                  = null,
                                           CancellationToken  CancellationToken   = default)
        {

            if (Id is not null)
            {

                var (stored, store, entry) = InTrash(Directory, Id);

                Writable(stored, "remove things");
                fileSystem.Versions.Purge(store, entry.Item);

                return ValueTask.FromResult(1);

            }

            var purged = 0;

            foreach (var (stored, store, entry) in TrashBelow(Directory))
            {

                CancellationToken.ThrowIfCancellationRequested();

                if (!stored.MayWrite)
                    continue;

                fileSystem.Versions.Purge(store, entry.Item);
                purged++;

            }

            return ValueTask.FromResult(purged);

        }

        #endregion


        #region (internal) DiskSpaceAt(Directory)

        /// <summary>
        /// How much room the disk of the directory has, and how large it is;
        /// null where nobody can say.
        /// </summary>
        internal (Int64 Free, Int64 Total)? DiskSpaceAt(VirtualPath Directory)

            => Resolve(Directory) is Stored { Storage: LocalStorage storage }
                   ? fileSystem.Versions.DiskSpace(storage.RootDirectory)
                   : null;

        #endregion


        #region (private) InStorage(Path) / Version(File, Id) / InTrash(Directory, Id)

        /// <summary>
        /// The path, in a private directory or a mount - where a directory of
        /// Mimir's own has nothing of its own that could be kept.
        /// </summary>
        private Stored InStorage(VirtualPath Path)

            => Resolve(Path) as Stored
                   ?? throw new VirtualFileSystemException(VirtualFileSystemError.IsADirectory, $"'{Path}' is a directory, not a file.");

        private (Stored Stored, KeptStore Store, KeptItem Item) Version(VirtualPath  File,
                                                                        String       Id)
        {

            var stored = InStorage(File);

            return fileSystem.Versions.StoreOf(stored.Storage, stored.Inside) is var (store, path, _) &&
                   store.History(path).FirstOrDefault(item => item.Id == Id) is KeptItem item
                       ? (stored, store, item)
                       : throw Versions.Gone();

        }

        private (Stored Stored, KeptStore Store, KeptEntry Entry) InTrash(VirtualPath  Directory,
                                                                          String       Id)

            => TrashBelow(Directory).FirstOrDefault(found => found.Entry.Item.Id == Id) is { Stored: not null } found
                   ? found
                   : throw Versions.Gone();

        #endregion

        #region (private) TrashBelow(Directory)

        private IReadOnlyList<(Stored Stored, KeptStore Store, KeptEntry Entry)> TrashBelow(VirtualPath Directory)
        {

            var account  = fileSystem.Accounts.Find(Account.Login)
                               ?? throw new VirtualFileSystemException(VirtualFileSystemError.AccessDenied, $"There is no login '{Account.Login}' any more.");

            var target   = Resolve(Directory);

            var places   = target is Stored stored
                               ? [ stored ]
                               : Places(account).Where (place => place.ShownAt.StartsWith(Directory)).
                                                 Select(place => new Stored(place.ShownAt, place.Storage, VirtualPath.Root, place.ShownAt, place.Access, place.RootKind)).
                                                 ToArray();

            var seen     = new HashSet<String>(StringComparer.Ordinal);
            var found    = new List<(Stored, KeptStore, KeptEntry)>();

            // Where the login may write first: seen in two places, a thing is
            // shown where it can be brought back.
            foreach (var place in places.OrderByDescending(place => place.MayWrite))
                foreach (var (store, item, inside) in fileSystem.Versions.Trash(place.Storage, place.Inside))
                    if (seen.Add($"{store.Directory}|{item.Id}"))
                        found.Add((place, store, new KeptEntry(place.ShownAt.Append(inside), item, place.MayWrite)));

            return [ .. found.OrderByDescending(entry => entry.Item3.Item.At).ThenByDescending(entry => entry.Item3.Item.Id, StringComparer.Ordinal) ];

        }

        #endregion

        #region (private) EnsureDirectoryAsync(Directory, ...) / Beside(Path, IsDirectory, Number)

        private async ValueTask EnsureDirectoryAsync(VirtualPath        Directory,
                                                     CancellationToken  CancellationToken)
        {

            try
            {

                if ((await StatAsync(Directory, CancellationToken).ConfigureAwait(false)).IsDirectory)
                    return;

                throw new VirtualFileSystemException(VirtualFileSystemError.NotADirectory, $"'{Directory}' is a file, not a directory.");

            }
            catch (VirtualFileSystemException e) when (e.Error == VirtualFileSystemError.NotFound && !Directory.IsRoot)
            { }

            await EnsureDirectoryAsync(Directory.Parent, CancellationToken).ConfigureAwait(false);
            await CreateDirectoryAsync(Directory,        CancellationToken).ConfigureAwait(false);

        }

        private static VirtualPath Beside(VirtualPath  Path,
                                          Boolean      IsDirectory,
                                          Int32        Number)
        {

            var dot        = IsDirectory ? -1 : Path.Name.LastIndexOf('.');
            var extension  = dot > 0 ? Path.Name[dot..] : "";

            return Path.Parent.Combine($"{Path.Name[..^extension.Length]} (restored{(Number > 1 ? $" {Number}" : "")}){extension}");

        }

        #endregion

    }

}
