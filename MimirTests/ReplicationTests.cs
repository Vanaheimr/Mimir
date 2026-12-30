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

using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.SSH;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir.Tests
{

    /// <summary>
    /// Two servers that replicate: each with its own directories, its own
    /// journal, its own port - in one process.
    /// </summary>
    [TestFixture]
    public class ReplicationTests
    {

        #region (class) Node

        internal sealed class Node : IAsyncDisposable
        {

            public required String             Name;
            public required String             Root;
            public required Accounts           Accounts;
            public required MountTable         Mounts;
            public required VirtualFileSystem  FileSystem;
            public required SshKeys            SshKeys;
            public required Shares             Shares;
            public required ReplicationLog     Log;
            public required Peers              Peers;
            public required Replicator         Replicator;
            public required MimirServer        Server;

            public Uri Base
                => new ($"http://localhost:{Server.Port}/");

            public String Homes
                => Path.Combine(Root, "homes");

            public String Team
                => Path.Combine(Root, "team");

            public FileSystemView View(String Login)
                => FileSystem.For(Accounts.Find(Login)!);

            public static async Task<Node> Start(String            Name,
                                                 String            Base,
                                                 Boolean           TeamMount  = true,
                                                 Action<Accounts>? Seed       = null,
                                                 TimeProvider?     Clock      = null)
            {

                var root      = Path.Combine(Base, Name);
                Directory.CreateDirectory(Path.Combine(root, "team"));

                var accounts  = new Accounts(null);
                Seed?.Invoke(accounts);

                var mounts    = new MountTable(null);
                if (TeamMount)
                    mounts.Add(P("/team"), Path.Combine(root, "team"), null, [ new MountGrant("*", Access.Write) ]);

                var fileSystem = new VirtualFileSystem(accounts,
                                                       mounts,
                                                       login => new LocalStorage(Path.Combine(root, "homes", login), CreateRoot: true),
                                                       mount => new LocalStorage(mount.Directory));

                var sshKeys    = new SshKeys(Path.Combine(root, "ssh"));
                var shares     = new Shares(null);
                var log        = new ReplicationLog(Path.Combine(root, "replication"), Clock: Clock);
                var peers      = new Peers(null);
                var replicator = new Replicator(fileSystem, sshKeys, shares, log, peers, Clock: Clock, Totp: new TotpSecrets(Path.Combine(root, "totp")), Passkeys: new Passkeys(Path.Combine(root, "passkeys"))) {
                                     PollWait  = TimeSpan.FromSeconds(5),
                                     RetryMin  = TimeSpan.FromMilliseconds(200),
                                     ScanInterval = TimeSpan.FromSeconds(1)
                                 };

                var server     = await MimirServer.Start(new MimirServerOptions {
                                                             FileSystem     = fileSystem,
                                                             ListenAddress  = IPvXAddress.Localhost,
                                                             Port           = 0,
                                                             Shares         = shares,
                                                             Replication    = replicator
                                                         });

                return new Node {
                           Name        = Name,
                           Root        = root,
                           Accounts    = accounts,
                           Mounts      = mounts,
                           FileSystem  = fileSystem,
                           SshKeys     = sshKeys,
                           Shares      = shares,
                           Log         = log,
                           Peers       = peers,
                           Replicator  = replicator,
                           Server      = server
                       };

            }

            public async ValueTask DisposeAsync()
            {
                await Replicator.DisposeAsync();
                await Server.DisposeAsync();
                Log.Dispose();
            }

        }

        #endregion

        #region Set-up

        /// <summary>
        /// The clock of all servers: the system's, set forward.
        /// </summary>
        private sealed class AheadClock : TimeProvider
        {

            public TimeSpan Ahead { get; set; }

            public override DateTimeOffset GetUtcNow()
                => base.GetUtcNow() + Ahead;

        }

        private AheadClock clock = null!;

        private const String Secret = "a-secret-the-two-servers-share-0123456789";

        private String  root  = null!;
        private Node    a     = null!;
        private Node    b     = null!;

        [SetUp]
        public async Task Start()
        {

            root  = Path.Combine(Path.GetTempPath(), "mimir-replication-tests", Guid.NewGuid().ToString("N"));

            clock = new AheadClock();
            a     = await Node.Start("a", root, Seed: accounts => accounts.Add("alice", "alices-password", [ "family" ]), Clock: clock);
            b     = await Node.Start("b", root, Clock: clock);

            Pair(a, b);

            await a.Replicator.ScanAsync();
            await b.Replicator.ScanAsync();
            await SyncAll();

        }

        [TearDown]
        public async Task Stop()
        {

            await a.DisposeAsync();
            await b.DisposeAsync();

            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);

        }

        private static void Pair(Node A, Node B)
        {
            A.Peers.Add(B.Name, B.Base, Secret, null);
            B.Peers.Add(A.Name, A.Base, Secret, null);
        }

        /// <summary>
        /// Both servers once more alike: each records what changed here, and
        /// asks the other - twice, so that what the second learned reaches the
        /// first.
        /// </summary>
        private async Task SyncAll()
        {
            await a.Replicator.SettleAsync();
            await b.Replicator.SettleAsync();
            await b.Replicator.SyncAsync();
            await a.Replicator.SyncAsync();
            await b.Replicator.SyncAsync();
        }

        private static VirtualPath P(String Path)
            => VirtualPath.Parse(Path);

        private static MemoryStream Bytes(String Text)
            => new (Encoding.UTF8.GetBytes(Text));

        private static async Task Write(Node Node, String Path, String Text, DateTimeOffset? Time = null)
        {
            var view = Node.View("alice");
            await view.WriteAsync(P(Path), Bytes(Text), Overwrite: true);
            if (Time is DateTimeOffset time)
                await view.SetLastModifiedAsync(P(Path), time);
        }

        private static async Task<String?> Read(Node Node, String Path)
        {
            try
            {
                await using var stream = await Node.View("alice").OpenReadAsync(P(Path));
                return await new StreamReader(stream).ReadToEndAsync();
            }
            catch (VirtualFileSystemException e) when (e.Error == VirtualFileSystemError.NotFound)
            {
                return null;
            }
        }

        private static async Task<String[]> Names(Node Node, String Directory)
            => [ .. (await Node.View("alice").ListAsync(P(Directory))).Select(entry => entry.Path.Name).Order(StringComparer.Ordinal) ];

        #endregion


        #region Version vectors and the journal

        [Test]
        public void VersionVector_ComparesAndMerges()
        {

            var empty  = VersionVector.Empty;
            var a1     = empty.With("aaaa", 1);
            var a2     = a1.With("aaaa", 2);
            var b1     = a1.With("bbbb", 1);
            var c1     = a1.With("cccc", 1);

            Assert.That(empty.Compare(empty),  Is.EqualTo(VersionOrder.Equal));
            Assert.That(a1.Compare(a2),        Is.EqualTo(VersionOrder.Before));
            Assert.That(a2.Compare(a1),        Is.EqualTo(VersionOrder.After));
            Assert.That(b1.Compare(c1),        Is.EqualTo(VersionOrder.Concurrent));
            Assert.That(a2.Compare(b1),        Is.EqualTo(VersionOrder.Concurrent));

            var merged = b1.Merge(c1).Merge(a2);

            Assert.That(merged.ToString(),     Is.EqualTo("{aaaa:2, bbbb:1, cccc:1}"));
            Assert.That(merged.Compare(b1),    Is.EqualTo(VersionOrder.After));
            Assert.That(merged.Compare(c1),    Is.EqualTo(VersionOrder.After));
            Assert.That(() => a2.With("aaaa", 2), Throws.InstanceOf<ArgumentOutOfRangeException>());

        }

        [Test]
        public void ReplicationLog_IsReadAgain_KeepsTheLastStateOnly_AndANewIdWithoutItsJournal()
        {

            var directory = Path.Combine(root, "log");
            String id;

            using (var log = new ReplicationLog(directory))
            {

                id = log.NodeId;

                for (var i = 1; i <= 3; i++)
                    log.AppendLocal("home/alice", P("/x.txt"), sequence => new ReplicaState(VersionVector.Empty.With(log.NodeId, sequence), ReplicaKind.File, false, i, i, new String('a', 64), null, log.NodeId));

                log.AppendLocal("home/alice", P("/y"), sequence => new ReplicaState(VersionVector.Empty.With(log.NodeId, sequence), ReplicaKind.Directory, false, 0, 0, null, null, log.NodeId));

                Assert.That(log.Last,  Is.EqualTo(4));
                Assert.That(log.Count, Is.EqualTo(2));

            }

            using (var log = new ReplicationLog(directory))
            {

                Assert.That(log.NodeId, Is.EqualTo(id));
                Assert.That(log.Last,   Is.EqualTo(4));
                Assert.That(log.Find("home/alice", P("/x.txt"))!.State.Length, Is.EqualTo(3));

                var since = log.Since(1, 10, out var more);

                Assert.That(since.Select(entry => entry.Sequence), Is.EqualTo(new Int64[] { 3, 4 }), "the first two states of /x.txt are gone");
                Assert.That(more, Is.False);

            }

            File.Delete(Path.Combine(directory, "journal.jsonl"));

            using (var log = new ReplicationLog(directory))
                Assert.That(log.NodeId, Is.Not.EqualTo(id), "its old numbers are known to the peers: it counts anew as another server");

        }

        #endregion

        #region Files

        [Test]
        public async Task AFile_WrittenOnOne_IsOnTheOther_WithItsTime_AndSHA256()
        {

            var time = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

            await a.View("alice").CreateDirectoryAsync(P("/home/trips"));
            await Write(a, "/home/trips/plan.txt", "to the north", time);
            await Write(a, "/team/notes.txt",      "for everybody");

            await SyncAll();

            Assert.That(b.Accounts.Find("alice"), Is.Not.Null, "the login came with its files");
            Assert.That(await Read(b, "/home/trips/plan.txt"), Is.EqualTo("to the north"));
            Assert.That(await Read(b, "/team/notes.txt"),      Is.EqualTo("for everybody"));

            var onA = await a.View("alice").StatAsync(P("/home/trips/plan.txt"));
            var onB = await b.View("alice").StatAsync(P("/home/trips/plan.txt"));

            Assert.That(onB.LastModified, Is.EqualTo(time),           "the time of the change is kept - and with it the ETag");
            Assert.That(onB.Length,       Is.EqualTo(onA.Length));
            Assert.That(await b.View("alice").HashAsync(P("/home/trips/plan.txt")),
                        Is.EqualTo(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("to the north")))));

            Assert.That(File.Exists(Path.Combine(b.Team, "notes.txt")), "a mount replicates into the directory of the mount of the same name");

        }

        [Test]
        public async Task Changes_ComeBack_NotOnceMore()
        {

            await Write(a, "/home/one.txt", "1");
            await SyncAll();

            var lastA  = a.Log.Last;
            var lastB  = b.Log.Last;

            Assert.That(await b.Replicator.SyncAsync(), Is.EqualTo(0));
            Assert.That(await a.Replicator.SyncAsync(), Is.EqualTo(0));

            Assert.That(a.Log.Last, Is.EqualTo(lastA), "what came back from the other is known here: no new version");
            Assert.That(b.Log.Last, Is.EqualTo(lastB));

        }

        [Test]
        public async Task Removing_Moving_AndDirectories_Replicate()
        {

            await a.View("alice").CreateDirectoryAsync(P("/home/old"));
            await Write(a, "/home/old/a.txt", "A");
            await Write(a, "/home/old/b.txt", "B");
            await Write(a, "/home/gone.txt",  "soon gone");
            await SyncAll();

            Assert.That(await Names(b, "/home/old"), Is.EqualTo(new[] { "a.txt", "b.txt" }));

            await a.View("alice").MoveAsync(P("/home/old"), P("/home/new"), Overwrite: false);
            await a.View("alice").DeleteAsync(P("/home/gone.txt"), Recursive: false);
            await SyncAll();

            Assert.That(await Names(b, "/home"),          Is.EqualTo(new[] { "new" }));
            Assert.That(await Names(b, "/home/new"),      Is.EqualTo(new[] { "a.txt", "b.txt" }));
            Assert.That(await Read (b, "/home/new/b.txt"), Is.EqualTo("B"));

            await b.View("alice").DeleteAsync(P("/home/new"), Recursive: true);
            await SyncAll();

            Assert.That(await Names(a, "/home"), Is.Empty, "a directory removed with what is in it, the other way round");

        }

        [Test]
        public async Task ChangedAtTheSameTime_TheLaterChangeIsKept_AndTheOtherBesideIt()
        {

            await Write(a, "/home/report.txt", "the first draft");
            await SyncAll();

            var earlier  = new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);
            var later    = earlier.AddMinutes(5);

            await Write(a, "/home/report.txt", "as A has it", earlier);
            await Write(b, "/home/report.txt", "as B has it", later);
            await SyncAll();

            var copy = $"report.sync-conflict-20261210-080000-{a.Replicator.NodeId[..8]}.txt";

            foreach (var node in new[] { a, b })
            {
                Assert.That(await Read (node, "/home/report.txt"),  Is.EqualTo("as B has it"), node.Name);
                Assert.That(await Read (node, "/home/" + copy),     Is.EqualTo("as A has it"), node.Name);
                Assert.That(await Names(node, "/home"),             Is.EqualTo(new[] { "report.sync-conflict-20261210-080000-" + a.Replicator.NodeId[..8] + ".txt", "report.txt" }), node.Name);
            }

            Assert.That(a.Replicator.Status().Single().Conflicts + b.Replicator.Status().Single().Conflicts, Is.GreaterThan(0));

            // And no more after that.
            var lastA = a.Log.Last;
            await SyncAll();
            Assert.That(a.Log.Last, Is.EqualTo(lastA));

        }

        [Test]
        public async Task RemovedOnOne_ChangedOnTheOther_TheChangeIsKept()
        {

            await Write(a, "/home/keep.txt", "1");
            await SyncAll();

            await a.View("alice").DeleteAsync(P("/home/keep.txt"), Recursive: false);
            await Write(b, "/home/keep.txt", "2 - still wanted");
            await SyncAll();

            Assert.That(await Read(a, "/home/keep.txt"), Is.EqualTo("2 - still wanted"));
            Assert.That(await Read(b, "/home/keep.txt"), Is.EqualTo("2 - still wanted"));

        }

        [Test]
        public async Task ADirectoryRemovedOnOne_WhileSomethingCameInOnTheOther_IsKept_WithThat()
        {

            await a.View("alice").CreateDirectoryAsync(P("/home/d"));
            await Write(a, "/home/d/old.txt", "old");
            await SyncAll();

            await a.View("alice").DeleteAsync(P("/home/d"), Recursive: true);
            await Write(b, "/home/d/new.txt", "new, unseen by a");
            await SyncAll();

            foreach (var node in new[] { a, b })
                Assert.That(await Names(node, "/home/d"), Is.EqualTo(new[] { "new.txt" }), node.Name);

        }

        [Test]
        public async Task WhatChangesBehindMimirsBack_IsFoundByTheScan()
        {

            Directory.CreateDirectory(Path.Combine(b.Homes, "alice"));
            File.WriteAllText(Path.Combine(b.Homes, "alice", "by-hand.txt"), "written with an editor");

            await b.Replicator.ScanAsync();
            await SyncAll();

            Assert.That(await Read(a, "/home/by-hand.txt"), Is.EqualTo("written with an editor"));

        }

        [Test]
        public async Task AMountThatIsNotThere_RemovesNothingElsewhere()
        {

            await Write(a, "/team/stays.txt", "on B");
            await SyncAll();

            Directory.Delete(a.Team, recursive: true);

            await a.Replicator.ScanAsync();
            await SyncAll();

            Assert.That(await Read(b, "/team/stays.txt"), Is.EqualTo("on B"));
            Assert.That(a.Log.Find("mount/team", P("/stays.txt"))!.State.Deleted, Is.False);

        }

        [Test]
        public async Task AMount_TheOtherDoesNotHave_ComesOnceItHasIt()
        {

            await using var c = await Node.Start("c", root, TeamMount: false);

            Pair(a, c);

            await Write(a, "/team/early.txt", "before c had /team");
            await a.Replicator.SettleAsync();
            await c.Replicator.SyncAsync();

            Assert.That(Directory.GetFiles(c.Team), Is.Empty);

            c.Mounts.Add(P("/team"), c.Team, null, [ new MountGrant("*", Access.Write) ]);

            await c.Replicator.SyncAsync();

            Assert.That(File.ReadAllText(Path.Combine(c.Team, "early.txt")), Is.EqualTo("before c had /team"));

        }

        #endregion

        #region The configuration

        [Test]
        public async Task LetterBoxes_AndPasskeys_Replicate_AsDocumentsOfTheirOwn()
        {

            var (drop, token)  = a.Shares.Create("alice", P("/team"), Kind: ShareKind.Drop, Label: "Hello", MaxBytes: 1000);
            var passkey        = new Hermod.Passkeys.Passkey("an-id", [ 1, 2, 3 ], -7, 0, [ "internal" ], true, true, true, Guid.Empty, "Laptop", DateTimeOffset.UtcNow, null);

            a.Shares.Arrived(drop.Id, 100);
            a.Replicator.Passkeys.Add("alice", new LoginPasskey(passkey, "example.org"));

            await SyncAll();

            var there = b.Shares.Find(token);

            Assert.That(there?.Kind,      Is.EqualTo(ShareKind.Drop), "never as a link to read");
            Assert.That(there!.Label,     Is.EqualTo("Hello"));
            Assert.That(there.MaxBytes,   Is.EqualTo(1000));
            Assert.That(there.Received,   Is.Zero, "every server counts its own");

            // A server from before letter boxes knows "shares" only, and would
            // show the directory to whoever has the link.
            var documents = b.Log.Below("config", VirtualPath.Root).Select(entry => entry.Path.ToString()).ToArray();

            Assert.That(documents, Does.Contain($"/drops/{drop.Id}"));
            Assert.That(documents, Does.Not.Contain($"/shares/{drop.Id}"));

            var other = b.Replicator.Passkeys.Of("alice").Single();

            Assert.That(other.Domain,             Is.EqualTo("example.org"));
            Assert.That(other.Passkey.PublicKey,  Is.EqualTo(new Byte[] { 1, 2, 3 }));

            b.Shares.Remove(drop.Id);
            b.Replicator.Passkeys.Remove("alice", "an-id");

            await SyncAll();

            Assert.That(a.Shares.Find(token),                Is.Null);
            Assert.That(a.Replicator.Passkeys.Of("alice"),   Is.Empty);

        }

        [Test]
        public async Task WhatAnotherServerChanges_IsKeptHere_AsAnOldVersion()
        {

            a.FileSystem.Versions.KeepFor = b.FileSystem.Versions.KeepFor = TimeSpan.FromDays(30);

            await Write(a, "/team/plan.txt", "one");
            await SyncAll();

            await Write(a, "/team/plan.txt", "two");
            await SyncAll();

            Assert.That((await b.View("alice").VersionsAsync(P("/team/plan.txt"))).Count, Is.EqualTo(1));

            await a.View("alice").DeleteAsync(P("/team/plan.txt"), Recursive: false);
            await SyncAll();

            var thing = (await b.View("alice").TrashAsync(P("/"))).Single();

            await b.View("alice").RestoreAsync(P("/"), thing.Item.Id);
            await SyncAll();

            Assert.That(await Read(a, "/team/plan.txt"), Is.EqualTo("two"), "brought back there, it is back here");

        }

        [Test]
        public async Task Logins_TheirPasswords_AndLinks_Replicate()
        {

            a.Accounts.Add("bob", "bobs-first-password");
            await SyncAll();

            using (var client = Basic(b, "bob", "bobs-first-password"))
                Assert.That((await client.GetAsync("api/v1/session")).StatusCode, Is.EqualTo(HttpStatusCode.OK), "bob signs in on b with the password a gave him");

            b.Accounts.SetPassword("bob", "bobs-second-password");
            await Write(a, "/home/shared.txt", "for a link");
            var (share, token) = a.Shares.Create("alice", P("/home/shared.txt"));
            await SyncAll();

            using (var client = Basic(a, "bob", "bobs-second-password"))
                Assert.That((await client.GetAsync("api/v1/session")).StatusCode, Is.EqualTo(HttpStatusCode.OK), "and the new one, set on b, on a");

            Assert.That(b.Shares.Find(token)?.Id, Is.EqualTo(share.Id), "the link works on b as well");

            a.Accounts.Remove("bob");
            a.Shares.Remove(share.Id);
            await SyncAll();

            Assert.That(b.Accounts.Find("bob"), Is.Null);
            Assert.That(b.Shares.Find(token),   Is.Null);

        }

        [Test]
        public async Task AServerThatAsksBeforeItsFirstScan_KeepsWhatItHadFirst()
        {

            // c founded first, d later: each with its own carol, as two
            // servers each with a first login made up on their first start.
            await using var c = await Node.Start("c", root, Seed: accounts => accounts.Add("carol", "c-made-this-one"));
            await Task.Delay(50);
            await using var d = await Node.Start("d", root, Seed: accounts => accounts.Add("carol", "d-made-this-one"));

            Pair(c, d);

            await c.Replicator.ScanAsync();

            // d, which joins, asks c before it ever looked at what it has: its
            // carol is what it had first, not a change made since.
            await d.Replicator.SyncAsync();
            await c.Replicator.SyncAsync();
            await d.Replicator.SyncAsync();

            Assert.That(c.Accounts.Authenticate("carol", "c-made-this-one"), Is.Not.Null, "c keeps its carol");
            Assert.That(d.Accounts.Authenticate("carol", "c-made-this-one"), Is.Not.Null, "and d takes it: c was first");
            Assert.That(c.Accounts.Authenticate("carol", "d-made-this-one"), Is.Null);
            Assert.That(d.Accounts.Authenticate("carol", "d-made-this-one"), Is.Null);

        }

        [Test]
        public async Task SSHKeys_Replicate()
        {

            var line = SshPublicKey.FromHostKey(SshHostKey.GenerateEd25519(), "alice@laptop").ToAuthorizedKeyLine();

            Assert.That(a.SshKeys.TryAuthorize("alice", line, out _, out var refused), Is.True, refused);
            await SyncAll();

            Assert.That(b.SshKeys.DocumentOf("alice"), Is.EqualTo(a.SshKeys.DocumentOf("alice")));

        }

        #endregion

        #region The peers' API

        [Test]
        public async Task TheLog_IsOnlyForPeers_WithTheirSecret()
        {

            await Write(a, "/home/one.txt", "1");
            await a.Replicator.SettleAsync();

            using var client = new HttpClient { BaseAddress = a.Base };

            Assert.That((await client.GetAsync("api/v1/replication/log")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not-the-secret-not-the-secret-not-the-secret");
            Assert.That((await client.GetAsync("api/v1/replication/log")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

            using (var basic = Basic(a, "alice", "alices-password"))
                Assert.That((await basic.GetAsync("api/v1/replication/log")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "a login is no peer");

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Secret);

            using var response = await client.GetAsync("api/v1/replication/log?since=0&max=1");
            var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

            Assert.That(response.StatusCode,                   Is.EqualTo(HttpStatusCode.OK));
            Assert.That(json.GetProperty("node").GetString(),  Is.EqualTo(a.Replicator.NodeId));
            Assert.That(json.GetProperty("entries").GetArrayLength(), Is.EqualTo(1));
            Assert.That(json.GetProperty("more").GetBoolean(), Is.True);

            await using var lonely = await Node.Start("lonely", root);
            using var other = new HttpClient { BaseAddress = lonely.Base };
            other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Secret);

            Assert.That((await other.GetAsync("api/v1/replication/log")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "a server without peers replicates with nobody");

        }

        /// <summary>
        /// A peer's certificate: the pinned one, or one the system trusts -
        /// as a sync client takes it - so that a peer that gets its
        /// certificates from an ACME certificate authority stays a peer.
        /// </summary>
        [Test]
        public void APeersCertificate_IsThePinnedOne_OrOneTheSystemTrusts()
        {

            using var key          = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var certificate  = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=b.example.org", key, HashAlgorithmName.SHA256).
                                         CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));

            var pin    = Convert.ToHexStringLower(SHA256.HashData(certificate.RawData));
            var other  = new String('a', 64);
            var none   = System.Net.Security.SslPolicyErrors.None;
            var bad    = System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors;

            Assert.Multiple(() => {
                Assert.That(Replicator.Trusts(null,  certificate, none), Is.True,  "no pin: what the system trusts");
                Assert.That(Replicator.Trusts(null,  certificate, bad),  Is.False, "no pin: nothing else");
                Assert.That(Replicator.Trusts(pin,   certificate, bad),  Is.True,  "the pinned one, which nobody vouches for");
                Assert.That(Replicator.Trusts(other, certificate, bad),  Is.False, "another one nobody vouches for");
                Assert.That(Replicator.Trusts(other, certificate, none), Is.True,  "pinned another, but the system trusts this one: a renewed ACME certificate");
                Assert.That(Replicator.Trusts(pin,   null,        bad),  Is.False, "none at all");
            });

        }

        [Test]
        public async Task Running_AChangeArrives_WithoutBeingAsked()
        {

            a.Replicator.Start();
            b.Replicator.Start();

            await Write(a, "/home/live.txt", "here in a moment");

            var until = DateTime.UtcNow.AddSeconds(20);

            while (await Read(b, "/home/live.txt") is null && DateTime.UtcNow < until)
                await Task.Delay(100);

            Assert.That(await Read(b, "/home/live.txt"), Is.EqualTo("here in a moment"));

        }

        #endregion


        #region A later change with the same content

        /// <summary>
        /// Removed and put back while the other server did not look: it gets a
        /// later version of the very bytes it has.
        /// </summary>
        [Test]
        public async Task RemovedAndPutBack_TheOtherGoesOn()
        {

            var time = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

            await Write(a, "/home/back.txt", "the same");
            await SyncAll();

            await a.View("alice").DeleteAsync(P("/home/back.txt"), Recursive: false);
            await a.Replicator.SettleAsync();
            await Write(a, "/home/back.txt",  "the same", time);
            await Write(a, "/home/after.txt", "after it");
            await SyncAll();

            Assert.That(await Read(b, "/home/back.txt"),   Is.EqualTo("the same"));
            Assert.That(await Read(b, "/home/after.txt"),  Is.EqualTo("after it"), "what came after it arrives as well");
            Assert.That((await b.View("alice").StatAsync(P("/home/back.txt"))).LastModified, Is.EqualTo(time), "with the time of the change, and so the same ETag");
            Assert.That(await b.Replicator.SyncAsync(),    Is.EqualTo(0));

        }

        /// <summary>
        /// A conflict that the other server has settled already: what won is
        /// what is here, with a version that knows both changes.
        /// </summary>
        [Test]
        public async Task AConflict_SettledThere_ForTheChangeMadeHere_GoesOn()
        {

            await Write(a, "/home/both.txt", "before");
            await SyncAll();

            await Write(b, "/home/both.txt", "of b", new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
            await Write(a, "/home/both.txt", "of a", new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero));
            await SyncAll();
            await Write(b, "/home/after.txt", "after it");
            await SyncAll();

            foreach (var node in new[] { a, b })
            {
                Assert.That(await Read(node, "/home/both.txt"),    Is.EqualTo("of a"),      node.Name);
                Assert.That(await Read(node, "/home/after.txt"),   Is.EqualTo("after it"),  node.Name);
                Assert.That((await Names(node, "/home")).Count(name => name.StartsWith("both.sync-conflict-", StringComparison.Ordinal)), Is.EqualTo(1), node.Name);
            }

        }

        #endregion

        #region What was removed long ago

        private static Boolean Remembers(Node Node, String Path)
            => Node.Log.Find("mount/team", P(Path)) is not null;

        /// <summary>
        /// /team/old.txt was on every server, and is removed, and something
        /// came after that: it is not the last change of any.
        /// </summary>
        private async Task RemoveOldTxt()
        {

            await Write(a, "/team/old.txt", "of old");
            await SyncAll();
            Assert.That(await Read(b, "/team/old.txt"), Is.EqualTo("of old"));

            await a.View("alice").DeleteAsync(P("/team/old.txt"), Recursive: false);
            await Write(a, "/team/after.txt", "after it");

        }

        [Test]
        public async Task ARemoval_IsForgotten_AYearLater_OnceThePeerKnowsIt()
        {

            await RemoveOldTxt();
            await a.Replicator.SettleAsync();

            clock.Ahead = TimeSpan.FromDays(366);

            var (forgotten, waiting, peers) = a.Replicator.ForgetRemoved();

            Assert.That(forgotten,                   Is.EqualTo(0), "b does not know yet");
            Assert.That(waiting,                     Is.EqualTo(1));
            Assert.That(peers,                       Is.EqualTo(new[] { "b" }));

            await SyncAll();
            await SyncAll();

            Assert.That(await Read(b, "/team/old.txt"),          Is.Null);
            Assert.That(a.Replicator.ForgetRemoved().Forgotten,  Is.EqualTo(1));
            Assert.That(Remembers(a, "/old.txt"),                Is.False);

            // b learned of it a moment ago, and tells its own clients for a year.
            Assert.That(b.Replicator.ForgetRemoved().Forgotten,  Is.EqualTo(0));
            clock.Ahead = TimeSpan.FromDays(2 * 366);
            Assert.That(b.Replicator.ForgetRemoved().Forgotten,  Is.EqualTo(1));

            // It does not come back, whatever is asked for once more ...
            b.Mounts.Add(P("/more"), Path.Combine(b.Root, "team2"), null, [ new MountGrant("*", Access.Write) ]);
            await SyncAll();
            await SyncAll();

            Assert.That(await Read(a, "/team/old.txt"),    Is.Null);
            Assert.That(await Read(b, "/team/old.txt"),    Is.Null);
            Assert.That(await Read(b, "/team/after.txt"),  Is.EqualTo("after it"));

            // ... and its name can be used again.
            await Write(b, "/team/old.txt", "a new one");
            await SyncAll();

            Assert.That(await Read(a, "/team/old.txt"),    Is.EqualTo("a new one"));
            Assert.That(await Names(a, "/team"),           Is.EqualTo(new[] { "after.txt", "old.txt" }), "no conflict copy");

        }

        [Test]
        public async Task AName_UsedAgain_WhereOneServerForgotTheRemoval_AndTheOtherNot()
        {

            await RemoveOldTxt();
            await SyncAll();
            await SyncAll();

            clock.Ahead = TimeSpan.FromDays(366);

            Assert.That(b.Replicator.ForgetRemoved().Forgotten,  Is.EqualTo(1));
            Assert.That(Remembers(a, "/old.txt"),                Is.True);

            await Write(b, "/team/old.txt", "a new one");
            await SyncAll();
            await SyncAll();

            foreach (var node in new[] { a, b })
            {
                Assert.That(await Read (node, "/team/old.txt"),  Is.EqualTo("a new one"), node.Name);
                Assert.That(await Names(node, "/team"),          Is.EqualTo(new[] { "after.txt", "old.txt" }), node.Name);
            }

        }

        /// <summary>
        /// b knows of the removal, but a has not asked b since: what b said
        /// before - the file as it was - may still be on its way.
        /// </summary>
        [Test]
        public async Task ARemoval_IsNotForgotten_BeforeThePeerWasAskedOnceMore()
        {

            await RemoveOldTxt();
            await a.Replicator.SettleAsync();

            await b.Replicator.SyncAsync();
            await b.Replicator.SyncAsync();

            Assert.That(await Read(b, "/team/old.txt"),          Is.Null);

            clock.Ahead = TimeSpan.FromDays(366);
            Assert.That(a.Replicator.ForgetRemoved().Forgotten,  Is.EqualTo(0));

            await a.Replicator.SyncAsync();
            Assert.That(a.Replicator.ForgetRemoved().Forgotten,  Is.EqualTo(1));

        }

        [Test]
        public async Task APeerThatWasAway_StillLearnsOfTheRemoval_AndOneRemovedIsNotWaitedFor()
        {

            await using var c = await Node.Start("c", root, Clock: clock);
            const String other = "another-secret-two-servers-share-0123456789";

            a.Peers.Add("c", c.Base, other, null);
            c.Peers.Add("a", a.Base, other, null);

            await Write(a, "/team/old.txt", "of old");
            await SyncAll();
            await c.Replicator.SyncAsync();
            await a.Replicator.SyncAsync();
            Assert.That(await Read(c, "/team/old.txt"), Is.EqualTo("of old"));

            // c is off for more than a year.
            await RemoveOldTxt();
            await SyncAll();
            await SyncAll();
            clock.Ahead = TimeSpan.FromDays(400);

            var (forgotten, waiting, peers) = a.Replicator.ForgetRemoved();

            Assert.That(forgotten,  Is.EqualTo(0));
            Assert.That(waiting,    Is.EqualTo(1));
            Assert.That(peers,      Is.EqualTo(new[] { "c" }));

            await c.Replicator.SyncAsync();
            Assert.That(await Read(c, "/team/old.txt"), Is.Null, "removed there, and not brought back");
            await SyncAll();
            Assert.That(await Read(a, "/team/old.txt"), Is.Null);

            // Off again, and for good this time.
            await RemoveOldTxt();
            await SyncAll();
            await SyncAll();
            clock.Ahead = TimeSpan.FromDays(800);

            Assert.That(a.Replicator.ForgetRemoved().Peers,      Is.EqualTo(new[] { "c" }));
            a.Peers.Remove("c");
            Assert.That(a.Replicator.ForgetRemoved().Forgotten,  Is.EqualTo(1));

        }

        [Test]
        public async Task Running_ARemovalIsForgotten_WithoutBeingAsked()
        {

            await RemoveOldTxt();
            await SyncAll();

            clock.Ahead = TimeSpan.FromDays(366);

            a.Replicator.Start();
            b.Replicator.Start();

            var until = DateTime.UtcNow.AddSeconds(30);

            while ((Remembers(a, "/old.txt") || Remembers(b, "/old.txt")) && DateTime.UtcNow < until)
                await Task.Delay(100);

            Assert.That(Remembers(a, "/old.txt"),        Is.False);
            Assert.That(Remembers(b, "/old.txt"),        Is.False);
            Assert.That(await Read(a, "/team/old.txt"),  Is.Null);

        }

        #endregion


        #region (private static) Basic(Node, Login, Password)

        private static HttpClient Basic(Node Node, String Login, String Password)
        {
            var client = new HttpClient { BaseAddress = Node.Base, Timeout = TimeSpan.FromSeconds(30) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Login}:{Password}")));
            return client;
        }

        #endregion

    }

}
