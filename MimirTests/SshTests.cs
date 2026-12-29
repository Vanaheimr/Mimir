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

using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.SSH;
using org.GraphDefined.Vanaheimr.Hermod.SSH.Client;
using org.GraphDefined.Vanaheimr.Illias;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir.Tests
{

    /// <summary>
    /// The logins' SSH keys, one authorized_keys file each.
    /// </summary>
    [TestFixture]
    public class SshKeysTests
    {

        private String   directory  = null!;
        private SshKeys  keys       = null!;

        [SetUp]
        public void SetUp()
        {
            directory  = Path.Combine(Path.GetTempPath(), "mimir-tests", Guid.NewGuid().ToString("N"));
            keys       = new SshKeys(directory);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }

        private static String Line(ISshHostKey Key, String Comment = "")
            => SshPublicKey.FromHostKey(Key, Comment).ToAuthorizedKeyLine();


        [Test]
        public void AKey_IsAddedOnce_FoundByItsBlob_AndTakenByItsFingerprint()
        {

            var key      = SshHostKey.GenerateEd25519();
            var other    = SshHostKey.GenerateEd25519();
            var changed  = new List<String>();

            keys.Changed += changed.Add;

            Assert.That(keys.TryAuthorize("alice", Line(key, "alice@laptop"), out var added, out _), Is.True);
            Assert.That(added, Has.Count.EqualTo(1));

            Assert.That(keys.TryAuthorize("alice", Line(key), out var again, out _), Is.True);
            Assert.That(again, Is.Empty, "the key it has already");

            Assert.Multiple(() => {
                Assert.That(keys.Of("alice"),                         Has.Count.EqualTo(1));
                Assert.That(keys.Find("alice", key.PublicKeyBlob),    Is.Not.Null);
                Assert.That(keys.Find("alice", other.PublicKeyBlob),  Is.Null);
                Assert.That(keys.Find("bob",   key.PublicKeyBlob),    Is.Null, "alice's key under another name");
                Assert.That(keys.LoginsWithKeys(),                    Is.EqualTo(new[] { "alice" }));
            });

            Assert.That(keys.Remove("alice", added[0][7..]),  Is.True, "the fingerprint without SHA256:");
            Assert.That(keys.Of("alice"),                     Is.Empty);
            Assert.That(keys.Remove("alice", added[0]),       Is.False);

            Assert.That(changed, Is.EqualTo(new[] { "alice", "alice" }));

        }

        [Test]
        public void RemoveAll_TakesTheFile()
        {

            keys.TryAuthorize("alice", $"{Line(SshHostKey.GenerateEd25519())}\n{Line(SshHostKey.GenerateEd25519())}", out var added, out _);

            Assert.That(added,                    Has.Count.EqualTo(2));
            Assert.That(keys.RemoveAll("alice"),  Is.EqualTo(2));
            Assert.That(File.Exists(Path.Combine(directory, "alice")), Is.False);
            Assert.That(keys.RemoveAll("alice"),  Is.EqualTo(0));

        }

        [Test]
        public void TheRfc4716BlockOfPuTTYgen_IsTaken()
        {

            var key = SshHostKey.GenerateEd25519();

            Assert.That(keys.TryAuthorize("alice", SshPublicKey.FromHostKey(key, "putty").ToRfc4716(), out var added, out var refused), Is.True, refused);
            Assert.That(keys.Find("alice", key.PublicKeyBlob), Is.Not.Null);

        }

        [TestCase("-----BEGIN OPENSSH PRIVATE KEY-----\nabc\n-----END OPENSSH PRIVATE KEY-----", "private key")]
        [TestCase("PuTTY-User-Key-File-3: ssh-ed25519",                                         "private key")]
        [TestCase("ssh-ed25519 notbase64",                                                      "no public key")]
        [TestCase("# nothing but a comment",                                                    "no public key")]
        public void WhatIsNoPublicKey_IsRefused(String Text, String Why)
        {

            Assert.That(keys.TryAuthorize("alice", Text, out _, out var refused), Is.False);
            Assert.That(refused, Does.Contain(Why));
            Assert.That(Directory.Exists(directory), Is.False, "nothing written");

        }

        [TestCase("../alice")]
        [TestCase("Alice")]
        [TestCase("")]
        public void ANameThatCannotBeALogin_HasNoKeys_AndGetsNone(String Name)
        {

            Assert.That(keys.TryAuthorize(Name, Line(SshHostKey.GenerateEd25519()), out _, out _), Is.False);
            Assert.That(keys.Of(Name), Is.Empty);

        }

        [Test]
        public void AccountsTell_WhenALoginChanges()
        {

            var accounts = new Accounts(null);
            var changed  = new List<String>();

            accounts.Changed += changed.Add;

            accounts.Add        ("alice", "a long password");
            accounts.SetGroups  ("alice", [ "admins" ]);
            accounts.SetPassword("alice", "another password");
            accounts.Remove     ("alice");
            accounts.Remove     ("alice");

            Assert.That(changed, Is.EqualTo(new[] { "alice", "alice", "alice", "alice" }));

        }

    }


    /// <summary>
    /// The SSH server: who gets the shell, who does not, and that a login
    /// which loses what let it in loses its session at once.
    /// </summary>
    [TestFixture]
    public class MimirSshServerTests
    {

        #region Data

        private String          directory  = null!;
        private Accounts        accounts   = null!;
        private SshKeys         keys       = null!;
        private ISshHostKey     aliceKey   = null!;
        private ISshHostKey     bobKey     = null!;
        private MimirSshServer  server     = null!;
        private RecordingLogger log        = null!;

        #endregion

        #region SetUp() / TearDown()

        [SetUp]
        public async Task SetUp()
        {

            directory  = Path.Combine(Path.GetTempPath(), "mimir-tests", Guid.NewGuid().ToString("N"));
            accounts   = new Accounts(null);
            keys       = new SshKeys(directory);
            aliceKey   = SshHostKey.GenerateEd25519();
            bobKey     = SshHostKey.GenerateEd25519();
            log        = new RecordingLogger();

            accounts.Add("alice", "a long password", [ "admins" ]);
            accounts.Add("bob",   "a long password", [ "family" ]);

            keys.TryAuthorize("alice", SshPublicKey.FromHostKey(aliceKey).ToAuthorizedKeyLine(), out _, out _);
            keys.TryAuthorize("bob",   SshPublicKey.FromHostKey(bobKey).  ToAuthorizedKeyLine(), out _, out _);

            server = await MimirSshServer.Start(new MimirSshServerOptions {
                                                    FileSystem    = new VirtualFileSystem(accounts, new MountTable(null), _ => new MemoryStorage(), _ => new MemoryStorage()),
                                                    Keys          = keys,
                                                    HostKey       = SshHostKey.GenerateEd25519(),
                                                    Port          = 0,
                                                    ShellHandler  = Shell,
                                                    Logger        = log
                                                });

        }

        [TearDown]
        public async Task TearDown()
        {

            await server.DisposeAsync();

            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);

        }

        #endregion

        #region (private static) Shell(Session, Context, CancellationToken)

        /// <summary>
        /// Says hello, and waits until the session ends.
        /// </summary>
        private static async ValueTask<Int32> Shell(MimirSshSession    Session,
                                                    SshShellContext    Context,
                                                    CancellationToken  CancellationToken)
        {

            await Context.WriteAsync($"hello {Session.Login}\r\n", CancellationToken);

            try
            {
                await Task.Delay(Timeout.Infinite, CancellationToken);
            }
            catch (OperationCanceledException)
            { }

            if (Session.EndedBecause is String because && !Context.Closed.IsCancellationRequested)
                await Context.WriteAsync($"ended: {because}\r\n");

            return 0;

        }

        #endregion


        [Test]
        public void ThePortAndTheHostKey_AreKnown()
        {

            Assert.That(server.Port, Is.Not.EqualTo(0));
            Assert.That(server.HostKey, Does.StartWith("ssh-ed25519 SHA256:"));
            Assert.That(server.KnownHostsLine("127.0.0.1"),
                        Is.EqualTo($"[127.0.0.1]:{server.Port} ssh-ed25519 {Convert.ToBase64String(server.HostPublicKey.Blob)}"));

        }

        [Test]
        [CancelAfter(30_000)]
        public async Task AnAdministratorWithItsKey_GetsTheShell(CancellationToken CancellationToken)
        {

            var (client, shell, screen) = await SignIn("alice", aliceKey, CancellationToken);

            await using var signedIn  = client;
            await using var opened    = shell;

            await WaitFor(screen, "hello alice", CancellationToken);

            var session = server.Sessions.Single();

            Assert.Multiple(() => {
                Assert.That(session.Login,   Is.EqualTo("alice"));
                Assert.That(session.Method,  Is.EqualTo("publickey"));
                Assert.That(session.Key,     Is.EqualTo(SshFingerprint.Sha256(aliceKey.PublicKeyBlob)));
                Assert.That(session.Kind,    Is.EqualTo("shell"));
            });

        }

        [Test]
        [CancelAfter(30_000)]
        public async Task ALoginOutsideTheGroup_AKeyNobodyAuthorized_AndAKeyUnderAnotherName_GetNowhere(CancellationToken CancellationToken)
        {

            await Assert.CatchAsync<Exception>(async () => await Refused("bob",   bobKey,                       CancellationToken), "bob is not in @admins");
            await Assert.CatchAsync<Exception>(async () => await Refused("alice", SshHostKey.GenerateEd25519(), CancellationToken), "a key nobody authorized");
            await Assert.CatchAsync<Exception>(async () => await Refused("bob",   aliceKey,                     CancellationToken), "alice's key under bob's name");

            accounts.Remove("alice");

            await Assert.CatchAsync<Exception>(async () => await Refused("alice", aliceKey, CancellationToken), "a removed login with its key file still there");

            Assert.That(server.Sessions, Is.Empty);

        }

        [TestCase("removed",      "there is no login 'alice'")]
        [TestCase("out of group", "not in @admins")]
        [TestCase("key taken",    "no key of its")]
        [TestCase("ended",        "by the test")]
        [CancelAfter(30_000)]
        public async Task ASessionWhoseLoginLosesWhatLetItIn_IsEndedAtOnce(String What, String Because, CancellationToken CancellationToken)
        {

            var (client, shell, screen) = await SignIn("alice", aliceKey, CancellationToken);

            await using var signedIn  = client;
            await using var opened    = shell;

            await WaitFor(screen, "hello alice", CancellationToken);

            var session = server.Sessions.Single();

            switch (What)
            {
                case "removed":       accounts.Remove("alice");                                                  break;
                case "out of group":  accounts.SetGroups("alice", [ "family" ]);                                 break;
                case "key taken":     keys.Remove("alice", SshFingerprint.Sha256(aliceKey.PublicKeyBlob));       break;
                case "ended":         Assert.That(server.End("alice", "by the test"), Is.EqualTo(1));            break;
            }

            await WaitFor(screen, "ended: ", CancellationToken);
            await shell.Closed.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken);

            Assert.Multiple(() => {
                Assert.That(session.EndedBecause, Does.Contain(Because));
                Assert.That(server.Sessions,      Is.Empty);
            });

        }

        [Test]
        [CancelAfter(30_000)]
        public async Task ANewPassword_LeavesAKeySessionAlone(CancellationToken CancellationToken)
        {

            var (client, shell, screen) = await SignIn("alice", aliceKey, CancellationToken);

            await using var signedIn  = client;
            await using var opened    = shell;

            await WaitFor(screen, "hello alice", CancellationToken);

            accounts.SetPassword("alice", "a new password");
            keys.TryAuthorize("alice", SshPublicKey.FromHostKey(SshHostKey.GenerateEd25519()).ToAuthorizedKeyLine(), out _, out _);

            Assert.That(server.Sessions.Single().EndedBecause, Is.Null);

        }


        [Test]
        [CancelAfter(30_000)]
        public async Task EveryLoginWithAKey_GetsItsFilesOverSftp_ButOnlyAnAdministratorTheShell(CancellationToken CancellationToken)
        {

            await using (var client = await Connect("bob", bobKey, CancellationToken))
            await using (var sftp   = await client.OpenSFTPClient(CancellationToken))
            {

                Assert.That(await sftp.RealPathAsync(".", CancellationToken), Is.EqualTo("/home"));

                await sftp.UploadAsync("notes.txt", "hello"u8.ToArray(), CancellationToken);

                Assert.That(Encoding.UTF8.GetString(await sftp.DownloadAsync("/home/notes.txt", CancellationToken)), Is.EqualTo("hello"));

                await sftp.UploadAsync("/home/notes.new", "hello again"u8.ToArray(), CancellationToken);
                await sftp.PosixRenameAsync("/home/notes.new", "/home/notes.txt", CancellationToken);

                Assert.That(Encoding.UTF8.GetString(await sftp.DownloadAsync("notes.txt", CancellationToken)), Is.EqualTo("hello again"));
                Assert.That((await sftp.ListDirectoryAsync("/", CancellationToken)).Select(entry => entry.Name), Does.Contain("home"));

                var session = server.Sessions.Single();

                Assert.Multiple(() => {
                    Assert.That(session.Login,  Is.EqualTo("bob"));
                    Assert.That(session.Kind,   Is.EqualTo("sftp"));
                });

            }

            await WaitUntil(() => server.Sessions.Count == 0, CancellationToken);

            await Assert.CatchAsync<Exception>(async () => await Refused("bob", bobKey, CancellationToken), "the shell is for @admins");

        }

        [Test]
        [CancelAfter(30_000)]
        public async Task AnSftpSession_WhoseKeyIsTakenAway_IsEndedAtOnce(CancellationToken CancellationToken)
        {

            await using var client  = await Connect("bob", bobKey, CancellationToken);
            await using var sftp    = await client.OpenSFTPClient(CancellationToken);

            await sftp.StatAsync("/home", CancellationToken);

            var session = server.Sessions.Single();

            keys.Remove("bob", SshFingerprint.Sha256(bobKey.PublicKeyBlob));

            Assert.That(session.EndedBecause, Does.Contain("no key of its"));

            await WaitUntil(() => server.Sessions.Count == 0, CancellationToken);

            await Assert.CatchAsync<Exception>(async () => await sftp.StatAsync("/home", CancellationToken));

        }

        [Test]
        [CancelAfter(30_000)]
        public async Task WithoutSftp_OnlyAnAdministratorSignsIn(CancellationToken CancellationToken)
        {

            await using var withoutSftp = await MimirSshServer.Start(new MimirSshServerOptions {
                                                                         FileSystem    = server.Options.FileSystem,
                                                                         Keys          = keys,
                                                                         HostKey       = SshHostKey.GenerateEd25519(),
                                                                         Port          = 0,
                                                                         ShellHandler  = Shell,
                                                                         Sftp          = false
                                                                     });

            await Assert.CatchAsync<Exception>(async () => {
                await using var client = await SSHClient.Connect("127.0.0.1",
                                                                 IPPort.Parse(withoutSftp.Port),
                                                                 new SSHClientOptions {
                                                                     Username       = User_Id.Parse("bob"),
                                                                     Credentials    = [ bobKey ],
                                                                     VerifyHostKey  = blob => blob.AsSpan().SequenceEqual(withoutSftp.HostPublicKey.Blob)
                                                                 },
                                                                 CancellationToken);
                await using var sftp = await client.OpenSFTPClient(CancellationToken);
            });

        }

        /// <summary>
        /// The log is shown on terminals: a command nobody runs is no way to
        /// send one of them control characters.
        /// </summary>
        [Test]
        [CancelAfter(30_000)]
        public async Task ACommandThatIsRefused_IsLogged_WithoutItsControlCharacters(CancellationToken CancellationToken)
        {

            await using var client = await Connect("bob", bobKey, CancellationToken);

            await Assert.CatchAsync<Exception>(async () => await client.Execute("\u001b]0;title\u0007\u009b2Jrm\r\n-rf /", CancellationToken));
            await Assert.CatchAsync<Exception>(async () => await client.Execute(new String('x', 5000),                       CancellationToken));

            await WaitUntil(() => log.At(LogLevel.Info).Count(line => line.StartsWith("Refused over SSH")) == 2, CancellationToken);

            var refused = log.At(LogLevel.Info).Where(line => line.StartsWith("Refused over SSH")).ToArray();

            Assert.Multiple(() => {
                Assert.That(refused[0],                     Does.EndWith(": exec ']0;title2Jrm-rf /' - not served."));
                Assert.That(refused[0].Any(Char.IsControl), Is.False);
                Assert.That(refused[1],                     Does.EndWith("xxx...' - not served."));
                Assert.That(refused[1].Length,              Is.LessThan(400));
            });

        }

        /// <summary>
        /// The client is told exit status 255 and nothing else: why is for
        /// whoever runs the server.
        /// </summary>
        [Test]
        [CancelAfter(30_000)]
        public async Task AShellThatFails_IsLogged_WithTheReason(CancellationToken CancellationToken)
        {

            await using var failing = await MimirSshServer.Start(new MimirSshServerOptions {
                                                                     FileSystem    = server.Options.FileSystem,
                                                                     Keys          = keys,
                                                                     HostKey       = SshHostKey.GenerateEd25519(),
                                                                     Port          = 0,
                                                                     ShellHandler  = (_, _, _) => throw new InvalidOperationException("the shell\u001b[2J broke"),
                                                                     Logger        = log
                                                                 });

            await using var client  = await SSHClient.Connect("127.0.0.1",
                                                              IPPort.Parse(failing.Port),
                                                              new SSHClientOptions {
                                                                  Username       = User_Id.Parse("alice"),
                                                                  Credentials    = [ aliceKey ],
                                                                  VerifyHostKey  = blob => blob.AsSpan().SequenceEqual(failing.HostPublicKey.Blob)
                                                              },
                                                              CancellationToken);

            await using var shell   = await client.OpenShell(CancellationToken: CancellationToken);

            await shell.Closed.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken);

            Assert.Multiple(() => {
                Assert.That(log.At(LogLevel.Warning),  Has.One.EqualTo("The command line over SSH of 'alice' failed: InvalidOperationException: the shell[2J broke"));
                Assert.That(failing.Sessions,          Is.Empty);
            });

        }

        /// <summary>
        /// A client that goes away is the end of a shell, and no failure of it.
        /// </summary>
        [Test]
        [CancelAfter(30_000)]
        public async Task AShellWhoseClientGoesAway_IsNoFailure(CancellationToken CancellationToken)
        {

            var ended = new TaskCompletionSource();

            await using var throwing = await MimirSshServer.Start(new MimirSshServerOptions {
                                                                      FileSystem    = server.Options.FileSystem,
                                                                      Keys          = keys,
                                                                      HostKey       = SshHostKey.GenerateEd25519(),
                                                                      Port          = 0,
                                                                      ShellHandler  = async (_, _, ending) => {
                                                                                          try
                                                                                          {
                                                                                              await Task.Delay(Timeout.Infinite, ending);
                                                                                              return 0;
                                                                                          }
                                                                                          finally
                                                                                          {
                                                                                              ended.TrySetResult();
                                                                                          }
                                                                                      },
                                                                      Logger        = log
                                                                  });

            await using (var client = await SSHClient.Connect("127.0.0.1",
                                                              IPPort.Parse(throwing.Port),
                                                              new SSHClientOptions {
                                                                  Username       = User_Id.Parse("alice"),
                                                                  Credentials    = [ aliceKey ],
                                                                  VerifyHostKey  = blob => blob.AsSpan().SequenceEqual(throwing.HostPublicKey.Blob)
                                                              },
                                                              CancellationToken))
            await using (await client.OpenShell(CancellationToken: CancellationToken))
                await WaitUntil(() => throwing.Sessions.Count == 1, CancellationToken);

            await ended.Task.WaitAsync(CancellationToken);
            await WaitUntil(() => throwing.Sessions.Count == 0, CancellationToken);

            Assert.That(log.At(LogLevel.Warning), Is.Empty);

        }


        #region (private static) WaitUntil(Condition, CancellationToken)

        private static async Task WaitUntil(Func<Boolean> Condition, CancellationToken CancellationToken)
        {
            while (!Condition())
                await Task.Delay(20, CancellationToken);
        }

        #endregion

        #region (private) SignIn(Login, Key, CancellationToken) / Refused(...)

        private async Task<(SSHClient, SshClientShell, StringBuilder)> SignIn(String Login, ISshHostKey Key, CancellationToken CancellationToken)
        {

            var client  = await Connect(Login, Key, CancellationToken);
            var shell   = await client.OpenShell(new SshPty("xterm", new SshWindowSize(120, 30), new Dictionary<Byte, UInt32>()),
                                                 CancellationToken: CancellationToken);
            var screen  = new StringBuilder();

            _ = ReadInto(shell, screen, CancellationToken);

            return (client, shell, screen);

        }

        /// <summary>
        /// Sign in and ask for a shell - which is to fail on the way.
        /// </summary>
        private async Task Refused(String Login, ISshHostKey Key, CancellationToken CancellationToken)
        {

            await using var client = await Connect(Login, Key, CancellationToken);
            await using var shell  = await client.OpenShell(new SshPty("xterm", new SshWindowSize(120, 30), new Dictionary<Byte, UInt32>()),
                                                            CancellationToken: CancellationToken);

            var screen = new StringBuilder();
            _ = ReadInto(shell, screen, CancellationToken);

            await shell.Closed.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken);

            lock (screen)
                if (!screen.ToString().Contains("hello"))
                    throw new InvalidOperationException($"refused: {screen}");

        }

        private ValueTask<SSHClient> Connect(String Login, ISshHostKey Key, CancellationToken CancellationToken)

            => SSHClient.Connect("127.0.0.1",
                                 IPPort.Parse(server.Port),
                                 new SSHClientOptions {
                                     Username       = User_Id.Parse(Login),
                                     Credentials    = [ Key ],
                                     VerifyHostKey  = blob => blob.AsSpan().SequenceEqual(server.HostPublicKey.Blob)
                                 },
                                 CancellationToken);

        #endregion

        #region (private static) ReadInto(Shell, Screen, CancellationToken) / WaitFor(Screen, Text, CancellationToken)

        private static async Task ReadInto(SshClientShell Shell, StringBuilder Screen, CancellationToken CancellationToken)
        {

            var buffer = new Byte[4096];

            try
            {
                while (await Shell.Output.ReadAsync(buffer, CancellationToken) is var read and > 0)
                    lock (Screen)
                        Screen.Append(Encoding.UTF8.GetString(buffer, 0, read));
            }
            catch
            {
                // The session ended.
            }

        }

        private static async Task WaitFor(StringBuilder Screen, String Text, CancellationToken CancellationToken)
        {
            while (true)
            {

                lock (Screen)
                    if (Screen.ToString().Contains(Text))
                        return;

                await Task.Delay(20, CancellationToken);

            }
        }

        #endregion

    }

}
