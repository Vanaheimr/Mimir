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

namespace org.GraphDefined.Vanaheimr.Mimir.Tests
{

    /// <summary>
    /// The logins and the mounts, and the files they are kept in.
    /// </summary>
    [TestFixture]
    public class AccountsAndMountsTests
    {

        private String directory = null!;

        [SetUp]
        public void CreateDirectory()
        {
            directory = Path.Combine(Path.GetTempPath(), "mimir-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
        }

        [TearDown]
        public void RemoveDirectory()
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }


        #region Secret files

        [Test]
        [Platform(Exclude = "Win", Reason = "Modes are those of Linux and macOS.")]
        [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
        public void SecretFiles_AreForTheirOwnerAlone()
        {

            const UnixFileMode open = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                                      UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

            var config   = Path.Combine(directory, "config");
            var replica  = Path.Combine(config, "replication");

            new Accounts(Path.Combine(config, "users.json")).Add("alice", null);
            new Peers   (Path.Combine(config, "peers.json")).Add("b", new Uri("https://b.example.org/"), Peers.NewSecret(), null);

            using (var log = new ReplicationLog(replica))
                log.Append("config", VirtualPath.Parse("/totp/alice"), new ReplicaState(VersionVector.Empty, ReplicaKind.Document, false, 0, 0, null, "{}", log.NodeId));

            foreach (var path in Directory.EnumerateFileSystemEntries(config, "*", SearchOption.AllDirectories).Prepend(config))
                Assert.That(File.GetUnixFileMode(path) & open, Is.EqualTo(UnixFileMode.None), path);

            // As an earlier version left them.
            var journal  = Path.Combine(replica, "journal.jsonl");
            var half     = Path.Combine(replica, $".node.json.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(half, "half");
            File.SetUnixFileMode(journal, File.GetUnixFileMode(journal) | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            File.SetUnixFileMode(replica, File.GetUnixFileMode(replica) | open);

            Assert.That(PrivateFiles.IsPrivate(replica),                           Is.False);
            Assert.That(PrivateFiles.Restrict(replica, out var problems),          Is.EqualTo(2));
            Assert.That(problems,                                                  Is.Empty);
            Assert.That(File.GetUnixFileMode(journal) & open,                      Is.EqualTo(UnixFileMode.None));
            Assert.That(PrivateFiles.IsPrivate(replica),                           Is.True);
            Assert.That(File.Exists(half),                                         Is.False);

        }

        #endregion

        #region Accounts

        [TestCase("alice")]
        [TestCase("bob.smith")]
        [TestCase("x")]
        [TestCase("user_1-a")]
        [TestCase("0day")]
        public void IsName_Takes(String Name)
        {
            Assert.That(Accounts.IsName(Name, out _), Is.True);
        }

        [TestCase("")]
        [TestCase("Alice")]
        [TestCase(".hidden")]
        [TestCase("-dash")]
        [TestCase("a b")]
        [TestCase("a/b")]
        [TestCase("äöü")]
        [TestCase("abcdefghijklmnopqrstuvwxyz0123456")]
        public void IsName_Refuses(String Name)
        {
            Assert.That(Accounts.IsName(Name, out var problem), Is.False);
            Assert.That(problem, Is.Not.Empty);
        }

        [Test]
        public void Accounts_AreKept_AndReadAgain()
        {

            var file = Path.Combine(directory, "users.json");

            var accounts = new Accounts(file);
            accounts.Add("bob",   "bob's password",   [ "family" ]);
            accounts.Add("alice", "alice's password", [ "@family", "admins", "family" ]);

            var again = new Accounts(file);

            Assert.That(again.All.Select(account => account.Login),   Is.EqualTo(new[] { "alice", "bob" }));
            Assert.That(again.Find("alice")!.Groups,                  Is.EqualTo(new[] { "admins", "family" }));
            Assert.That(again.Authenticate("alice", "alice's password"), Is.Not.Null);
            Assert.That(File.ReadAllText(file), Does.Not.Contain("alice's password"));

        }

        [Test]
        public void Authenticate_TakesOnlyTheRightPassword()
        {

            var accounts = new Accounts(null);
            accounts.Add("alice", "a secret password");
            accounts.Add("nopass", null);

            Assert.That(accounts.Authenticate("alice",   "a secret password")?.Login, Is.EqualTo("alice"));
            Assert.That(accounts.Authenticate("alice",   "A secret password"),        Is.Null);
            Assert.That(accounts.Authenticate("alice",   ""),              Is.Null);
            Assert.That(accounts.Authenticate("nobody",  "a secret password"),        Is.Null);
            Assert.That(accounts.Authenticate("nopass",  "anything"),      Is.Null);

        }

        [Test]
        public void Accounts_Change_And_Go()
        {

            var accounts = new Accounts(Path.Combine(directory, "users.json"));
            accounts.Add("alice", "the old password");

            accounts.SetPassword("alice", "the new password");
            Assert.That(accounts.Authenticate("alice", "the old password"), Is.Null);
            Assert.That(accounts.Authenticate("alice", "the new password"), Is.Not.Null);

            accounts.SetGroups("alice", [ "team" ]);
            Assert.That(accounts.Find("alice")!.IsIn("team"), Is.True);

            Assert.That(accounts.Remove("alice"), Is.True);
            Assert.That(accounts.Remove("alice"), Is.False);
            Assert.That(new Accounts(Path.Combine(directory, "users.json")).Count, Is.Zero);

        }

        [Test]
        public void Accounts_RefuseDuplicatesAndBadNames()
        {

            var accounts = new Accounts(null);
            accounts.Add("alice", "xxxxxxxxxxxx");

            Assert.That(() => accounts.Add("alice", "yyyyyyyyyyyy"),                    Throws.ArgumentException);
            Assert.That(() => accounts.Add("Bad Name", "yyyyyyyyyyyy"),                 Throws.ArgumentException);
            Assert.That(() => accounts.Add("bob", "yyyyyyyyyyyy", [ "Bad Group" ]),     Throws.ArgumentException);
            Assert.That(() => accounts.SetPassword("nobody", "yyyyyyyyyyyy"),           Throws.ArgumentException);

        }

        [Test]
        public void APassword_HasTwelveCharactersAtLeast()
        {

            var accounts = new Accounts(null);

            Assert.That(() => accounts.Add("alice", "eleven chars"[..11]),  Throws.ArgumentException.With.Message.StartsWith("A password has 12 characters at least; this one has 11."));
            Assert.That(accounts.Find("alice"),                             Is.Null, "not added");

            accounts.Add("alice", "twelve chars");
            accounts.Add("nopass", null);

            Assert.That(() => accounts.SetPassword("alice", "short"),       Throws.ArgumentException);
            Assert.That(accounts.Authenticate("alice", "twelve chars"),     Is.Not.Null, "the old one is kept");

            // Counted as people count: eleven emoji are eleven characters, though
            // each is two in UTF-16.
            Assert.That(() => accounts.SetPassword("alice", String.Concat(Enumerable.Repeat("\U0001F511", 11))), Throws.ArgumentException);

            accounts.SetPassword("alice", String.Concat(Enumerable.Repeat("\U0001F511", 12)));
            accounts.SetPassword("alice", null);

            Assert.That(accounts.Find("alice")!.Password, Is.Null, "no password at all may still be given");

        }

        #endregion

        #region Mounts

        [Test]
        public void Mounts_AreKept_AndReadAgain()
        {

            var file    = Path.Combine(directory, "mounts.json");
            var mounts  = new MountTable(file);

            Assert.That(mounts.FileExisted, Is.False);

            mounts.Add(VirtualPath.Parse("/photos"), "photos", null, [ new MountGrant("@family", Access.Write) ]);
            mounts.Grant(VirtualPath.Parse("/photos"), "guest", Access.Read);

            var again = new MountTable(file);

            Assert.That(again.FileExisted, Is.True);

            var mount = again.Find(VirtualPath.Parse("/photos"))!;

            Assert.That(mount.Directory, Is.EqualTo("photos"));
            Assert.That(mount.Grants.OrderBy(grant => grant.Principal).Select(grant => grant.ToString()),
                        Is.EqualTo(new[] { "@family:rw", "guest:r" }));

        }

        [Test]
        public void Mounts_DoNotOverlap()
        {

            var mounts = new MountTable(null);
            mounts.Add(VirtualPath.Parse("/teams/a"), "a", null);

            Assert.That(() => mounts.Add(VirtualPath.Root,                     "x", null), Throws.ArgumentException);
            Assert.That(() => mounts.Add(VirtualPath.Parse("/home"),           "x", null), Throws.ArgumentException);
            Assert.That(() => mounts.Add(VirtualPath.Parse("/home/x"),         "x", null), Throws.ArgumentException);
            Assert.That(() => mounts.Add(VirtualPath.Parse("/teams/a"),        "x", null), Throws.ArgumentException);
            Assert.That(() => mounts.Add(VirtualPath.Parse("/teams/a/inner"),  "x", null), Throws.ArgumentException);
            Assert.That(() => mounts.Add(VirtualPath.Parse("/teams"),          "x", null), Throws.ArgumentException);

            Assert.That(() => mounts.Add(VirtualPath.Parse("/teams/b"),        "b", null), Throws.Nothing);

        }

        [Test]
        public void Mounts_NeedTheirDirectory_WhereItIsChecked()
        {

            var mounts = new MountTable(null);

            Assert.That(() => mounts.Add(VirtualPath.Parse("/usb"), "/mnt/usb", Path.Combine(directory, "not-there")),
                        Throws.ArgumentException.With.Message.Contains("not-there"));

        }

        [Test]
        public void Grants_AddUp_ToTheMost()
        {

            var alice  = new Account("alice", null, [ "family" ], DateTimeOffset.UtcNow);
            var bob    = new Account("bob",   null, [],           DateTimeOffset.UtcNow);

            var mount  = new Mount(VirtualPath.Parse("/photos"), "photos", [
                                       new MountGrant("*",        Access.Read),
                                       new MountGrant("@family",  Access.Write)
                                   ]);

            Assert.That(mount.AccessFor(alice), Is.EqualTo(Access.Write));
            Assert.That(mount.AccessFor(bob),   Is.EqualTo(Access.Read));

            var mine   = new Mount(VirtualPath.Parse("/mine"), "mine", [ new MountGrant("alice", Access.Read) ]);

            Assert.That(mine.AccessFor(alice), Is.EqualTo(Access.Read));
            Assert.That(mine.AccessFor(bob),   Is.EqualTo(Access.None));

        }

        [Test]
        public void Grant_None_TakesTheGrantAway()
        {

            var mounts = new MountTable(null);
            var path   = VirtualPath.Parse("/photos");

            mounts.Add(path, "photos", null, [ new MountGrant("alice", Access.Write) ]);
            mounts.Grant(path, "alice", Access.None);

            Assert.That(mounts.Find(path)!.Grants, Is.Empty);
            Assert.That(() => mounts.Grant(path, "Bad Name", Access.Read), Throws.ArgumentException);
            Assert.That(() => mounts.Grant(VirtualPath.Parse("/nothing"), "alice", Access.Read), Throws.ArgumentException);

        }

        [Test]
        public void BrokenFiles_AreSaidToBeBroken()
        {

            var file = Path.Combine(directory, "mounts.json");

            File.WriteAllText(file, "{ \"mounts\": [ { \"path\": \"/../etc\", \"directory\": \"/etc\" } ] }");
            Assert.That(() => new MountTable(file), Throws.TypeOf<InvalidDataException>());

            File.WriteAllText(file, "{ not json");
            Assert.That(() => new MountTable(file), Throws.TypeOf<InvalidDataException>());

        }

        #endregion

    }

}
