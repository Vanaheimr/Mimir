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
    /// The trash and the old versions: what is removed or replaced through
    /// Mimir - by any protocol, or by another server this one follows - is kept
    /// for a while.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Not kept: what is changed on the disk itself, behind Mimir's back; empty
    /// files that are replaced; and the notes of operating systems and office
    /// programs, which come and go by themselves (<see cref="IsNoise"/>).
    /// </para>
    /// <para>
    /// Of a file that changes often not every version stays: one a minute of
    /// the last hour, one an hour of the last day, one a day before that - each
    /// time the oldest, which is the file as it was when that minute, hour or
    /// day began. So whatever happens to a file today, the version of last
    /// night is still there. The last one of every file always stays until it
    /// is too old.
    /// </para>
    /// <para>
    /// A login with a quota may keep as much again in old versions and trash.
    /// And where the disk runs full, the oldest goes first - but nothing of the
    /// last hour.
    /// </para>
    /// </remarks>
    public sealed class Versions
    {

        #region Data

        private readonly ConcurrentDictionary<String, KeptStore>  stores = new (StringComparer.Ordinal);
        private readonly VirtualFileSystem                        fileSystem;
        private readonly TimeProvider                             clock;

        /// <summary>
        /// What is kept whatever happens to the disk: the time to notice.
        /// </summary>
        private static readonly TimeSpan graceTime = TimeSpan.FromHours(1);

        #endregion

        #region Properties

        /// <summary>
        /// How long something is kept; zero, the default, for not at all.
        /// </summary>
        public TimeSpan  KeepFor      { get; set; } = TimeSpan.Zero;

        /// <summary>
        /// Whether anything is kept.
        /// </summary>
        public Boolean   Enabled
            => KeepFor > TimeSpan.Zero;

        /// <summary>
        /// How many bytes are free on the disk of a directory, and how many it
        /// has; null where that cannot be told.
        /// </summary>
        internal Func<String, (Int64 Free, Int64 Total)?>  DiskSpace    { get; set; } = SpaceOf;

        #endregion

        #region Constructor(s)

        internal Versions(VirtualFileSystem  FileSystem,
                          TimeProvider?      Clock)
        {
            this.fileSystem  = FileSystem;
            this.clock       = Clock ?? TimeProvider.System;
        }

        #endregion


        #region (static) IsNoise(Name)

        /// <summary>
        /// Whether a file is one that programs make and remove by themselves,
        /// many times a day, and that nobody ever looks for.
        /// </summary>
        public static Boolean IsNoise(String Name)

            => Name.StartsWith("._", StringComparison.Ordinal) ||
               Name.StartsWith("~$", StringComparison.Ordinal) ||
               Name.StartsWith(".~lock.", StringComparison.Ordinal) ||
               Name.Equals(".DS_Store",    StringComparison.OrdinalIgnoreCase) ||
               Name.Equals("Thumbs.db",    StringComparison.OrdinalIgnoreCase) ||
               Name.Equals("desktop.ini",  StringComparison.OrdinalIgnoreCase);

        #endregion

        #region (internal) StoreOf(Storage, Inside)

        /// <summary>
        /// Where the thing is kept, and its path there: in the private
        /// directory or mount it is in - also when it is changed through a
        /// mount of the directory above. Null for a storage in memory.
        /// </summary>
        internal (KeptStore Store, VirtualPath Path, String? Login)? StoreOf(IStorage     Storage,
                                                                             VirtualPath  Inside)
        {

            var owner = fileSystem.Owner(Storage, Inside, Below: true);

            return owner is (ReplicaRoot root, VirtualPath path) && root.Storage is LocalStorage owned  ? (Of(owned), path, root.Login)
                 : Storage is LocalStorage local && !Inside.IsRoot                                       ? (Of(local), Inside, null)
                 :                                                                                         null;

        }

        private KeptStore Of(LocalStorage Storage)

            => stores.GetOrAdd(Storage.RootDirectory, _ => new KeptStore(Storage));

        #endregion


        #region (internal) KeepReplaced(Storage, Inside, Current, Login, NewSha256)

        /// <summary>
        /// The file as it is now, kept before another content replaces it. Null
        /// where there is nothing worth keeping; otherwise the one who asked
        /// takes it back where the replacing fails.
        /// </summary>
        /// <param name="Storage">Where the file is.</param>
        /// <param name="Inside">Its path there.</param>
        /// <param name="Current">What it is now; null where there is none.</param>
        /// <param name="Login">Who replaces it; null for another server.</param>
        /// <param name="NewSha256">The SHA-256 of what replaces it, where it is known: the same content replaces nothing.</param>
        internal Kept? KeepReplaced(IStorage       Storage,
                                    VirtualPath    Inside,
                                    StorageEntry?  Current,
                                    String?        Login,
                                    String?        NewSha256)
        {

            if (!Enabled || Current is not { IsDirectory: false, Length: > 0 } || IsNoise(Inside.Name) ||
                Storage is not LocalStorage local ||
                StoreOf(Storage, Inside) is not var (store, path, owner))
                return null;

            var sha256  = fileSystem.Hashes.Find(Storage, Inside, Current);

            if (sha256 is not null && sha256 == NewSha256)
                return null;

            var file    = local.PhysicalOf(Inside);
            var now     = clock.GetUtcNow();
            var moved   = false;

            var item    = new KeptItem(KeptStore.NewId(now), path, KeptReason.Replaced, false, now, Login, Current.Length, Current.LastModified, sha256);

            Guarded(Inside, () => store.Add(item, content => {

                try
                {
                    // A second name for the same bytes: the file is there all
                    // the time, until the new one takes its name.
                    File.CreateHardLink(content, file);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException or NotSupportedException)
                {
                    // A file system without them: the name is free for a moment.
                    File.Move(file, content);
                    moved = true;
                }

            }));

            Limit(store, path, owner);

            return new Kept(store, item, moved ? file : null);

        }

        #endregion

        #region (internal) DeleteAsync(Storage, Inside, Recursive, Current, Login, ...)

        /// <summary>
        /// The file or directory gone from its place - kept where it is worth
        /// keeping, and removed otherwise.
        /// </summary>
        internal async ValueTask DeleteAsync(IStorage           Storage,
                                             VirtualPath        Inside,
                                             Boolean            Recursive,
                                             StorageEntry?      Current,
                                             String?            Login,
                                             CancellationToken  CancellationToken)
        {

            if (!Enabled || Current is null || Inside.IsRoot || IsNoise(Inside.Name) ||
                Storage is not LocalStorage local ||
                StoreOf(Storage, Inside) is not var (store, path, owner))
            {
                await Storage.DeleteAsync(Inside, Recursive, CancellationToken).ConfigureAwait(false);
                return;
            }

            var physical  = local.PhysicalOf(Inside);
            var length    = Current.Length;

            if (Current.IsDirectory)
            {

                // An empty one is nothing to bring back; and one that is not
                // empty is refused by the storage, where it is not recursive.
                if (!Recursive || !new DirectoryInfo(physical).EnumerateFileSystemInfos().Any())
                {
                    await Storage.DeleteAsync(Inside, Recursive, CancellationToken).ConfigureAwait(false);
                    return;
                }

                length = SizeOf(physical);

            }

            var now   = clock.GetUtcNow();

            var item  = new KeptItem(KeptStore.NewId(now), path, KeptReason.Deleted, Current.IsDirectory, now, Login, length, Current.LastModified,
                                     fileSystem.Hashes.Find(Storage, Inside, Current));

            Guarded(Inside, () => store.Add(item, content => {
                if (Current.IsDirectory)
                    Directory.Move(physical, content);
                else
                    File.Move(physical, content);
            }));

            Limit(store, path, owner);

        }

        #endregion

        #region (internal) Moved(Storage, From, To, Login)

        /// <summary>
        /// Something moved: its old versions are found under the new path too.
        /// </summary>
        internal void Moved(IStorage     Storage,
                            VirtualPath  From,
                            VirtualPath  To,
                            Boolean      IsDirectory,
                            String?      Login)
        {

            if (!Enabled ||
                StoreOf(Storage, From) is not var (store, from, _) ||
                StoreOf(Storage, To)   is not var (target, to,  _) ||
                !ReferenceEquals(store, target) ||
                !store.Knows(from))
                return;

            var now = clock.GetUtcNow();

            try
            {
                store.Add(new KeptItem(KeptStore.NewId(now), to, KeptReason.Moved, IsDirectory, now, Login, 0, now, null, from), null);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // It moved; its old versions are still found where it was.
            }

        }

        #endregion


        #region (internal) History(Storage, Inside)

        /// <summary>
        /// The old versions of the file, the newest first.
        /// </summary>
        internal IReadOnlyList<KeptItem> History(IStorage     Storage,
                                                 VirtualPath  Inside)

            => StoreOf(Storage, Inside) is var (store, path, _)
                   ? [ .. store.History(path).Reverse() ]
                   : [];

        #endregion

        #region (internal) Trash(Storage, Inside)

        /// <summary>
        /// What was removed below the path and can be brought back, the newest
        /// first: every directory, and every file that is not there again.
        /// </summary>
        /// <returns>The things, each with its store and its path in the storage asked about.</returns>
        internal IReadOnlyList<(KeptStore Store, KeptItem Item, VirtualPath Inside)> Trash(IStorage     Storage,
                                                                                           VirtualPath  Inside)
        {

            if (Storage is not LocalStorage local)
                return [];

            var here  = new Dictionary<String, KeptStore>(StringComparer.Ordinal) { [local.RootDirectory] = Of(local) };

            // Where the directory shows private directories or other mounts,
            // what was removed there is there.
            foreach (var root in fileSystem.Roots())
                if (root.Storage is LocalStorage other &&
                    (StorageKeys.Locate(other,   VirtualPath.Root, Storage) is not null ||
                     StorageKeys.Locate(Storage, Inside,           other)   is not null))
                    here.TryAdd(other.RootDirectory, Of(other));

            var found = new List<(KeptStore, KeptItem, VirtualPath)>();

            foreach (var store in here.Values.Where(store => store.Storage.IsAvailable))
                foreach (var item in store.All())
                {

                    if (item.Reason != KeptReason.Deleted ||
                        StorageKeys.Locate(store.Storage, item.Path, Storage) is not VirtualPath shown ||
                        !shown.StartsWith(Inside))
                        continue;

                    if (!item.IsDirectory &&
                        (store.At(item.Path)[^1].Id != item.Id || IsThere(store, item.Path)))
                        continue;

                    found.Add((store, item, shown));

                }

            return [ .. found.OrderByDescending(entry => entry.Item2.At).ThenByDescending(entry => entry.Item2.Id, StringComparer.Ordinal) ];

        }

        private static Boolean IsThere(KeptStore Store, VirtualPath Path)
        {
            try
            {
                var physical = Store.Storage.PhysicalOf(Path);
                return File.Exists(physical) || Directory.Exists(physical);
            }
            catch (VirtualFileSystemException)
            {
                return false;
            }
        }

        #endregion

        #region (internal) Open(Store, Item)

        /// <summary>
        /// The content of a file that was kept.
        /// </summary>
        internal static Stream Open(KeptStore  Store,
                                    KeptItem   Item)
        {

            try
            {
                return new FileStream(Store.ContentOf(Item.Id),
                                      FileMode.Open,
                                      FileAccess.Read,
                                      FileShare.ReadWrite | FileShare.Delete,
                                      81920,
                                      FileOptions.Asynchronous | FileOptions.SequentialScan);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                throw Gone();
            }

        }

        #endregion

        #region (internal) Restore(Store, Item, Storage, Inside)

        /// <summary>
        /// What was removed back in the virtual file system, at the given place,
        /// where nothing is.
        /// </summary>
        internal void Restore(KeptStore     Store,
                              KeptItem      Item,
                              LocalStorage  Storage,
                              VirtualPath   Inside)
        {

            var content   = Store.ContentOf(Item.Id);
            var physical  = Storage.PhysicalOf(Inside);

            if (!File.Exists(content) && !Directory.Exists(content))
            {
                Store.Forget(Item.Id);
                throw Gone();
            }

            Guarded(Inside, () => {

                if (Item.IsDirectory)
                    Directory.Move(content, physical);
                else
                    File.Move(content, physical, overwrite: false);

                Store.Forget(Item.Id);

            });

        }

        #endregion

        #region (internal) Purge(Store, Item)

        /// <summary>
        /// The thing gone for good - and with a file that is not there again,
        /// every old version of it: whoever removes a file for good does not
        /// mean only its last one.
        /// </summary>
        internal void Purge(KeptStore  Store,
                            KeptItem   Item)
        {

            if (Item is { Reason: KeptReason.Deleted, IsDirectory: false } && !IsThere(Store, Item.Path))
                foreach (var version in Store.At(Item.Path))
                    if (!version.IsDirectory)
                        Store.Purge(version.Id);

            Store.Purge(Item.Id);

        }

        #endregion


        #region SweepAsync(...)

        /// <summary>
        /// Everything that is too old, too much or no longer one of the versions
        /// that stay gone - on every disk that is there.
        /// </summary>
        public async Task SweepAsync(CancellationToken CancellationToken = default)
        {

            if (!Enabled)
                return;

            foreach (var root in fileSystem.Roots())
            {

                CancellationToken.ThrowIfCancellationRequested();

                if (root.Storage is not LocalStorage local || !Directory.Exists(local.RootDirectory))
                    continue;

                var store = Of(local);

                foreach (var item in store.All())
                    if (item.At < clock.GetUtcNow() - KeepFor)
                        store.Purge(item.Id);

                foreach (var path in store.All().Where(item => item.Reason != KeptReason.Moved).Select(item => item.Path).Distinct())
                    Thin(store, path);

                Limit(store, null, root.Login);
                store.RemoveOrphans(clock.GetUtcNow() - KeepFor);

                await Task.Yield();

            }

        }

        #endregion

        #region (private) Thin(Store, Path) / Limit(Store, Path, Login)

        /// <summary>
        /// Of the versions of one file, the oldest of every minute, hour or day.
        /// </summary>
        private void Thin(KeptStore    Store,
                          VirtualPath  Path)
        {

            var now    = clock.GetUtcNow();
            var files  = Store.At(Path).Where(item => !item.IsDirectory).ToArray();
            var had    = new HashSet<(TimeSpan, Int64)>();

            foreach (var item in files.SkipLast(1))
            {

                var age     = now - item.At;
                var every   = age < TimeSpan.FromHours(1) ? TimeSpan.FromMinutes(1)
                            : age < TimeSpan.FromDays (1) ? TimeSpan.FromHours  (1)
                            :                               TimeSpan.FromDays   (1);

                if (!had.Add((every, item.At.UtcTicks / every.Ticks)))
                    Store.Purge(item.Id);

            }

        }

        /// <summary>
        /// No more than the login's quota allows, and than the disk can spare.
        /// </summary>
        private void Limit(KeptStore     Store,
                           VirtualPath?  Path,
                           String?       Login)
        {

            if (Path is VirtualPath path)
                Thin(Store, path);

            var tooMuch  = Login is not null && fileSystem.Accounts.Find(Login)?.Quota is Int64 quota
                               ? Store.Bytes - quota
                               : 0;

            var space    = DiskSpace(Store.Storage.RootDirectory);

            var missing  = space is (Int64 free, Int64 total)
                               ? Math.Min(total / 20, 10L << 30) - free
                               : 0;

            if (tooMuch <= 0 && missing <= 0)
                return;

            var now = clock.GetUtcNow();

            foreach (var item in Store.All())
            {

                if (item.Length == 0 || (tooMuch <= 0 && (missing <= 0 || now - item.At < graceTime)))
                    continue;

                if (Store.Purge(item.Id))
                {
                    tooMuch  -= item.Length;
                    missing  -= item.Length;
                }

            }

        }

        #endregion

        #region (private static) SizeOf(Directory) / SpaceOf(Directory) / Guarded(Inside, Action) / Gone()

        private static Int64 SizeOf(String Directory)

            => new DirectoryInfo(Directory).EnumerateFiles("*", new EnumerationOptions {
                                                                    RecurseSubdirectories  = true,
                                                                    IgnoreInaccessible     = true,
                                                                    AttributesToSkip       = FileAttributes.ReparsePoint
                                                                }).Sum(file => file.Length);

        private static (Int64, Int64)? SpaceOf(String Directory)
        {
            try
            {
                var drive = new DriveInfo(Directory);
                return (drive.AvailableFreeSpace, drive.TotalSize);
            }
            catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>
        /// What the disk refuses said as what it means: nothing was changed.
        /// </summary>
        private static void Guarded(VirtualPath  Inside,
                                    Action       Action)
        {
            try
            {
                Action();
            }
            catch (Exception e) when (e is FileNotFoundException)
            {
                throw VirtualFileSystemException.About(VirtualFileSystemError.NotFound, "There is nothing at '{0}'.", Inside);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw VirtualFileSystemException.About(VirtualFileSystemError.AccessDenied,
                                                       "'{0}' stays as it is: what is removed or replaced goes to the trash, and that failed: {1}", Inside, e.Message);
            }
        }

        internal static VirtualFileSystemException Gone()

            => new (VirtualFileSystemError.NotFound, "This is no longer kept.");

        #endregion

    }


    /// <summary>
    /// A file kept right before it is replaced.
    /// </summary>
    internal sealed class Kept(KeptStore  Store,
                               KeptItem   Item,
                               String?    MovedFrom)
    {

        /// <summary>
        /// It was not replaced after all: as if nothing had been kept.
        /// </summary>
        public void Undo()
        {

            if (MovedFrom is not null)
            {
                try
                {
                    File.Move(Store.ContentOf(Item.Id), MovedFrom, overwrite: false);
                    Store.Forget(Item.Id);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Somebody else has the name by now: then it is an old version.
                }
            }

            else
                Store.Purge(Item.Id);

        }

    }

}
