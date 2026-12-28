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
    /// A file or directory as a login sees it in the virtual file system.
    /// </summary>
    /// <param name="Path">Where it is, in the login's view.</param>
    /// <param name="IsDirectory">Whether it is a directory.</param>
    /// <param name="Length">Its length in bytes; 0 for a directory.</param>
    /// <param name="LastModified">When its content last changed.</param>
    /// <param name="CanWrite">Whether the login may change the file, or put something into the directory.</param>
    /// <param name="CanRemove">Whether the login may rename, move or remove it - never a mount point, "/home" or a directory of Mimir's own.</param>
    /// <param name="Kind">What it is to the virtual file system.</param>
    public sealed record FileEntry(VirtualPath     Path,
                                   Boolean         IsDirectory,
                                   Int64           Length,
                                   DateTimeOffset  LastModified,
                                   Boolean         CanWrite,
                                   Boolean         CanRemove,
                                   FileEntryKind   Kind)
    {

        /// <summary>
        /// Its name; empty for the root.
        /// </summary>
        public String   Name
            => Path.Name;

        /// <summary>
        /// A strong validator for the content of a file - which changes whenever
        /// its length or its time of change do - and null for a directory.
        /// </summary>
        public String?  ETag
            => IsDirectory
                   ? null
                   : $"\"{LastModified.UtcTicks:x}-{Length:x}\"";

        /// <summary>
        /// The SHA-256 of the file's content, as 64 lower-case hex digits -
        /// where Mimir knows it: for a file written through it, or hashed since
        /// it was asked for. Null for one it has not read yet, and a directory.
        /// </summary>
        /// <remarks>
        /// Not the ETag: knowing it means reading the whole file, and a listing
        /// of a folder of films must not read them all. The ETag changes with
        /// the length and the time of change, and so is had for nothing.
        /// </remarks>
        public String?  Sha256    { get; init; }

    }


    /// <summary>
    /// What a file or directory is to the virtual file system.
    /// </summary>
    public enum FileEntryKind
    {

        /// <summary>A file.</summary>
        File,

        /// <summary>A directory inside the private directory of a login or inside a mount.</summary>
        Directory,

        /// <summary>The private directory of the login, "/home".</summary>
        Home,

        /// <summary>The directory a mount is shown at.</summary>
        Mount,

        /// <summary>A directory Mimir makes up to hold mounts: the root, or "/teams" above "/teams/a".</summary>
        Virtual

    }


    /// <summary>
    /// The virtual file system of a Mimir server: the private directories of
    /// the logins below the data directory, and the mounts - and from them,
    /// for each login, the view of it that login has.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every login sees the same shape: its private directory at "/home", and
    /// every mount it may read at the mount's path. A mount it may not read is
    /// not there for it at all. Directories that only hold mounts - the root,
    /// "/teams" above "/teams/a" - are Mimir's own: they can be listed, and
    /// nothing can be put into them, renamed or removed.
    /// </para>
    /// <para>
    /// Nobody has rights beyond what the mounts grant: an administrator who
    /// is to see every private directory is given a mount of the directory
    /// they are in - <see cref="HomesDirectory"/> - like anybody else.
    /// </para>
    /// </remarks>
    public sealed class VirtualFileSystem
    {

        #region Data

        /// <summary>
        /// The name every login's private directory is shown under, in the root.
        /// </summary>
        public const String HomeName = "home";

        private readonly ConcurrentDictionary<String, IStorage> storages = new (StringComparer.Ordinal);

        private readonly Func<String, IStorage>  homeStorage;
        private readonly Func<Mount,  IStorage>  mountStorage;

        #endregion

        #region Properties

        /// <summary>
        /// Where the private directories and relative mounts are; null for a
        /// file system that keeps all of it in memory.
        /// </summary>
        public String?     DataDirectory     { get; }

        /// <summary>
        /// Where the private directories are: one per login, named as it.
        /// </summary>
        public String?     HomesDirectory
            => DataDirectory is not null
                   ? Path.Combine(DataDirectory, "homes")
                   : null;

        /// <summary>
        /// The logins.
        /// </summary>
        public Accounts    Accounts          { get; }

        /// <summary>
        /// The mounts.
        /// </summary>
        public MountTable  Mounts            { get; }

        /// <summary>
        /// The locks that are held, for every protocol.
        /// </summary>
        public LockTable      Locks          { get; }

        /// <summary>
        /// The changes made through Mimir, for the sync clients.
        /// </summary>
        public ChangeJournal  Journal        { get; }

        /// <summary>
        /// The SHA-256 of the files, as far as they are known.
        /// </summary>
        public ContentHashes  Hashes         { get; } = new ();

        /// <summary>
        /// How much each login keeps in its private directory.
        /// </summary>
        public Quotas         Quotas         { get; }

        /// <summary>
        /// The trash and the old versions - off, until it is said how long
        /// something is kept.
        /// </summary>
        public Versions       Versions       { get; }

        /// <summary>
        /// One gate per path, for a look and a change with nobody in between.
        /// </summary>
        internal PathGates    Gates          { get; } = new ();

        #endregion

        #region Constructor(s)

        /// <summary>
        /// The virtual file system of the given logins and mounts, on the disk.
        /// </summary>
        /// <param name="DataDirectory">Where the private directories are, and what relative mount directories are relative to.</param>
        /// <param name="Accounts">The logins.</param>
        /// <param name="Mounts">The mounts.</param>
        /// <param name="Clock">What time it is, for the locks - the system's, but for tests.</param>
        /// <param name="JournalCapacity">How many changes the journal keeps for the sync clients.</param>
        public VirtualFileSystem(String         DataDirectory,
                                 Accounts       Accounts,
                                 MountTable     Mounts,
                                 TimeProvider?  Clock            = null,
                                 Int32          JournalCapacity  = 10_000)
        {

            this.DataDirectory  = Path.GetFullPath(DataDirectory);
            this.Accounts       = Accounts;
            this.Mounts         = Mounts;
            this.Locks          = new LockTable(Clock);
            this.Journal        = new ChangeJournal(JournalCapacity, Clock);
            this.Quotas         = new Quotas(this, Clock);
            this.Versions       = new Versions(this, Clock);

            homeStorage         = login => new LocalStorage(Path.Combine(HomesDirectory!, login), CreateRoot: true);
            mountStorage        = mount => new LocalStorage(ResolveDirectory(mount.Directory));

            Watch();

        }

        /// <summary>
        /// A virtual file system whose storages are made by the given functions -
        /// <see cref="MemoryStorage"/>s in the tests.
        /// </summary>
        /// <param name="Accounts">The logins.</param>
        /// <param name="Mounts">The mounts.</param>
        /// <param name="HomeStorage">The private directory of a login, by its name.</param>
        /// <param name="MountStorage">The storage of a mount.</param>
        /// <param name="Clock">What time it is, for the locks - the system's, but for tests.</param>
        /// <param name="JournalCapacity">How many changes the journal keeps for the sync clients.</param>
        public VirtualFileSystem(Accounts                Accounts,
                                 MountTable              Mounts,
                                 Func<String, IStorage>  HomeStorage,
                                 Func<Mount,  IStorage>  MountStorage,
                                 TimeProvider?           Clock            = null,
                                 Int32                   JournalCapacity  = 10_000)
        {

            this.Accounts       = Accounts;
            this.Mounts         = Mounts;
            this.Locks          = new LockTable(Clock);
            this.Journal        = new ChangeJournal(JournalCapacity, Clock);
            this.Quotas         = new Quotas(this, Clock);
            this.Versions       = new Versions(this, Clock);
            this.homeStorage    = HomeStorage;
            this.mountStorage   = MountStorage;

            Watch();

        }

        /// <summary>
        /// What a login sees changes as a whole when the mounts change, or its
        /// groups: its sync clients are told to list everything again.
        /// </summary>
        private void Watch()
        {

            var groups = new ConcurrentDictionary<String, String>(StringComparer.Ordinal);

            foreach (var account in Accounts.All)
                groups[account.Login] = String.Join(',', account.Groups);

            Mounts.  Changed += () => Journal.RecordRescan(null);

            // A new password or quota changes nothing the login sees.
            Accounts.Changed += login => {

                var now = Accounts.Find(login) is Account account
                              ? String.Join(',', account.Groups)
                              : null;

                var before = now is not null
                                 ? groups.TryGetValue(login, out var had) ? had : null
                                 : groups.TryRemove(login, out var removed) ? removed : null;

                if (now is not null)
                    groups[login] = now;

                if (now != before)
                    Journal.RecordRescan(login);

                if (now is null)
                    Quotas.Forget(login);

            };

        }

        #endregion


        #region For(Account)

        /// <summary>
        /// The virtual file system as the given login sees it.
        /// </summary>
        public FileSystemView For(Account Account)

            => new (this, Account);

        #endregion

        #region ResolveDirectory(Directory)

        /// <summary>
        /// A mount's directory as a full path: relative ones below the data directory.
        /// </summary>
        public String ResolveDirectory(String Directory)

            => DataDirectory is not null
                   ? Path.GetFullPath(Directory, DataDirectory)
                   : Directory;

        #endregion


        #region (internal) Roots() / Owner(Storage, Inside, Below = false)

        /// <summary>
        /// Everywhere files are: the private directory of every
        /// login, every mount.
        /// </summary>
        internal IEnumerable<ReplicaRoot> Roots()
        {

            foreach (var account in Accounts.All)
                yield return new ReplicaRoot("home/" + account.Login, HomeOf(account.Login), account.Login);

            foreach (var mount in Mounts.All)
                yield return new ReplicaRoot("mount" + mount.Path, StorageOf(mount), null);

        }

        /// <summary>
        /// The root a place on a storage belongs to, and where it is in there:
        /// the one whose directory is the deepest - a private directory before
        /// a mount of the directory of all of them.
        /// </summary>
        /// <param name="Storage">A storage.</param>
        /// <param name="Inside">A place there.</param>
        /// <param name="Below">Whether the place has to be below the root, and not the root itself: whose thing it is, rather than what it is.</param>
        internal (ReplicaRoot Root, VirtualPath Path)? Owner(IStorage     Storage,
                                                            VirtualPath  Inside,
                                                            Boolean      Below   = false)
        {

            (ReplicaRoot Root, VirtualPath Path)? best = null;
            var bestDepth = -1;

            foreach (var root in Roots())
            {

                if (StorageKeys.Locate(Storage, Inside, root.Storage) is not VirtualPath path || (Below && path.IsRoot))
                    continue;

                var depth = root.Storage is LocalStorage local
                                ? local.RootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length
                                : 0;

                if (depth > bestDepth || (depth == bestDepth && root.Login is not null && best?.Root.Login is null))
                {
                    best      = (root, path);
                    bestDepth = depth;
                }

            }

            return best;

        }

        #endregion

        #region (internal) HomeOf(Login) / StorageOf(Mount)

        internal IStorage HomeOf(String Login)

            => storages.GetOrAdd($"home:{Login}", _ => homeStorage(Login));

        internal IStorage StorageOf(Mount Mount)

            => storages.GetOrAdd($"mount:{Mount.Path}:{Mount.Directory}", _ => mountStorage(Mount));

        #endregion

    }

}
