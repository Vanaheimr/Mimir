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

using System.Text;
using System.Security.Cryptography;

using org.GraphDefined.Vanaheimr.Mimir.SyncClient;

using Node = org.GraphDefined.Vanaheimr.Mimir.Tests.ReplicationTests.Node;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir.Tests
{

    /// <summary>
    /// The sync client against two real servers that keep alike: a folder
    /// kept alike with alice's private directory, and what happens when the
    /// server it talks to goes down.
    /// </summary>
    [TestFixture]
    public class SyncClientTests
    {

        #region Set-up

        private const String Secret    = "a-secret-the-two-servers-share-0123456789";
        private const String Password  = "alices-password";

        private String       root      = null!;
        private Node         a         = null!;
        private Node         b         = null!;
        private Boolean      aStopped;
        private readonly List<IAsyncDisposable> clients = [];
        private readonly List<IDisposable>      pools   = [];

        [SetUp]
        public async Task Start()
        {

            root      = Path.Combine(Path.GetTempPath(), "mimir-sync-client-tests", Guid.NewGuid().ToString("N"));
            aStopped  = false;

            a = await Node.Start("a", root, Seed: accounts => accounts.Add("alice", Password, [ "family" ]));
            b = await Node.Start("b", root);

            a.Peers.Add(b.Name, b.Base, Secret, null);
            b.Peers.Add(a.Name, a.Base, Secret, null);

            await a.Replicator.ScanAsync();
            await b.Replicator.ScanAsync();
            await SyncAll();

        }

        [TearDown]
        public async Task Stop()
        {

            foreach (var client in clients)
                await client.DisposeAsync();

            foreach (var pool in pools)
                pool.Dispose();

            clients.Clear();
            pools.Clear();

            if (aStopped)
            {
                await a.Replicator.DisposeAsync();
                a.Log.Dispose();
            }
            else
                await a.DisposeAsync();

            await b.DisposeAsync();

            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);

        }

        private async Task SyncAll()
        {
            await a.Replicator.SettleAsync();
            await b.Replicator.SettleAsync();
            await b.Replicator.SyncAsync();
            if (!aStopped)
                await a.Replicator.SyncAsync();
            await b.Replicator.SyncAsync();
        }

        private async Task StopA()
        {
            await a.Server.DisposeAsync();
            aStopped = true;
        }

        private (SyncFolder Folder, ServerPool Pool, String Directory) Client(String               Name,
                                                                              IEnumerable<Node>     Servers,
                                                                              String                Remote      = "/home",
                                                                              Int64?                PiecesFrom  = null)
        {

            var directory  = Path.Combine(root, "clients", Name);
            Directory.CreateDirectory(directory);

            var pool       = new ServerPool(Servers.Select(node => new SyncServer(node.Base, Name: node.Name)), "alice", Password) {
                                 RetryMin = TimeSpan.FromMinutes(1)
                             };

            var api        = new MimirApi(pool) {
                                 PiecesFrom  = PiecesFrom ?? 32 * 1024 * 1024,
                                 PieceSize   = 1000
                             };

            var folder     = new SyncFolder(api, directory, Remote);

            pools.Add(pool);
            clients.Add(folder);

            return (folder, pool, directory);

        }

        private static VirtualPath P(String Path)
            => VirtualPath.Parse(Path);

        private static async Task Write(Node Node, String Path, String Text, DateTimeOffset? Time = null)
        {
            var view = Node.View("alice");
            for (var parent = P(Path).Parent; parent.Depth > 1 && await Stat(Node, parent.ToString()) is null; parent = parent.Parent)
                await view.CreateDirectoryAsync(parent);
            await view.WriteAsync(P(Path), new MemoryStream(Encoding.UTF8.GetBytes(Text)), Overwrite: true);
            if (Time is DateTimeOffset time)
                await view.SetLastModifiedAsync(P(Path), time);
            await Node.Replicator.SettleAsync();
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

        private static async Task<FileEntry?> Stat(Node Node, String Path)
        {
            try
            {
                return await Node.View("alice").StatAsync(P(Path));
            }
            catch (VirtualFileSystemException e) when (e.Error == VirtualFileSystemError.NotFound)
            {
                return null;
            }
        }

        private static void WriteLocal(String Directory, String Rel, String Text, DateTime? Time = null)
        {
            var path = Path.Combine(Directory, Rel.Replace('/', Path.DirectorySeparatorChar));
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, Text);
            File.SetLastWriteTimeUtc(path, Time ?? DateTime.UtcNow.AddSeconds(-5));
        }

        private static String? ReadLocal(String Directory, String Rel)
        {
            var path = Path.Combine(Directory, Rel.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }

        private static String Sha256(String Text)
            => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Text)));

        private static readonly DateTimeOffset Then = new DateTimeOffset(2026, 12, 1, 8, 30, 15, TimeSpan.Zero).AddTicks(1234567);

        #endregion


        #region The feed

        [Test]
        public async Task Feed_GivesStatesWithVersions_AndACursorOfAnotherServerBeginsAnew()
        {

            await Write(a, "/home/feed.txt", "fed", Then);

            using var poolA  = new ServerPool([ new SyncServer(a.Base) ], "alice", Password);
            using var poolB  = new ServerPool([ new SyncServer(b.Base) ], "alice", Password);
            var apiA         = new MimirApi(poolA);
            var apiB         = new MimirApi(poolB);

            var first        = await apiA.GetFeedAsync(_ => null, "/home");
            var state        = first.States.Single(state => state.Path == "/home/feed.txt");

            Assert.That(first.Reset,         Is.True);
            Assert.That(first.Node,          Is.EqualTo(a.Log.NodeId));
            Assert.That(first.Places.Select(place => (place.Path, place.CanWrite)), Is.EquivalentTo(new[] { ("/home", true), ("/team", true) }));
            Assert.That(first.States.All(state => state.Path.StartsWith("/home/")), Is.True);
            Assert.That(state.Sha256,        Is.EqualTo(Sha256("fed")));
            Assert.That(state.Size,          Is.EqualTo(3));
            Assert.That(state.Modified,      Is.EqualTo(Then));
            Assert.That(state.ETag,          Is.EqualTo((await Stat(a, "/home/feed.txt"))!.ETag));
            Assert.That(state.Version.Counters.Keys, Is.EquivalentTo(new[] { a.Log.NodeId }));

            var next         = await apiA.GetFeedAsync(_ => first.Cursor, "/home");

            Assert.That(next.Reset,          Is.False);
            Assert.That(next.States,         Is.Empty);

            await Write(a, "/home/feed.txt", "fed again");

            var changed      = await apiA.GetFeedAsync(_ => first.Cursor, "/home", Wait: TimeSpan.FromSeconds(5));

            Assert.That(changed.States.Single().Sha256,                              Is.EqualTo(Sha256("fed again")));
            Assert.That(changed.States.Single().Version.Compare(state.Version),       Is.EqualTo(SyncOrder.After));

            // Server b knows the cursor of a as none of its own: everything, anew.
            await SyncAll();

            var other        = await apiB.GetFeedAsync(_ => changed.Cursor, "/home");

            Assert.That(other.Reset,         Is.True);
            Assert.That(other.Node,          Is.EqualTo(b.Log.NodeId));
            Assert.That(other.States.Single(state => state.Path == "/home/feed.txt").Version, Is.EqualTo(changed.States.Single().Version));

            // The state of one file, right away.
            var (_, one)     = await apiB.GetStateAsync("/home/feed.txt");
            var (_, none)    = await apiB.GetStateAsync("/home/never.txt");

            Assert.That(one!.Sha256,         Is.EqualTo(Sha256("fed again")));
            Assert.That(none,                Is.Null);

            // The other servers, for the clients.
            var servers      = await apiA.GetServersAsync();

            Assert.That(servers.Single().Url,   Is.EqualTo(b.Base));
            Assert.That(servers.Single().Name,  Is.EqualTo("b"));

        }

        [Test]
        public async Task Feed_BeginsAnew_WhenTheLoginSeesOtherMounts()
        {

            using var pool  = new ServerPool([ new SyncServer(a.Base) ], "alice", Password);
            var api         = new MimirApi(pool);

            var first       = await api.GetFeedAsync(_ => null);

            a.Mounts.Remove(P("/team"));

            var after       = await api.GetFeedAsync(_ => first.Cursor);

            Assert.That(after.Reset,   Is.True);
            Assert.That(after.Places.Select(place => place.Path), Is.EqualTo(new[] { "/home" }));

        }

        [Test]
        public async Task Upload_KeepsTheTimeOfChange_AlsoInPieces()
        {

            var file  = Path.Combine(root, "upload.bin");
            var bytes = RandomNumberGenerator.GetBytes(5000);
            File.WriteAllBytes(file, bytes);
            var sha   = Convert.ToHexStringLower(SHA256.HashData(bytes));

            using var pool = new ServerPool([ new SyncServer(a.Base) ], "alice", Password);

            var (_, whole)  = await new MimirApi(pool).UploadAsync("/home/whole.bin", file, bytes.Length, sha, Then, null, OnlyIfNew: true);
            var (_, pieces) = await new MimirApi(pool) { PiecesFrom = 1000, PieceSize = 1500 }.UploadAsync("/home/pieces.bin", file, bytes.Length, sha, Then, null, OnlyIfNew: true);

            Assert.That(whole.Modified,                              Is.EqualTo(Then));
            Assert.That(pieces.Modified,                             Is.EqualTo(Then));
            Assert.That((await Stat(a, "/home/whole.bin"))!.LastModified,   Is.EqualTo(Then));
            Assert.That((await Stat(a, "/home/pieces.bin"))!.LastModified,  Is.EqualTo(Then));
            Assert.That(pieces.Sha256,                               Is.EqualTo(sha));

            // With the version the replication gave it - the one the feed shows.
            var api = new MimirApi(pool);

            Assert.That(whole.Version,   Is.Not.Null);
            Assert.That(pieces.Version,  Is.Not.Null);
            Assert.That(whole.Version,   Is.EqualTo((await api.GetStateAsync("/home/whole.bin")).State!.Version));
            Assert.That(pieces.Version,  Is.EqualTo((await api.GetStateAsync("/home/pieces.bin")).State!.Version));

            // And a move, at its new path.
            var moved = await api.MoveAsync("/home/whole.bin", "/home/moved.bin", whole.ETag);

            Assert.That(moved.Version,   Is.Not.Null);
            Assert.That(moved.Version,   Is.EqualTo((await api.GetStateAsync("/home/moved.bin")).State!.Version));

            // Only over the version it knows.
            Assert.That(async () => await new MimirApi(pool).UploadAsync("/home/whole.bin", file, bytes.Length, sha, Then, "\"1-1\"", OnlyIfNew: false),
                        Throws.InstanceOf<MimirApiException>().With.Property(nameof(MimirApiException.Status)).EqualTo(System.Net.HttpStatusCode.PreconditionFailed));

        }

        #endregion

        #region Both ways

        [Test]
        public async Task Sync_SaysHowTheLastPassWent()
        {

            var (folder, _, local) = Client("laptop", [ a ]);
            var passed             = 0;

            folder.Passed += _ => passed++;

            Assert.That(folder.LastPass, Is.Null);

            WriteLocal(local, "here.txt", "from here");

            await folder.SyncAsync();

            Assert.That(folder.LastPass,                Is.Not.Null);
            Assert.That(folder.LastReport!.Uploaded,    Is.EqualTo(1));
            Assert.That(folder.LastError,               Is.Null);
            Assert.That(passed,                         Is.EqualTo(1));

            // A folder that went away: the pass says why it did not reach its
            // end, and the pass before stays what it was.
            var before = folder.LastPass;

            Directory.Move(local, local + "-elsewhere");

            await Assert.ThrowsAsync<DirectoryNotFoundException>(() => folder.SyncAsync());

            Assert.That(folder.LastError,               Does.Contain("is not there"));
            Assert.That(folder.LastPass,                Is.EqualTo(before));
            Assert.That(passed,                         Is.EqualTo(2));

            Directory.Move(local + "-elsewhere", local);

            await folder.SyncAsync();

            Assert.That(folder.LastError,               Is.Null);
            Assert.That(passed,                         Is.EqualTo(3));

        }

        [Test]
        public async Task Sync_BringsFilesBothWays_WithTheirTimes()
        {

            await Write(a, "/home/docs/there.txt", "from there", Then);

            var (folder, _, local) = Client("laptop", [ a ]);

            WriteLocal(local, "notes/here.txt", "from here", Then.UtcDateTime.AddHours(-1));

            var report = await folder.SyncAsync();

            Assert.That(report.Downloaded, Is.EqualTo(1));
            Assert.That(report.Uploaded,   Is.EqualTo(1));

            Assert.That(ReadLocal(local, "docs/there.txt"),                                          Is.EqualTo("from there"));
            Assert.That(File.GetLastWriteTimeUtc(Path.Combine(local, "docs", "there.txt")),           Is.EqualTo(Then.UtcDateTime));
            Assert.That(await Read(a, "/home/notes/here.txt"),                                       Is.EqualTo("from here"));
            Assert.That((await Stat(a, "/home/notes/here.txt"))!.LastModified,                        Is.EqualTo(Then.AddHours(-1)));

            // Once more: nothing to do, also after the echo of its own changes.
            await a.Replicator.SettleAsync();
            Assert.That((await folder.SyncAsync()).Changed, Is.False);
            Assert.That((await folder.SyncAsync()).Changed, Is.False);

            // Removed here: removed there.
            File.Delete(Path.Combine(local, "notes", "here.txt"));
            Directory.Delete(Path.Combine(local, "notes"));

            report = await folder.SyncAsync();

            Assert.That(report.RemovedThere,                  Is.EqualTo(2));
            Assert.That(await Stat(a, "/home/notes"),         Is.Null);

            // Removed there: removed here.
            await a.View("alice").DeleteAsync(P("/home/docs"), Recursive: true);
            await a.Replicator.SettleAsync();

            report = await folder.SyncAsync();

            Assert.That(report.RemovedHere,                   Is.EqualTo(2));
            Assert.That(Directory.Exists(Path.Combine(local, "docs")), Is.False);

            await a.Replicator.SettleAsync();
            Assert.That((await folder.SyncAsync()).Changed, Is.False);

        }

        /// <summary>
        /// "copy%20of.txt", as a browser saves it, is a name like any other - in
        /// every request of a pass, and in the pieces of a larger file.
        /// </summary>
        [Test]
        public async Task Sync_ANameWithAPercentTriplet_IsANameLikeAnyOther()
        {

            await Write(a, "/home/50%AB/there%20.txt", "from there", Then);

            var large              = new String('x', 2500);
            var (folder, _, local) = Client("laptop", [ a ], PiecesFrom: 2000);

            WriteLocal(local, "100%25 sure/copy%20of.txt", "from here");
            WriteLocal(local, "large%2Ffile.txt",          large);

            var report = await folder.SyncAsync();

            Assert.That(report.Downloaded,                                      Is.EqualTo(1));
            Assert.That(report.Uploaded,                                        Is.EqualTo(2));
            Assert.That(ReadLocal(local, "50%AB/there%20.txt"),                 Is.EqualTo("from there"));
            Assert.That(await Read(a, "/home/100%25 sure/copy%20of.txt"),       Is.EqualTo("from here"));
            Assert.That(await Read(a, "/home/large%2Ffile.txt"),                Is.EqualTo(large));

            // The other server has it as well.
            await SyncAll();
            Assert.That(await Read(b, "/home/100%25 sure/copy%20of.txt"),       Is.EqualTo("from here"));

            File.Delete(Path.Combine(local, "100%25 sure", "copy%20of.txt"));

            Assert.That((await folder.SyncAsync()).RemovedThere,                Is.EqualTo(1));
            Assert.That(await Stat(a, "/home/100%25 sure/copy%20of.txt"),       Is.Null);

            await a.Replicator.SettleAsync();
            Assert.That((await folder.SyncAsync()).Changed,                     Is.False);

        }

        [Test]
        public async Task Sync_ChangedThere_ChangedHere()
        {

            var (folder, _, local) = Client("laptop", [ a ]);

            WriteLocal(local, "a.txt", "one");
            await folder.SyncAsync();
            await a.Replicator.SettleAsync();
            await folder.SyncAsync();

            // There.
            await Write(a, "/home/a.txt", "two");
            Assert.That((await folder.SyncAsync()).Downloaded,  Is.EqualTo(1));
            Assert.That(ReadLocal(local, "a.txt"),               Is.EqualTo("two"));

            // Here.
            WriteLocal(local, "a.txt", "three", DateTime.UtcNow.AddSeconds(-2));
            Assert.That((await folder.SyncAsync()).Uploaded,    Is.EqualTo(1));
            Assert.That(await Read(a, "/home/a.txt"),            Is.EqualTo("three"));

        }

        [Test]
        public async Task Sync_AFolderRemovedThere_FileFirst_IsRemovedHere()
        {

            var (first, pool, local) = Client("laptop", [ a ]);

            // One pass, as one 'sync' at the prompt does - and then the program ends.
            WriteLocal(local, Path.Combine("d2", "f.txt"), "x");
            Assert.That((await first.SyncAsync()).Uploaded, Is.EqualTo(1));
            await first.DisposeAsync();
            await a.Replicator.SettleAsync();

            Assert.That(await Read(a, "/home/d2/f.txt"), Is.EqualTo("x"));

            var folder = new SyncFolder(new MimirApi(pool), local, "/home");
            clients.Add(folder);

            // There, as an SFTP client does it: the file, then its folder.
            var view = a.View("alice");
            await view.DeleteAsync(P("/home/d2/f.txt"), Recursive: false);
            await view.DeleteAsync(P("/home/d2"), Recursive: false);
            await a.Replicator.SettleAsync();

            var report = await folder.SyncAsync();

            Assert.That(report.Problems,                                  Is.Zero);
            Assert.That(File.Exists(Path.Combine(local, "d2", "f.txt")),  Is.False, "the file is removed here");
            Assert.That(Directory.Exists(Path.Combine(local, "d2")),      Is.False, "and its folder");
            Assert.That(await Stat(a, "/home/d2"),                        Is.Null,  "nothing came back there");

        }

        [Test]
        public async Task Sync_AnUploadChangedThere_BeforeItWasShownBack_ComesDown_WithoutAConflict()
        {

            var (first, pool, local) = Client("laptop", [ a ]);

            // One pass, as one 'sync' at the prompt does - and then the program ends.
            WriteLocal(local, "a.txt", "mine");
            Assert.That((await first.SyncAsync()).Uploaded, Is.EqualTo(1));
            await first.DisposeAsync();

            // There, before any feed showed the upload back.
            await Write(a, "/home/a.txt", "changed there");

            var folder = new SyncFolder(new MimirApi(pool), local, "/home");
            clients.Add(folder);

            var report = await folder.SyncAsync();

            Assert.That(report.Downloaded,            Is.EqualTo(1));
            Assert.That(report.Conflicts,             Is.Zero);
            Assert.That(report.Uploaded,              Is.Zero);
            Assert.That(ReadLocal(local, "a.txt"),    Is.EqualTo("changed there"));
            Assert.That(await Read(a, "/home/a.txt"), Is.EqualTo("changed there"));
            Assert.That(Directory.GetFiles(local).Select(Path.GetFileName), Is.EquivalentTo(new[] { "a.txt" }));

        }

        [Test]
        public async Task Sync_APathThatIsNotThere_IsMadeThere_AndWhatIsHereGoesInto()
        {

            var (folder, _, local) = Client("laptop", [ a ], Remote: "/home/new/deeper");

            WriteLocal(local, "a.txt", "mine");

            var report = await folder.SyncAsync();

            Assert.That(report.Problems,                          Is.Zero);
            Assert.That(report.Uploaded,                          Is.EqualTo(1));
            Assert.That(await Read(a, "/home/new/deeper/a.txt"),  Is.EqualTo("mine"));

        }

        [Test]
        public async Task Sync_APathThatCannotBeMadeThere_SaysSo_AndTriesNothingElse()
        {

            var (folder, _, local) = Client("laptop", [ a ], Remote: "/nowhere/photos");

            WriteLocal(local, "a.txt", "mine");

            Assert.That(async () => await folder.SyncAsync(),
                        Throws.InstanceOf<MimirApiException>().With.Message.Contains("/nowhere/photos is not there on"));

            // A file at the path: no directory to go into either.
            await Write(a, "/home/file", "a file");

            var (onAFile, _, _) = Client("desk", [ a ], Remote: "/home/file");

            Assert.That(async () => await onAFile.SyncAsync(),
                        Throws.InstanceOf<MimirApiException>().With.Message.Contains("There is a file at '/home/file'"));

            Assert.That(await Read(a, "/home/file"), Is.EqualTo("a file"));

        }

        [Test]
        public async Task Sync_AMoveHere_IsAMoveThere()
        {

            var (folder, _, local) = Client("laptop", [ a ]);

            WriteLocal(local, "old/film.mkv", "a film, big");
            await folder.SyncAsync();
            await a.Replicator.SettleAsync();
            await folder.SyncAsync();

            Directory.Move(Path.Combine(local, "old"), Path.Combine(local, "new"));

            var report = await folder.SyncAsync();

            Assert.That(report.Moved,                          Is.EqualTo(1));
            Assert.That(report.Uploaded,                       Is.EqualTo(0));
            Assert.That(await Read(a, "/home/new/film.mkv"),   Is.EqualTo("a film, big"));
            Assert.That(await Stat(a, "/home/old"),            Is.Null);

            await a.Replicator.SettleAsync();
            Assert.That((await folder.SyncAsync()).Changed, Is.False);

        }

        /// <summary>
        /// One pass of a client that knows a.txt, after a.txt was moved to
        /// b.txt here - as one 'sync' at the prompt does, and then the program
        /// ends: a new client goes on from what that one kept.
        /// </summary>
        private async Task<(SyncFolder Folder, String Directory)> MovedInOnePass()
        {

            var (first, pool, local) = Client("laptop", [ a ]);

            WriteLocal(local, "a.txt", "mine");
            await first.SyncAsync();
            await a.Replicator.SettleAsync();
            await first.SyncAsync();

            File.Move(Path.Combine(local, "a.txt"), Path.Combine(local, "b.txt"));

            Assert.That((await first.SyncAsync()).Moved, Is.EqualTo(1));
            await first.DisposeAsync();

            Assert.That(await Read(a, "/home/b.txt"), Is.EqualTo("mine"));

            var folder = new SyncFolder(new MimirApi(pool), local, "/home");
            clients.Add(folder);

            return (folder, local);

        }

        [Test]
        public async Task Sync_AMoveHere_RemovedThere_BeforeItWasShownBack_IsRemovedHere()
        {

            var (folder, local) = await MovedInOnePass();

            await a.View("alice").DeleteAsync(P("/home/b.txt"), Recursive: false);
            await a.Replicator.SettleAsync();

            var report = await folder.SyncAsync();

            Assert.That(report.Problems,                                Is.Zero);
            Assert.That(File.Exists(Path.Combine(local, "b.txt")),      Is.False, "removed here");
            Assert.That(File.Exists(Path.Combine(local, "a.txt")),      Is.False);
            Assert.That(await Stat(a, "/home/b.txt"),                   Is.Null,  "nothing came back there");
            Assert.That(await Stat(a, "/home/a.txt"),                   Is.Null);

        }

        [Test]
        public async Task Sync_AMoveHere_ChangedThere_BeforeItWasShownBack_ComesDown_WithoutAConflict()
        {

            var (folder, local) = await MovedInOnePass();

            await Write(a, "/home/b.txt", "changed there");

            var report = await folder.SyncAsync();

            Assert.That(report.Problems,                                     Is.Zero);
            Assert.That(report.Conflicts,                                    Is.Zero);
            Assert.That(ReadLocal(local, "b.txt"),                           Is.EqualTo("changed there"));
            Assert.That(await Read(a, "/home/b.txt"),                        Is.EqualTo("changed there"));
            Assert.That(Directory.GetFiles(local).Select(Path.GetFileName),  Is.EquivalentTo(new[] { "b.txt" }));

        }

        [Test]
        public async Task Sync_AFolderMadeHere_RemovedThere_BeforeItWasShownBack_IsRemovedHere()
        {

            var (first, pool, local) = Client("laptop", [ a ]);

            Directory.CreateDirectory(Path.Combine(local, "empty"));
            await first.SyncAsync();
            await first.DisposeAsync();

            Assert.That(await Stat(a, "/home/empty"), Is.Not.Null);

            await a.View("alice").DeleteAsync(P("/home/empty"), Recursive: false);
            await a.Replicator.SettleAsync();

            var folder = new SyncFolder(new MimirApi(pool), local, "/home");
            clients.Add(folder);

            var report = await folder.SyncAsync();

            Assert.That(report.Problems,                                  Is.Zero);
            Assert.That(Directory.Exists(Path.Combine(local, "empty")),   Is.False, "removed here");
            Assert.That(await Stat(a, "/home/empty"),                     Is.Null,  "nothing came back there");

        }

        [Test]
        public async Task Sync_ChangedOnBothSides_KeepsAConflictCopy()
        {

            var (folder, _, local) = Client("laptop", [ a ]);

            WriteLocal(local, "report.txt", "first");
            await folder.SyncAsync();
            await a.Replicator.SettleAsync();
            await folder.SyncAsync();

            await Write(a, "/home/report.txt", "theirs");
            WriteLocal(local, "report.txt", "mine", DateTime.UtcNow.AddSeconds(-2));

            var report = await folder.SyncAsync();

            Assert.That(report.Conflicts,                     Is.EqualTo(1));
            Assert.That(ReadLocal(local, "report.txt"),       Is.EqualTo("theirs"));

            var copy = Directory.GetFiles(local, "report.sync-conflict-*.txt").Single();

            Assert.That(File.ReadAllText(copy),               Is.EqualTo("mine"));
            Assert.That(await Read(a, "/home/" + Path.GetFileName(copy)), Is.EqualTo("mine"));
            Assert.That(await Read(a, "/home/report.txt"),    Is.EqualTo("theirs"));

        }

        [Test]
        public async Task Sync_AChangeWinsOverARemoval()
        {

            var (folder, _, local) = Client("laptop", [ a ]);

            WriteLocal(local, "kept.txt", "first");
            await folder.SyncAsync();
            await a.Replicator.SettleAsync();
            await folder.SyncAsync();

            await a.View("alice").DeleteAsync(P("/home/kept.txt"), Recursive: false);
            await a.Replicator.SettleAsync();
            WriteLocal(local, "kept.txt", "changed here", DateTime.UtcNow.AddSeconds(-2));

            await folder.SyncAsync();

            Assert.That(ReadLocal(local, "kept.txt"),          Is.EqualTo("changed here"));
            Assert.That(await Read(a, "/home/kept.txt"),       Is.EqualTo("changed here"));

        }

        [Test]
        public async Task Sync_LikeContent_IsNotLoadedAgain_AndOtherContentIsKeptBeside()
        {

            await Write(a, "/home/same.txt",  "alike");
            await Write(a, "/home/other.txt", "theirs");

            var (folder, _, local) = Client("laptop", [ a ]);

            WriteLocal(local, "same.txt",  "alike");
            WriteLocal(local, "other.txt", "mine");

            var report = await folder.SyncAsync();

            Assert.That(report.Downloaded,   Is.EqualTo(1));
            Assert.That(report.Conflicts,    Is.EqualTo(1));
            Assert.That(ReadLocal(local, "same.txt"),   Is.EqualTo("alike"));
            Assert.That(ReadLocal(local, "other.txt"),  Is.EqualTo("theirs"));
            Assert.That(Directory.GetFiles(local, "other.sync-conflict-*.txt"), Has.Length.EqualTo(1));

        }

        [Test]
        public async Task Sync_RemembersWhereItWas_AfterARestart_AndSendsBigFilesInPieces()
        {

            var (folder, _, local) = Client("laptop", [ a ], PiecesFrom: 2000);

            File.WriteAllBytes(Path.Combine(local, "big.bin"), RandomNumberGenerator.GetBytes(10_000));
            WriteLocal(local, "small.txt", "small");

            Assert.That((await folder.SyncAsync()).Uploaded, Is.EqualTo(2));
            Assert.That((await Stat(a, "/home/big.bin"))!.Length, Is.EqualTo(10_000));

            await a.Replicator.SettleAsync();
            await folder.SyncAsync();
            await folder.DisposeAsync();

            // A new client on the same folder: it knows what it knew.
            var (again, _, _) = Client("laptop", [ a ]);

            Assert.That((await again.SyncAsync()).Changed, Is.False);

            await Write(a, "/home/small.txt", "changed there");

            var report = await again.SyncAsync();

            Assert.That(report.Downloaded,              Is.EqualTo(1));
            Assert.That(report.Uploaded,                Is.EqualTo(0));
            Assert.That(ReadLocal(local, "small.txt"),  Is.EqualTo("changed there"));

        }

        #endregion

        #region When a server goes down

        [Test]
        public async Task ServerPool_PassesOverAServerThatIsDown()
        {

            using var pool = new ServerPool([ new SyncServer(new Uri("http://127.0.0.1:1/"), Name: "gone"), new SyncServer(a.Base, Name: "a") ], "alice", Password);
            var api        = new MimirApi(pool);

            var page       = await api.GetFeedAsync(_ => null, "/home");

            Assert.That(page.Server.Name,         Is.EqualTo("a"));
            Assert.That(pool.Current!.Name,       Is.EqualTo("a"));

            var status     = pool.Status();

            Assert.That(status[0].DownUntil,      Is.Not.Null);
            Assert.That(status[0].Failures,       Is.EqualTo(1));
            Assert.That(status[1].IsCurrent,      Is.True);

        }

        [Test]
        public async Task Failover_GoesOnWithTheOtherServer_WithoutLoadingEverythingAgain()
        {

            await Write(a, "/home/one.txt", "one");
            await Write(a, "/home/two.txt", "two");

            // The client knows a only, and learns b from it.
            var (folder, pool, local) = Client("laptop", [ a ]);

            Assert.That((await folder.SyncAsync()).Downloaded, Is.EqualTo(2));
            Assert.That(pool.Servers.Select(server => server.Url), Is.EqualTo(new[] { a.Base, b.Base }));

            await SyncAll();
            await StopA();

            await Write(b, "/home/three.txt", "three");

            var report = await folder.SyncAsync();

            Assert.That(report.Server!.Url,                    Is.EqualTo(b.Base));
            Assert.That(report.Downloaded,                     Is.EqualTo(1));
            Assert.That(ReadLocal(local, "three.txt"),         Is.EqualTo("three"));

            // And what changes here goes to b.
            WriteLocal(local, "four.txt", "four");

            report = await folder.SyncAsync();

            Assert.That(report.Uploaded,                       Is.EqualTo(1));
            Assert.That(await Read(b, "/home/four.txt"),       Is.EqualTo("four"));

            await b.Replicator.SettleAsync();
            Assert.That((await folder.SyncAsync()).Changed,    Is.False);

        }

        [Test]
        public async Task Failover_SendsAgainWhatTheServerThatWentDownTookWithIt()
        {

            var (folder, _, local) = Client("laptop", [ a, b ]);

            WriteLocal(local, "kept.txt", "kept");
            await folder.SyncAsync();
            await SyncAll();
            await folder.SyncAsync();

            // Taken by a, which goes down before it hands them on to b.
            WriteLocal(local, "new.txt",  "new");
            WriteLocal(local, "kept.txt", "kept, changed", DateTime.UtcNow.AddSeconds(-2));
            File.Delete(Path.Combine(local, "kept.txt"));
            WriteLocal(local, "gone.txt", "gone");

            await folder.SyncAsync();
            await a.Replicator.SettleAsync();

            Assert.That(await Read(a, "/home/new.txt"),   Is.EqualTo("new"));
            Assert.That(await Read(b, "/home/new.txt"),   Is.Null);
            Assert.That(await Read(b, "/home/kept.txt"),  Is.EqualTo("kept"));

            await StopA();

            var report = await folder.SyncAsync();

            Assert.That(report.Server!.Url,                Is.EqualTo(b.Base));
            Assert.That(await Read(b, "/home/new.txt"),    Is.EqualTo("new"));
            Assert.That(await Read(b, "/home/gone.txt"),   Is.EqualTo("gone"));
            Assert.That(await Read(b, "/home/kept.txt"),   Is.Null);
            Assert.That(ReadLocal(local, "kept.txt"),      Is.Null);

            await b.Replicator.SettleAsync();
            await folder.SyncAsync();
            Assert.That((await folder.SyncAsync()).Changed, Is.False);

        }

        #endregion

        #region In the background

        [Test]
        public async Task RunAsync_SyncsWhatChangesOnEitherSide()
        {

            var (folder, _, local) = Client("laptop", [ a ]);

            using var stop  = new CancellationTokenSource();
            var running     = folder.RunAsync(stop.Token);

            try
            {

                await Write(a, "/home/live.txt", "came by itself");

                await Until(() => ReadLocal(local, "live.txt") == "came by itself");

                WriteLocal(local, "back.txt", "went by itself");

                await Until(async () => await Read(a, "/home/back.txt") == "went by itself");

            }
            finally
            {
                stop.Cancel();
                try { await running; } catch (OperationCanceledException) { }
            }

        }

        private static Task Until(Func<Boolean> Condition)
            => Until(() => Task.FromResult(Condition()));

        private static async Task Until(Func<Task<Boolean>> Condition)
        {
            var until = DateTime.UtcNow.AddSeconds(20);
            while (!await Condition())
            {
                if (DateTime.UtcNow > until)
                    Assert.Fail("It did not happen in time.");
                await Task.Delay(100);
            }
        }

        #endregion

    }

}
