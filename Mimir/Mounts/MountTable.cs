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

using System.Diagnostics.CodeAnalysis;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// What a login may do with a mount.
    /// </summary>
    public enum Access
    {

        /// <summary>
        /// Nothing - not even know that it is there.
        /// </summary>
        None   = 0,

        /// <summary>
        /// See and download what is in it.
        /// </summary>
        Read   = 1,

        /// <summary>
        /// Read, and upload, make, rename, move and remove as well.
        /// </summary>
        Write  = 2

    }


    /// <summary>
    /// Who may do what with a mount: a login by its name, a group as "@name",
    /// or every login as "*".
    /// </summary>
    /// <param name="Principal">"achim", "@family" or "*".</param>
    /// <param name="Access">What they may do.</param>
    public sealed record MountGrant(String  Principal,
                                    Access  Access)
    {

        /// <summary>
        /// Whether the grant is for the given login.
        /// </summary>
        public Boolean AppliesTo(Account Account)

            => Principal switch {
                   "*"                       => true,
                   ['@', .. var group]       => Account.IsIn(group),
                   var login                 => login == Account.Login
               };

        /// <summary>
        /// Whether the text is something a grant can be for, and why not.
        /// </summary>
        public static Boolean IsPrincipal(String?                           Text,
                                          [NotNullWhen(false)] out String?  Problem)
        {

            Problem = null;

            return Text switch {
                       "*"                       => true,
                       ['@', .. var group]       => Accounts.IsName(group, out Problem),
                       var login                 => Accounts.IsName(login, out Problem)
                   };

        }

        public override String ToString()

            => $"{Principal}:{(Access == Access.Write ? "rw" : "r")}";

    }


    /// <summary>
    /// A directory of the server shown in the virtual file system: at a path
    /// there, to the logins it is granted to.
    /// </summary>
    /// <param name="Path">Where it is shown, e.g. "/shared/photos".</param>
    /// <param name="Directory">Where the files are on the server.</param>
    /// <param name="Grants">Who may do what with it.</param>
    public sealed record Mount(VirtualPath                Path,
                               String                     Directory,
                               IReadOnlyList<MountGrant>  Grants)
    {

        /// <summary>
        /// What the login may do here: the most any grant for it allows.
        /// </summary>
        public Access AccessFor(Account Account)

            => Grants.Where (grant => grant.AppliesTo(Account)).
                      Select(grant => grant.Access).
                      DefaultIfEmpty(Access.None).
                      Max();

    }


    /// <summary>
    /// The mounts of a Mimir server, kept in a JSON file - mounts.json - that
    /// is written anew after every change.
    /// </summary>
    /// <remarks>
    /// <para>
    /// No mount lies inside another, and none is the root or lies at or below
    /// "/home", where every login has its private directory. Mounts may share
    /// a directory that holds nothing but them: "/teams/a" and "/teams/b" make
    /// "/teams" a directory of Mimir's own, shown to whoever may see one of them.
    /// </para>
    /// <para>
    /// A relative directory is relative to the data directory of the server,
    /// so that a whole installation can move with its data.
    /// </para>
    /// </remarks>
    public sealed class MountTable
    {

        #region (private records) The file

        private sealed record MountsFile(List<MountRecord> Mounts);

        private sealed record MountRecord(String                       Path,
                                          String                       Directory,
                                          Dictionary<String, String>?  Access);

        #endregion

        #region Data

        private readonly Lock                  padlock = new();
        private          IReadOnlyList<Mount>  mounts;

        #endregion

        #region Properties

        /// <summary>
        /// The file the mounts are kept in; null for mounts only in memory.
        /// </summary>
        public String?               FilePath    { get; }

        /// <summary>
        /// Every mount, sorted by path.
        /// </summary>
        public IReadOnlyList<Mount>  All
            => mounts;

        /// <summary>
        /// Whether the file was there when this was made - false on a first start.
        /// </summary>
        public Boolean               FileExisted { get; }

        #endregion

        #region Events

        /// <summary>
        /// A mount was added, given other grants or removed - once the change
        /// is saved. Raised outside the lock: a handler may ask this again.
        /// </summary>
        public event Action?         Changed;

        #endregion

        #region Constructor(s)

        /// <summary>
        /// The mounts in the given file - none, where there is no file yet.
        /// </summary>
        /// <param name="FilePath">The file; null to keep the mounts in memory only.</param>
        public MountTable(String? FilePath)
        {

            this.FilePath = FilePath is not null
                                ? System.IO.Path.GetFullPath(FilePath)
                                : null;

            var file = this.FilePath is not null
                           ? JsonFile.Read<MountsFile>(this.FilePath)
                           : null;

            FileExisted = file is not null;

            var loaded = new List<Mount>();

            foreach (var record in file?.Mounts ?? [])
            {

                if (!VirtualPath.TryParse(record.Path, out var path, out var problem))
                    throw new InvalidDataException($"'{FilePath}': mount '{record.Path}': {problem}");

                var grants = new List<MountGrant>();

                foreach (var (principal, accessText) in record.Access ?? [])
                {

                    if (!MountGrant.IsPrincipal(principal, out problem))
                        throw new InvalidDataException($"'{FilePath}': mount '{record.Path}': {problem}");

                    if (!TryParseAccess(accessText, out var access))
                        throw new InvalidDataException($"'{FilePath}': mount '{record.Path}': '{accessText}' is no access - 'r' or 'rw'.");

                    grants.Add(new MountGrant(principal, access));

                }

                var mount = new Mount(path, record.Directory, grants);

                if (Problem(loaded, mount.Path) is String clash)
                    throw new InvalidDataException($"'{FilePath}': {clash}");

                loaded.Add(mount);

            }

            mounts = Sorted(loaded);

        }

        #endregion


        #region (static) TryParseAccess(Text, out Access) / AccessName(Access)

        /// <summary>
        /// An access as it is written: "r", "rw" - or "none".
        /// </summary>
        public static Boolean TryParseAccess(String? Text, out Access Access)
        {

            (var known, Access) = Text?.ToLowerInvariant() switch {
                                      "r"  or "read"            => (true,  Access.Read),
                                      "rw" or "write"           => (true,  Access.Write),
                                      "-"  or "none"            => (true,  Access.None),
                                      _                         => (false, Access.None)
                                  };

            return known;

        }

        /// <summary>
        /// An access as it is written: "r", "rw" or "none".
        /// </summary>
        public static String AccessName(Access Access)

            => Access switch {
                   Access.Read   => "r",
                   Access.Write  => "rw",
                   _             => "none"
               };

        #endregion

        #region Find(Path)

        /// <summary>
        /// The mount at exactly the given path, or null.
        /// </summary>
        public Mount? Find(VirtualPath Path)

            => mounts.FirstOrDefault(mount => mount.Path == Path);

        #endregion

        #region Add(Path, Directory, Grants)

        /// <summary>
        /// A new mount. The directory has to be there: a mount of a directory
        /// that is not - a disk not mounted yet - is a mistake to be told now,
        /// not a surprise for later.
        /// </summary>
        /// <param name="Path">Where it is to be shown.</param>
        /// <param name="Directory">Where the files are on the server; relative to the data directory where not absolute.</param>
        /// <param name="ResolvedDirectory">The directory as it is to be checked for, absolute; null not to check.</param>
        /// <param name="Grants">Who may do what with it; nobody anything, without.</param>
        public Mount Add(VirtualPath               Path,
                         String                    Directory,
                         String?                   ResolvedDirectory,
                         IEnumerable<MountGrant>?  Grants = null)
        {

            if (String.IsNullOrWhiteSpace(Directory))
                throw new ArgumentException("A mount needs a directory.", nameof(Directory));

            if (ResolvedDirectory is not null && !System.IO.Directory.Exists(ResolvedDirectory))
                throw new ArgumentException($"There is no directory '{ResolvedDirectory}'.", nameof(Directory));

            Mount mount;

            lock (padlock)
            {

                if (Problem(mounts, Path) is String problem)
                    throw new ArgumentException(problem, nameof(Path));

                mount = new Mount(Path, Directory, [ .. Grants ?? [] ]);

                Replace([ .. mounts, mount ]);

            }

            Raise();

            return mount;

        }

        #endregion

        #region Grant(Path, Principal, Access)

        /// <summary>
        /// What the principal may do with the mount from now on; <see cref="Access.None"/>
        /// takes the grant away.
        /// </summary>
        public Mount Grant(VirtualPath  Path,
                           String       Principal,
                           Access       Access)
        {

            if (!MountGrant.IsPrincipal(Principal, out var problem))
                throw new ArgumentException(problem, nameof(Principal));

            Mount changed;

            lock (padlock)
            {

                var mount   = Find(Path) ?? throw new ArgumentException($"There is no mount at '{Path}'.", nameof(Path));

                var grants  = mount.Grants.Where(grant => grant.Principal != Principal).ToList();

                if (Access != Access.None)
                    grants.Add(new MountGrant(Principal, Access));

                changed = mount with { Grants = grants };

                Replace([ .. mounts.Where(other => other.Path != Path), changed ]);

            }

            Raise();

            return changed;

        }

        #endregion

        #region SetGrants(Path, Grants)

        /// <summary>
        /// Who may do what with the mount from now on, all at once: whoever is
        /// not among them may nothing.
        /// </summary>
        public Mount SetGrants(VirtualPath              Path,
                               IEnumerable<MountGrant>  Grants)
        {

            var grants = Grants.Where(grant => grant.Access != Access.None).ToList();

            foreach (var grant in grants)
                if (!MountGrant.IsPrincipal(grant.Principal, out var problem))
                    throw new ArgumentException(problem, nameof(Grants));

            if (grants.Select(grant => grant.Principal).Distinct(StringComparer.Ordinal).Count() != grants.Count)
                throw new ArgumentException("Somebody is among them twice.", nameof(Grants));

            Mount changed;

            lock (padlock)
            {

                changed = (Find(Path) ?? throw new ArgumentException($"There is no mount at '{Path}'.", nameof(Path))) with { Grants = grants };

                Replace([ .. mounts.Where(other => other.Path != Path), changed ]);

            }

            Raise();

            return changed;

        }

        #endregion

        #region Remove(Path)

        /// <summary>
        /// The mount gone; whether there was one. The directory and what is in
        /// it stay on the disk.
        /// </summary>
        public Boolean Remove(VirtualPath Path)
        {

            lock (padlock)
            {

                if (Find(Path) is null)
                    return false;

                Replace([ .. mounts.Where(mount => mount.Path != Path) ]);

            }

            Raise();

            return true;

        }

        #endregion


        #region (private static) Problem(Mounts, Path)

        /// <summary>
        /// Why a mount cannot be at the given path, or null where it can.
        /// </summary>
        private static String? Problem(IEnumerable<Mount>  Mounts,
                                       VirtualPath         Path)
        {

            if (Path.IsRoot)
                return "The root cannot be a mount: it holds every login's private directory and the mounts.";

            if (Path.Segments[0] == VirtualFileSystem.HomeName)
                return $"'/{VirtualFileSystem.HomeName}' is every login's private directory; a mount cannot be there or below.";

            foreach (var other in Mounts)
            {

                if (other.Path == Path)
                    return $"There is a mount at '{Path}' already.";

                if (Path.StartsWith(other.Path))
                    return $"'{Path}' would be inside the mount '{other.Path}'.";

                if (other.Path.StartsWith(Path))
                    return $"The mount '{other.Path}' would be inside '{Path}'.";

            }

            return null;

        }

        #endregion

        #region (private) Replace(Mounts)

        /// <summary>
        /// The file first, then memory: a change that cannot be saved is not made.
        /// </summary>
        private void Replace(IEnumerable<Mount> Mounts)
        {

            var sorted = Sorted(Mounts);

            if (FilePath is not null)
                JsonFile.Write(FilePath,
                               new MountsFile([ .. sorted.Select(mount => new MountRecord(
                                                                              mount.Path.ToString(),
                                                                              mount.Directory,
                                                                              mount.Grants.ToDictionary(grant => grant.Principal,
                                                                                                        grant => AccessName(grant.Access))
                                                                          )) ]));

            mounts = sorted;

        }

        #endregion

        #region (private) Raise()

        /// <summary>
        /// Tell every handler of <see cref="Changed"/>; one that throws keeps
        /// neither the change nor the other handlers from happening.
        /// </summary>
        private void Raise()
        {

            foreach (var handler in Changed?.GetInvocationList().Cast<Action>() ?? [])
            {
                try
                {
                    handler();
                }
                catch
                {
                    // The change is made and saved; a handler that failed is its own problem.
                }
            }

        }

        #endregion

        #region (private static) Sorted(Mounts)

        private static IReadOnlyList<Mount> Sorted(IEnumerable<Mount> Mounts)

            => [ .. Mounts.OrderBy(mount => mount.Path) ];

        #endregion

    }

}
