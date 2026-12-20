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
using System.Text.Json.Nodes;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Hermod.SSH;
using org.GraphDefined.Vanaheimr.Hermod.SSH.Client;
using org.GraphDefined.Vanaheimr.Mimir.SyncClient;

using Node = org.GraphDefined.Vanaheimr.Mimir.Tests.ReplicationTests.Node;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir.Tests
{

    /// <summary>
    /// The secrets the logins' time-based one-time passwords are made of: kept
    /// readable by the server alone, replicated like the SSH keys.
    /// </summary>
    [TestFixture]
    public class TotpSecretsTests
    {

        private String       directory  = null!;
        private TotpSecrets  secrets    = null!;

        [SetUp]
        public void SetUp()
        {
            directory  = Path.Combine(Path.GetTempPath(), "mimir-tests", Guid.NewGuid().ToString("N"));
            secrets    = new TotpSecrets(directory);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }

        [Test]
        public void ASecret_IsMade_Kept_AndTakenAway()
        {

            var changed = new List<String>();
            secrets.Changed += changed.Add;

            Assert.That(secrets.Of("alice"), Is.Null);

            var config = secrets.Generate("alice");

            Assert.That(config.SharedSecret.Length,               Is.EqualTo(TotpSecrets.SecretLength));
            Assert.That(config.SharedSecret.All(TotpSecrets.SecretAlphabet.Contains), Is.True);
            Assert.That(secrets.Of("alice")!.SharedSecret,        Is.EqualTo(config.SharedSecret));
            Assert.That(secrets.LoginsWithSecrets(),              Is.EqualTo(new[] { "alice" }));
            Assert.That(secrets.Generate("alice").SharedSecret,   Is.Not.EqualTo(config.SharedSecret), "a new one in place of the old");

            if (!OperatingSystem.IsWindows())
                Assert.That(File.GetUnixFileMode(Path.Combine(directory, "alice.json")), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));

            var now = HermodTotpKeyboardInteractive.Generate(secrets.Of("alice")!);

            Assert.That(secrets.Verify("alice", now),             Is.True);
            Assert.That(secrets.Verify("alice", "000000000000"),  Is.False);
            Assert.That(secrets.Verify("bob",   now),             Is.False);

            Assert.That(secrets.Remove("alice"),                  Is.True);
            Assert.That(secrets.Remove("alice"),                  Is.False);
            Assert.That(secrets.Of("alice"),                      Is.Null);
            Assert.That(changed,                                  Is.EqualTo(new[] { "alice", "alice", "alice" }));

        }

        [TestCase("../alice")]
        [TestCase("")]
        public void ANameThatCannotBeALogin_GetsNoSecret(String Name)
        {
            Assert.That(() => secrets.Generate(Name), Throws.ArgumentException);
            Assert.That(secrets.Of(Name), Is.Null);
        }

    }


    /// <summary>
    /// "Authorization: TOTP" at the API, and one-time passwords over SSH -
    /// keyboard-interactive, and bound to the connection.
    /// </summary>
    [TestFixture]
    public class TotpSignInTests
    {

        #region Set-up

        private const String Secret    = "a-secret-the-two-servers-share-0123456789";

        private String      root    = null!;
        private Node        a       = null!;
        private Node        b       = null!;

        [SetUp]
        public async Task Start()
        {

            root = Path.Combine(Path.GetTempPath(), "mimir-totp-tests", Guid.NewGuid().ToString("N"));

            a = await Node.Start("a", root, Seed: accounts => accounts.Add("alice", "alices-password", [ "family" ]));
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

        private static async Task<(HttpStatusCode Status, String Body)> Get(Node Node, String Login, String Totp, String Path = "api/v1/session", Uri? Base = null)
        {
            using var http    = new HttpClient { BaseAddress = Base ?? Node.Base };
            using var request = new HttpRequestMessage(HttpMethod.Get, Path);
            request.Headers.TryAddWithoutValidation("Authorization", HTTPTOTPAuthentication.Create(Login, Totp).HTTPText);
            using var response = await http.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        #endregion


        [Test]
        public async Task AOneTimePassword_SignsIn_AtEveryServer_ThatHasTheSecret()
        {

            var config = a.Replicator.Totp.Generate("alice");

            var (status, body) = await Get(a, "alice", HermodTotpKeyboardInteractive.Generate(config));

            Assert.That(status,                                     Is.EqualTo(HttpStatusCode.OK), body);
            Assert.That(JsonNode.Parse(body)!["via"]!.GetValue<String>(), Is.EqualTo("totp"));
            Assert.That((await Get(a, "alice", HermodTotpKeyboardInteractive.Generate(config), "api/v1/list/home")).Status, Is.EqualTo(HttpStatusCode.OK));

            // A slot before and after count; further off does not.
            Assert.That((await Get(a, "alice", HermodTotpKeyboardInteractive.Generate(config, DateTimeOffset.UtcNow.AddSeconds(-30)))).Status, Is.EqualTo(HttpStatusCode.OK));
            Assert.That((await Get(a, "alice", HermodTotpKeyboardInteractive.Generate(config, DateTimeOffset.UtcNow.AddMinutes(-5)))).Status,  Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That((await Get(a, "alice", "AAAAAAAAAAAA")).Status, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That((await Get(a, "bob",   HermodTotpKeyboardInteractive.Generate(config))).Status, Is.EqualTo(HttpStatusCode.Unauthorized));

            // b has the secret from a.
            Assert.That((await Get(b, "alice", HermodTotpKeyboardInteractive.Generate(config))).Status, Is.EqualTo(HttpStatusCode.Unauthorized), "not yet");

            await SyncAll();

            Assert.That((await Get(b, "alice", HermodTotpKeyboardInteractive.Generate(config))).Status, Is.EqualTo(HttpStatusCode.OK));

            // Taken away on a, on b as well.
            a.Replicator.Totp.Remove("alice");
            await SyncAll();

            Assert.That((await Get(b, "alice", HermodTotpKeyboardInteractive.Generate(config))).Status, Is.EqualTo(HttpStatusCode.Unauthorized));

        }

        [Test]
        public async Task TheSyncClient_WithOneTimePasswords_SyncsWithEveryServer()
        {

            var config = a.Replicator.Totp.Generate("alice");

            await SyncAll();

            var directory = Path.Combine(root, "client");
            Directory.CreateDirectory(directory);

            using var pool = new ServerPool([ new SyncServer(a.Base, Name: "a"), new SyncServer(b.Base, Name: "b") ],
                                            "alice",
                                            () => HermodTotpKeyboardInteractive.Generate(config)) {
                                 RetryMin = TimeSpan.FromMinutes(1)
                             };

            await using var folder = new SyncFolder(new MimirApi(pool), directory, "/home");

            File.WriteAllText(Path.Combine(directory, "here.txt"), "one-time");

            var report = await folder.SyncAsync();

            Assert.That(report.Uploaded,   Is.EqualTo(1));
            Assert.That(pool.UsesTotp,     Is.True);

            using var wrongPool = new ServerPool([ new SyncServer(a.Base) ], "alice", () => "AAAAAAAAAAAA");

            var refused = await Assert.ThrowsAsync<org.GraphDefined.Vanaheimr.Mimir.SyncClient.MimirApiException>(() => new MimirApi(wrongPool).GetServersAsync());

            Assert.That(refused!.Status, Is.EqualTo(HttpStatusCode.Unauthorized));

        }

        [Test]
        public async Task OverSSH_AOneTimePassword_SignsIn_AsKeyboardInteractive_AndBoundToTheConnection()
        {

            var config = a.Replicator.Totp.Generate("alice");

            await using var ssh = await MimirSshServer.Start(new MimirSshServerOptions {
                                                                 FileSystem  = a.FileSystem,
                                                                 Keys        = a.SshKeys,
                                                                 Totp        = a.Replicator.Totp,
                                                                 HostKey     = SshHostKey.GenerateEd25519(),
                                                                 Port        = 0
                                                             });

            ValueTask<SSHClient> Connect(Func<SshKeyboardInteractiveChallenge, CancellationToken, ValueTask<String[]>>?  KeyboardInteractive,
                                         Func<Byte[], String>?                                                          SessionBound)

                => SSHClient.Connect("127.0.0.1",
                                     IPPort.Parse(ssh.Port),
                                     new SSHClientOptions {
                                         Username             = User_Id.Parse("alice"),
                                         KeyboardInteractive  = KeyboardInteractive,
                                         SessionBoundTOTP     = SessionBound,
                                         VerifyHostKey        = blob => blob.AsSpan().SequenceEqual(ssh.HostPublicKey.Blob)
                                     });

            await using (var asked = await Connect(HermodTotpKeyboardInteractive.Answer(config), null))
                Assert.That(asked, Is.Not.Null);

            await using (var bound = await Connect(null, binding => SshSessionBoundTotp.Generate(config, binding)))
                Assert.That(bound, Is.Not.Null);

            var wrong = new TOTPConfig("a-secret-that-is-not-alices-0123");

            Assert.That(async () => await (await Connect(HermodTotpKeyboardInteractive.Answer(wrong), null)).DisposeAsync(),                  Throws.Exception);
            Assert.That(async () => await (await Connect(null, binding => SshSessionBoundTotp.Generate(wrong, binding))).DisposeAsync(),     Throws.Exception);

        }

        [Test]
        public async Task OverSSH_WrongOneTimePasswords_AreThrottled_TogetherWithTheAPI()
        {

            var config = a.Replicator.Totp.Generate("alice");
            var log    = new RecordingLogger();

            await using var ssh = await MimirSshServer.Start(new MimirSshServerOptions {
                                                                 FileSystem  = a.FileSystem,
                                                                 Keys        = a.SshKeys,
                                                                 Totp        = a.Replicator.Totp,
                                                                 HostKey     = SshHostKey.GenerateEd25519(),
                                                                 Port        = 0,
                                                                 Throttle    = a.Server.Throttle,
                                                                 Logger      = log
                                                             });

            ValueTask<SSHClient> Connect(TOTPConfig Config)

                => SSHClient.Connect("127.0.0.1",
                                     IPPort.Parse(ssh.Port),
                                     new SSHClientOptions {
                                         Username             = User_Id.Parse("alice"),
                                         KeyboardInteractive  = HermodTotpKeyboardInteractive.Answer(Config),
                                         VerifyHostKey        = blob => blob.AsSpan().SequenceEqual(ssh.HostPublicKey.Blob)
                                     });

            var wrong = new TOTPConfig("a-secret-that-is-not-alices-0123");

            // Over the same address as SSH: "localhost" may well be ::1.
            var overIPv4 = new Uri($"http://127.0.0.1:{a.Server.Port}/");

            // Guesses over HTTP and over SSH, each on a connection of its own:
            // one brake counts them all.
            for (var i = 0; i < LoginThrottle.FreeAttempts - 1; i++)
                Assert.That((await Get(a, "alice", "AAAAAAAAAAAA", Base: overIPv4)).Status, Is.EqualTo(HttpStatusCode.Unauthorized), $"guess {i + 1} over HTTP");

            Assert.That(async () => await (await Connect(wrong)).DisposeAsync(), Throws.Exception, "the last free guess, over SSH");

            Assert.That(a.Server.Throttle.IsBlocked("127.0.0.1", out _), Is.True, "the guess over SSH counted");

            // A warning in the words of a wrong password over HTTP, for fail2ban.
            Assert.That(log.At(LogLevel.Warning), Has.Some.EqualTo("Sign-in over SSH as 'alice' from 127.0.0.1 failed: wrong one-time password."));

            // Now even the right one-time password waits - over SSH, where the
            // connection is closed at once, and over HTTP.
            Assert.That(async () => await (await Connect(config)).DisposeAsync(), Throws.Exception, "the right one, over SSH, while the address waits");
            Assert.That((await Get(a, "alice", HermodTotpKeyboardInteractive.Generate(config), Base: overIPv4)).Status, Is.EqualTo((HttpStatusCode) 429));

        }

        [Test]
        public async Task OverSSH_AKeyboardInteractiveThatAsksNothing_CountsForNothing()
        {

            // alice has no one-time password secret: keyboard-interactive
            // fails without a question - as OpenSSH tries it by itself once
            // its keys are not taken. No guess, so no count.
            var log = new RecordingLogger();

            await using var ssh = await MimirSshServer.Start(new MimirSshServerOptions {
                                                                 FileSystem  = a.FileSystem,
                                                                 Keys        = a.SshKeys,
                                                                 Totp        = a.Replicator.Totp,
                                                                 HostKey     = SshHostKey.GenerateEd25519(),
                                                                 Port        = 0,
                                                                 Throttle    = a.Server.Throttle,
                                                                 Logger      = log
                                                             });

            for (var i = 0; i < LoginThrottle.FreeAttempts + 1; i++)
                Assert.That(async () => await (await SSHClient.Connect("127.0.0.1",
                                                                         IPPort.Parse(ssh.Port),
                                                                         new SSHClientOptions {
                                                                             Username             = User_Id.Parse("alice"),
                                                                             KeyboardInteractive  = (challenge, token) => ValueTask.FromResult(new[] { "000000" }),
                                                                             VerifyHostKey        = blob => blob.AsSpan().SequenceEqual(ssh.HostPublicKey.Blob)
                                                                         })).DisposeAsync(),
                            Throws.Exception);

            Assert.That(a.Server.Throttle.IsBlocked("127.0.0.1", out _), Is.False);

            // Nor a line fail2ban would count.
            Assert.That(log.At(LogLevel.Warning).Where(line => line.Contains(" failed: ")), Is.Empty);

        }

    }

}
