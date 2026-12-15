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
using System.Text;
using System.Security.Cryptography;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.SSH;
using org.GraphDefined.Vanaheimr.Hermod.SSH.Client;
using org.GraphDefined.Vanaheimr.Hermod.WebSocket;
using org.GraphDefined.Vanaheimr.Hermod.Messaging;
using org.GraphDefined.Vanaheimr.Mimir.SyncClient;

using Node = org.GraphDefined.Vanaheimr.Mimir.Tests.ReplicationTests.Node;
using MimirApiException = org.GraphDefined.Vanaheimr.Mimir.SyncClient.MimirApiException;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir.Tests
{

    /// <summary>
    /// The sync subsystem of SSH: the sync client over a real SSH server, with
    /// Hermod's client below - as the sync client program has it.
    /// </summary>
    [TestFixture]
    public class SyncOverSshTests
    {

        #region (class) TestKey / HermodChannel

        private sealed class TestKey(ISshHostKey Key) : SyncKey
        {

            public ISshHostKey Inner { get; } = Key;

            public override Byte[] PublicKeyBlob
                => Inner.PublicKeyBlob;

            public String Line
                => $"{PublicKey} test@mimir";

            public override Task<Byte[]> SignAsync(Byte[] Data, CancellationToken CancellationToken)
                => Task.FromResult(Inner.Sign(Inner.AlgorithmNames[0], Data));

        }

        /// <summary>
        /// The channel of the sync subsystem, over Hermod's message client.
        /// </summary>
        private sealed class HermodChannel(SshMessageClient      Client,
                                           SshMessageConnection  Connection) : ISyncChannel
        {

            public static SyncChannelOpener Opener(ISshHostKey? Key, TOTPConfig? Totp = null)

                => async (server, login, received, closed, cancellationToken) => {

                       var client = new SshMessageClient(new SshMessageClientOptions {
                                                             Host          = server.Host,
                                                             Port          = IPPort.Parse((UInt16) server.Port),
                                                             Ssh           = new SSHClientOptions {
                                                                                 Username             = User_Id.Parse(login),
                                                                                 Credentials          = Key is null ? [] : [ Key ],
                                                                                 KeyboardInteractive  = Totp is null ? null : HermodTotpKeyboardInteractive.Answer(Totp),
                                                                                 VerifyHostKey        = blob => server.HostKey is null || SshFingerprint.Sha256(blob) == server.HostKey
                                                                             },
                                                             Subsystem     = ISyncChannel.Subsystem,
                                                             Subprotocols  = [ ISyncChannel.Subprotocol ]
                                                         });

                       client.OnBinaryMessageReceived += (_, _, _, bytes, _)  => received(bytes);
                       client.OnConnectionClosed      += (_, _, _, close, _)  => {
                                                             closed(close.Reason is { Length: > 0 } reason ? reason : "The SSH channel closed.");
                                                             return Task.CompletedTask;
                                                         };

                       try
                       {
                           return new HermodChannel(client, await client.ConnectAsync(cancellationToken));
                       }
                       catch (SshAuthenticationException e)
                       {
                           await client.DisposeAsync();
                           throw new MimirApiException(HttpStatusCode.Unauthorized, "Unauthorized", e.Message);
                       }
                       catch
                       {
                           await client.DisposeAsync();
                           throw;
                       }

                   };

            public async Task SendAsync(Byte[] Message, CancellationToken CancellationToken)
            {
                var status = await Connection.SendBinaryMessage(Message, CancellationToken);
                if (status != SentStatus.Success)
                    throw new IOException($"The message was not sent: {status}.");
            }

            public ValueTask DisposeAsync()
                => Client.DisposeAsync();

        }

        #endregion

        #region Set-up

        private const String Secret = "a-secret-the-two-servers-share-0123456789";

        private String          root  = null!;
        private Node            a     = null!;
        private Node            b     = null!;
        private MimirSshServer  ssh   = null!;
        private TestKey         key   = null!;

        [SetUp]
        public async Task Start()
        {

            root = Path.Combine(Path.GetTempPath(), "mimir-sync-ssh-tests", Guid.NewGuid().ToString("N"));

            a = await Node.Start("a", root, Seed: accounts => accounts.Add("alice", "alices-password", [ "family" ]));
            b = await Node.Start("b", root);

            a.Peers.Add(b.Name, b.Base, Secret, null);
            b.Peers.Add(a.Name, a.Base, Secret, null);

            key = new TestKey(SshHostKey.GenerateEd25519());

            Assert.That(a.SshKeys.TryAuthorize("alice", key.Line, out _, out var refused), Is.True, refused);

            ssh = await MimirSshServer.Start(new MimirSshServerOptions {
                                                 FileSystem   = a.FileSystem,
                                                 Keys         = a.SshKeys,
                                                 Totp         = a.Replicator.Totp,
                                                 Replication  = a.Replicator,
                                                 HostKey      = SshHostKey.GenerateEd25519(),
                                                 Port         = 0
                                             });

            await a.Replicator.ScanAsync();
            await b.Replicator.ScanAsync();
            await SyncAll();

        }

        [TearDown]
        public async Task Stop()
        {

            await ssh.DisposeAsync();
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
            await a.Replicator.SyncAsync();
            await b.Replicator.SyncAsync();
        }

        /// <summary>
        /// The SSH server, as a client names it: ssh://127.0.0.1:port, and its host key.
        /// </summary>
        private SyncServer SshServer
            => new (new Uri($"ssh://127.0.0.1:{ssh.Port}"), SshFingerprint.Sha256(ssh.HostPublicKey.Blob), "a over SSH");

        private ServerPool Pool(params SyncServer[] Servers)

            => new (Servers, "alice", key) {
                   OpenChannel  = HermodChannel.Opener(key.Inner),
                   RetryMin     = TimeSpan.FromMinutes(1)
               };

        private static String Sha256Of(String File)
            => Convert.ToHexStringLower(SHA256.HashData(System.IO.File.ReadAllBytes(File)));

        #endregion


        [Test]
        public async Task TheSyncClient_OverSsh_SyncsBothWays()
        {

            var directory = Path.Combine(root, "client");
            Directory.CreateDirectory(directory);

            using var pool = Pool(SshServer);

            await using var folder = new SyncFolder(new MimirApi(pool), directory, "/home");

            // Up: a small file, and one of several pieces.
            File.WriteAllText(Path.Combine(directory, "here.txt"), "over SSH");

            var big = new Byte[1_500_000];
            Random.Shared.NextBytes(big);
            File.WriteAllBytes(Path.Combine(directory, "big.bin"), big);

            var report = await folder.SyncAsync();

            Assert.That(report.Problems,  Is.Zero);
            Assert.That(report.Uploaded,  Is.EqualTo(2));
            Assert.That(pool.Current,     Is.EqualTo(SshServer));

            var view = a.View("alice");

            await using (var stream = await view.OpenReadAsync(VirtualPath.Parse("/home/here.txt")))
                Assert.That(new StreamReader(stream).ReadToEnd(), Is.EqualTo("over SSH"));

            Assert.That((await view.StatAsync(VirtualPath.Parse("/home/big.bin"))).Length, Is.EqualTo(big.Length));
            Assert.That(ssh.Sessions.Select(session => session.Kind), Does.Contain("sync"));

            // Down: what changed on the server.
            await view.WriteAsync(VirtualPath.Parse("/home/there.txt"), new MemoryStream(Encoding.UTF8.GetBytes("from the server")), Overwrite: true);
            await view.WriteAsync(VirtualPath.Parse("/home/big-there.bin"), new MemoryStream(big), Overwrite: true);

            // The feed is the journal, which records a change after it is made.
            await a.Replicator.SettleAsync();

            report = await folder.SyncAsync();

            Assert.That(report.Problems,    Is.Zero);
            Assert.That(report.Downloaded,  Is.EqualTo(2));
            Assert.That(File.ReadAllText(Path.Combine(directory, "there.txt")), Is.EqualTo("from the server"));
            Assert.That(Sha256Of(Path.Combine(directory, "big-there.bin")),      Is.EqualTo(Convert.ToHexStringLower(SHA256.HashData(big))));

            // A move, a removal and a directory here: the same there.
            File.Move(Path.Combine(directory, "here.txt"), Path.Combine(directory, "moved.txt"));
            File.Delete(Path.Combine(directory, "there.txt"));
            Directory.CreateDirectory(Path.Combine(directory, "new folder"));

            report = await folder.SyncAsync();

            Assert.That(report.Problems, Is.Zero);
            Assert.That(async () => await view.StatAsync(VirtualPath.Parse("/home/here.txt")),  Throws.InstanceOf<VirtualFileSystemException>());
            Assert.That(async () => await view.StatAsync(VirtualPath.Parse("/home/there.txt")), Throws.InstanceOf<VirtualFileSystemException>());
            Assert.That((await view.StatAsync(VirtualPath.Parse("/home/moved.txt"))).Length,      Is.EqualTo(8));
            Assert.That((await view.StatAsync(VirtualPath.Parse("/home/new folder"))).IsDirectory, Is.True);

            Assert.That((await folder.SyncAsync()).Problems, Is.Zero);

        }

        [Test]
        public async Task OverSsh_AFolderRemovedThere_FileFirst_IsRemovedHere()
        {

            var directory = Path.Combine(root, "client");
            Directory.CreateDirectory(Path.Combine(directory, "d2"));
            File.WriteAllText(Path.Combine(directory, "d2", "f.txt"), "x");

            using var pool = Pool(SshServer);

            // One pass, as one 'sync' at the prompt does - and then the program ends.
            await using (var first = new SyncFolder(new MimirApi(pool), directory, "/home"))
                Assert.That((await first.SyncAsync()).Uploaded, Is.EqualTo(1));

            await a.Replicator.SettleAsync();

            await using var folder = new SyncFolder(new MimirApi(pool), directory, "/home");

            // There, as an SFTP client does it: the file, then its folder.
            var view = a.View("alice");
            await view.DeleteAsync(VirtualPath.Parse("/home/d2/f.txt"), Recursive: false);
            await view.DeleteAsync(VirtualPath.Parse("/home/d2"),       Recursive: false);
            await a.Replicator.SettleAsync();

            var report = await folder.SyncAsync();

            Assert.That(report.Problems,                                      Is.Zero);
            Assert.That(File.Exists(Path.Combine(directory, "d2", "f.txt")),  Is.False, "the file is removed here");
            Assert.That(Directory.Exists(Path.Combine(directory, "d2")),      Is.False, "and its folder");
            Assert.That(async () => await view.StatAsync(VirtualPath.Parse("/home/d2")), Throws.InstanceOf<VirtualFileSystemException>(), "nothing came back there");

        }

        [Test]
        public async Task OverSsh_ARequest_IsRefused_AsOverHttp()
        {

            using var pool = Pool(SshServer);

            var api    = new MimirApi(pool);
            var view   = a.View("alice");
            var file   = Path.Combine(root, "upload.txt");

            File.WriteAllText(file, "content");

            var sha256 = Sha256Of(file);

            var (_, entry) = await api.UploadAsync("/home/a.txt", file, 7, sha256, DateTimeOffset.UtcNow, null, OnlyIfNew: true);

            Assert.That(entry.Sha256, Is.EqualTo(sha256));
            Assert.That(entry.ETag,   Is.Not.Null);

            // With the version the replication gave it - the one the feed shows - as over HTTP.
            Assert.That(entry.Version, Is.Not.Null);
            Assert.That(entry.Version, Is.EqualTo((await api.GetStateAsync("/home/a.txt")).State!.Version));

            // And a move, at its new path - and back.
            var moved = await api.MoveAsync("/home/a.txt", "/home/b.txt", entry.ETag);

            Assert.That(moved.Version, Is.Not.Null);
            Assert.That(moved.Version, Is.EqualTo((await api.GetStateAsync("/home/b.txt")).State!.Version));

            entry = await api.MoveAsync("/home/b.txt", "/home/a.txt", moved.ETag);

            // Only where nothing is.
            var exists = await Assert.ThrowsAsync<MimirApiException>(() => api.UploadAsync("/home/a.txt", file, 7, sha256, DateTimeOffset.UtcNow, null, OnlyIfNew: true));

            Assert.That(exists!.Status, Is.EqualTo(HttpStatusCode.PreconditionFailed));
            Assert.That(exists.Error,   Is.EqualTo("AlreadyExists"));

            // Only over the version it names.
            var other = await Assert.ThrowsAsync<MimirApiException>(() => api.UploadAsync("/home/a.txt", file, 7, sha256, DateTimeOffset.UtcNow, "\"not-the-version\"", OnlyIfNew: false));

            Assert.That(other!.Status,  Is.EqualTo(HttpStatusCode.PreconditionFailed));

            // Not with another SHA-256: the file stays as it was.
            var wrong = await Assert.ThrowsAsync<MimirApiException>(() => api.UploadAsync("/home/a.txt", file, 7, new String('0', 64), DateTimeOffset.UtcNow, entry.ETag, OnlyIfNew: false));

            Assert.That(wrong!.Status,  Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(wrong.Error,    Is.EqualTo("DigestMismatch"));
            Assert.That((await view.StatAsync(VirtualPath.Parse("/home/a.txt"))).ETag, Is.EqualTo(entry.ETag));

            // What is not there.
            var missing = await Assert.ThrowsAsync<MimirApiException>(() => api.DownloadAsync("/home/nothing.txt", Path.Combine(root, "nothing.txt")));

            Assert.That(missing!.Status,                                       Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(await api.DeleteAsync("/home/nothing.txt", null),      Is.False);
            Assert.That((await api.GetStateAsync("/home/nothing.txt")).State,  Is.Null);

            // A directory there already.
            Assert.That(await api.CreateFolderAsync("/home/docs"), Is.True);
            Assert.That(await api.CreateFolderAsync("/home/docs"), Is.False);

            // Removed only in the version it names.
            Assert.That(async () => await api.DeleteAsync("/home/a.txt", "\"not-the-version\""), Throws.InstanceOf<MimirApiException>().With.Property("Status").EqualTo(HttpStatusCode.PreconditionFailed));
            Assert.That(await api.DeleteAsync("/home/a.txt", entry.ETag), Is.True);

            // A path that is none.
            var invalid = await Assert.ThrowsAsync<MimirApiException>(() => api.CreateFolderAsync("/home/../etc"));

            Assert.That(invalid!.Status, Is.EqualTo(HttpStatusCode.BadRequest));

        }

        [Test]
        public async Task OverSsh_TheFeedWaits_AndTheRestGoesOn()
        {

            using var pool = Pool(SshServer);

            var api    = new MimirApi(pool);
            var first  = await api.GetFeedAsync(_ => null, "/home");

            Assert.That(first.Reset,  Is.True);
            Assert.That(first.Node,   Is.EqualTo(a.Replicator.NodeId));
            Assert.That(first.Places.Select(place => place.Path), Does.Contain("/home"));

            // A feed that waits for a change ...
            var waiting = api.GetFeedAsync(_ => first.Cursor, "/home", TimeSpan.FromSeconds(20));

            // ... holds up nothing else on the channel.
            var servers = await api.GetServersAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.That(servers.Select(server => server.Url), Does.Contain(b.Base));
            Assert.That(waiting.IsCompleted, Is.False);

            await a.View("alice").WriteAsync(VirtualPath.Parse("/home/news.txt"), new MemoryStream(Encoding.UTF8.GetBytes("news")), Overwrite: true);

            var page = await waiting.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.That(page.Reset,                                Is.False);
            Assert.That(page.States.Select(state => state.Path),   Does.Contain("/home/news.txt"));

            var state = page.States.Single(state => state.Path == "/home/news.txt");

            Assert.That(state.Size,     Is.EqualTo(4));
            Assert.That(state.Sha256,   Is.EqualTo(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("news")))));
            Assert.That(state.Version.Counters.Keys, Does.Contain(a.Replicator.NodeId));

            // The same state as over HTTP.
            using var http = new ServerPool([ new SyncServer(a.Base) ], "alice", "alices-password");

            var overHttp = (await new MimirApi(http).GetStateAsync("/home/news.txt")).State!;

            Assert.That(overHttp.ETag,      Is.EqualTo(state.ETag));
            Assert.That(overHttp.Modified,  Is.EqualTo(state.Modified));
            Assert.That(overHttp.Version,   Is.EqualTo(state.Version));

            // A feed that is cancelled is cancelled on the server as well.
            using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300)))
                Assert.That(async () => await api.GetFeedAsync(_ => page.Cursor, "/home", TimeSpan.FromSeconds(30), CancellationToken: cancel.Token),
                            Throws.InstanceOf<OperationCanceledException>());

        }

        [Test]
        public async Task OverSsh_AKeyTakenAway_EndsTheChannel_AndSignsInNoMore()
        {

            using var pool = Pool(SshServer);

            var api = new MimirApi(pool);

            await api.GetServersAsync();

            Assert.That(ssh.Sessions.Count(session => session.Kind == "sync"), Is.EqualTo(1));

            Assert.That(a.SshKeys.Remove("alice", key.Fingerprint), Is.True);

            // The session ends at once, and with it the channel.
            for (var i = 0; i < 50 && ssh.Sessions.Any(session => session.Kind == "sync"); i++)
                await Task.Delay(100);

            Assert.That(ssh.Sessions.Any(session => session.Kind == "sync"), Is.False);

            var refused = await Assert.ThrowsAsync<MimirApiException>(() => api.GetServersAsync());

            Assert.That(refused!.Status, Is.EqualTo(HttpStatusCode.Unauthorized));

        }

        [Test]
        public async Task OverSsh_TheServerDown_TheClientGoesToTheNextServer_OverHttps()
        {

            await SyncAll();

            // b has the key, by the replication: over HTTPS, the key signs in there.
            using var pool = Pool(SshServer, new SyncServer(b.Base, Name: "b"));

            var api = new MimirApi(pool);

            await api.GetServersAsync();

            Assert.That(pool.Current, Is.EqualTo(SshServer));

            await ssh.DisposeAsync();

            await api.GetFeedAsync(_ => null);

            Assert.That(pool.Current!.Name,                                            Is.EqualTo("b"));
            Assert.That(pool.Status().Single(status => status.Server.IsSsh).DownUntil, Is.Not.Null);

        }

        [Test]
        public async Task OverSsh_TheLoginsKeyAndItsOneTimePasswords_SignIn_AndNoOtherKey()
        {

            // Another key: refused, as a wrong password is.
            var stranger = new TestKey(SshHostKey.GenerateEd25519());

            using (var pool = new ServerPool([ SshServer ], "alice", stranger) { OpenChannel = HermodChannel.Opener(stranger.Inner) })
            {
                var refused = await Assert.ThrowsAsync<MimirApiException>(() => new MimirApi(pool).GetServersAsync());
                Assert.That(refused!.Status, Is.EqualTo(HttpStatusCode.Unauthorized));
            }

            // Another host key than the one given: no answer from it at all.
            var impostor = new SyncServer(new Uri($"ssh://127.0.0.1:{ssh.Port}"), "SHA256:" + new String('A', 43));

            using (var pool = new ServerPool([ impostor ], "alice", key) { OpenChannel = HermodChannel.Opener(key.Inner) })
                Assert.That(async () => await new MimirApi(pool).GetServersAsync(), Throws.InstanceOf<ServersUnavailableException>());

            // One-time passwords.
            var config = a.Replicator.Totp.Generate("alice");

            using (var pool = new ServerPool([ SshServer ], "alice", () => HermodTotpKeyboardInteractive.Generate(config)) { OpenChannel = HermodChannel.Opener(null, config) })
            {
                Assert.That(await new MimirApi(pool).GetServersAsync(), Is.Not.Empty);
                Assert.That(ssh.Sessions.Single(session => session.Kind == "sync").Method, Is.EqualTo("keyboard-interactive"));
            }

        }

        [TestCase(new Byte[] { 0x80 },                                    TestName = "NotAMap")]
        [TestCase(new Byte[] { 0xa1, 0x01, 0x01 },                        TestName = "ANumberAsKey")]
        [TestCase(new Byte[] { 0xa2, 0x61, 0x61, 0x01, 0x61, 0x61, 0x02 }, TestName = "AKeyTwice")]
        [TestCase(new Byte[] { 0xa0, 0x00 },                              TestName = "SomethingAfterTheMap")]
        [TestCase(new Byte[] { 0xa1, 0x61 },                              TestName = "CutShort")]
        [TestCase(new Byte[] { 0xa1, 0x61, 0x74, 0xc0, 0x01 },            TestName = "ATimeThatIsNoText")]
        [TestCase(new Byte[] { 0xa1, 0x61, 0x74, 0xfb, 0x3f, 0xf0, 0, 0, 0, 0, 0, 0 }, TestName = "AFloat")]
        [TestCase(null,                                                   TestName = "NestedTooDeep")]
        public async Task OverSsh_AMessageThatIsNoneOfThisProtocol_ClosesTheChannel_AndNothingElse(Byte[]? Message)
        {

            // 40 lists, one in the other, in a map.
            Message ??= [ 0xa1, 0x61, 0x61, .. Enumerable.Repeat((Byte) 0x81, 40), 0x00 ];

            var closed   = new TaskCompletionSource<String>(TaskCreationOptions.RunContinuationsAsynchronously);
            var opener   = HermodChannel.Opener(key.Inner);

            await using (var channel = await opener(SshServer, "alice", _ => Task.CompletedTask, why => closed.TrySetResult(why), default))
            {

                await channel.SendAsync(Message, default);

                var why = await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));

                // Cut off for what it sent - not for anything else.
                Assert.That(why, Does.Contain("no CBOR of this protocol").Or.Contain("A message is a CBOR map").Or.Contain("The keys of a map are text")
                                     .Or.Contain("tag 0").Or.Contain("has no place in this protocol"));
                TestContext.Out.WriteLine(why);

            }

            // The server goes on as before.
            using var pool = Pool(SshServer);

            Assert.That(await new MimirApi(pool).GetServersAsync(), Is.Not.Empty);

        }

        [Test]
        public async Task AProgramWithoutSsh_PassesSshServersOver()
        {

            using var pool = new ServerPool([ SshServer, new SyncServer(a.Base) ], "alice", "alices-password");

            await new MimirApi(pool).GetServersAsync();

            Assert.That(pool.Current!.Url, Is.EqualTo(a.Base));
            Assert.That(pool.Status().Single(status => status.Server.IsSsh).LastError, Does.Contain("does not speak SSH"));

        }

        [Test]
        public void SyncServers_OfSsh_AreNamedAsSshHasThem()
        {

            var server = new SyncServer(new Uri("ssh://files.example.org:8022"), "sha256:" + new String('b', 43));

            Assert.That(server.IsSsh,      Is.True);
            Assert.That(server.Host,       Is.EqualTo("files.example.org"));
            Assert.That(server.Port,       Is.EqualTo(8022));
            Assert.That(server.HostKey,    Is.EqualTo("SHA256:" + new String('b', 43)));
            Assert.That(server.Url,        Is.EqualTo(new Uri("ssh://files.example.org:8022/")));

            Assert.That(new SyncServer(new Uri("ssh://files.example.org")).Port, Is.EqualTo(22));

            Assert.That(() => new SyncServer(new Uri("ssh://alice@files.example.org")),           Throws.ArgumentException);
            Assert.That(() => new SyncServer(new Uri("ssh://files.example.org/home")),            Throws.ArgumentException);
            Assert.That(() => new SyncServer(new Uri("ssh://files.example.org"), new String('a', 64)), Throws.ArgumentException);
            Assert.That(() => new SyncServer(new Uri("ftp://files.example.org")),                 Throws.ArgumentException);

        }

    }

}
