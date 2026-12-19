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
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using org.GraphDefined.Vanaheimr.Hermod.SSH;
using org.GraphDefined.Vanaheimr.Mimir.SyncClient;

using Node = org.GraphDefined.Vanaheimr.Mimir.Tests.ReplicationTests.Node;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir.Tests
{

    /// <summary>
    /// Signing in to the API with an SSH key the login has: a challenge, signed
    /// as SSHSIG does, gives a session whose token is a Bearer token - and the
    /// sync client that keeps no password.
    /// </summary>
    [TestFixture]
    public class KeySignInTests
    {

        #region Set-up

        private const String Secret    = "a-secret-the-two-servers-share-0123456789";
        private const String Password  = "alices-password";

        private String      root    = null!;
        private Node        a       = null!;
        private Node        b       = null!;
        private Boolean     aStopped;
        private HttpClient  http    = null!;

        /// <summary>
        /// A key the test makes, as a program would read one from a file.
        /// </summary>
        private sealed class TestKey(ISshHostKey Key) : SyncKey
        {

            public override Byte[] PublicKeyBlob
                => Key.PublicKeyBlob;

            public String Line(String Options = "")
                => (Options.Length > 0 ? Options + " " : "") + $"{PublicKey} test@mimir";

            public override Task<Byte[]> SignAsync(Byte[] Data, CancellationToken CancellationToken)
                => Task.FromResult(Key.Sign(Key.AlgorithmNames[0], Data));

        }

        [SetUp]
        public async Task Start()
        {

            root      = Path.Combine(Path.GetTempPath(), "mimir-key-sign-in-tests", Guid.NewGuid().ToString("N"));
            aStopped  = false;

            a = await Node.Start("a", root, Seed: accounts => accounts.Add("alice", Password, [ "family" ]));
            b = await Node.Start("b", root);

            a.Peers.Add(b.Name, b.Base, Secret, null);
            b.Peers.Add(a.Name, a.Base, Secret, null);

            await a.Replicator.ScanAsync();
            await b.Replicator.ScanAsync();
            await SyncAll();

            http = new HttpClient { BaseAddress = a.Base };

        }

        [TearDown]
        public async Task Stop()
        {

            http.Dispose();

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

        private TestKey Authorized(String Options = "")
        {
            var key = new TestKey(SshHostKey.GenerateEd25519());
            Assert.That(a.SshKeys.TryAuthorize("alice", key.Line(Options), out _, out var refused), Is.True, refused);
            return key;
        }

        private async Task<String> ChallengeAsync()
        {
            using var response = await http.PostAsJsonAsync("api/v1/session/challenge", new JsonObject());
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
            Assert.That(json["namespace"]!.GetValue<String>(), Is.EqualTo(SyncKey.Namespace));
            return json["challenge"]!.GetValue<String>();
        }

        private async Task<HttpResponseMessage> SignInAsync(String Login, String Challenge, SyncKey Key, Byte[]? Signature = null)

            => await http.PostAsJsonAsync("api/v1/session/key",
                                          new JsonObject {
                                              ["login"]      = Login,
                                              ["challenge"]  = Challenge,
                                              ["publicKey"]  = Key.PublicKey,
                                              ["signature"]  = Convert.ToBase64String(Signature ?? await Key.SignAsync(SyncKey.SignInData(Login, Challenge), default))
                                          });

        private async Task<HttpStatusCode> WithToken(String Token, String Path = "api/v1/session")
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
            using var response = await http.SendAsync(request);
            return response.StatusCode;
        }

        #endregion


        [Test]
        public void WhatIsSigned_IsTheSameOnBothSides()
        {

            Assert.That(SyncKey.SignInData("alice", "abc"), Is.EqualTo(MimirServer.KeySignInData("alice", "abc")));
            Assert.That(SyncKey.Namespace,                  Is.EqualTo(MimirServer.KeySignInNamespace));

            // As OpenSSH's PROTOCOL.sshsig has it: the magic, then the namespace.
            Assert.That(Encoding.ASCII.GetString(SyncKey.SignInData("alice", "abc"), 0, 6), Is.EqualTo("SSHSIG"));
            Assert.That(SyncKey.SignInData("alice", "abc"), Is.Not.EqualTo(SyncKey.SignInData("bob", "abc")), "the login is signed");

        }

        [Test]
        public async Task WhatIsSigned_IsWhatSshKeygenSigns()
        {

            var directory = Path.Combine(root, "ssh-keygen");
            Directory.CreateDirectory(directory);

            var keyPath = Path.Combine(directory, "id_ed25519");

            if (!await Run("ssh-keygen", "-q", "-t", "ed25519", "-N", "", "-C", "test", "-f", keyPath))
                Assert.Ignore("No ssh-keygen here.");

            // What a client signs to sign in as alice with the challenge "abc":
            // ssh-keygen -Y sign over the message, in Mimir's namespace.
            var message = Path.Combine(directory, "message");
            File.WriteAllBytes(message, "alice\nabc"u8.ToArray());

            Assert.That(await Run("ssh-keygen", "-Y", "sign", "-q", "-f", keyPath, "-n", SyncKey.Namespace, message), Is.True);

            var armored   = File.ReadAllText(message + ".sig");
            var sshsig    = Convert.FromBase64String(String.Concat(armored.ReplaceLineEndings("\n").Split('\n').Where(line => !line.StartsWith("-----", StringComparison.Ordinal))));

            // SSHSIG, version, public key, namespace, reserved, hash, signature.
            var offset    = 6 + 4;
            Byte[] Next()
            {
                var length = (Int32) System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(sshsig.AsSpan(offset));
                var value  = sshsig.AsSpan(offset + 4, length).ToArray();
                offset    += 4 + length;
                return value;
            }

            var publicKey  = Next();
            Assert.That(Encoding.UTF8.GetString(Next()), Is.EqualTo(SyncKey.Namespace));
            Next();
            Assert.That(Encoding.UTF8.GetString(Next()), Is.EqualTo("sha512"));
            var signature  = Next();

            Assert.That(publicKey, Is.EqualTo(SshPublicKey.Parse(File.ReadAllText(keyPath + ".pub")).Blob));
            Assert.That(SshSignature.Verify(publicKey, MimirServer.KeySignInData("alice", "abc"), signature), Is.True);

            static async Task<Boolean> Run(String Program, params String[] Arguments)
            {
                try
                {
                    var start = new System.Diagnostics.ProcessStartInfo(Program) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
                    foreach (var argument in Arguments)
                        start.ArgumentList.Add(argument);
                    using var process = System.Diagnostics.Process.Start(start)!;
                    process.StandardInput.Close();
                    await process.WaitForExitAsync();
                    return process.ExitCode == 0;
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    return false;
                }
            }

        }

        [Test]
        public async Task ASignedChallenge_GivesASession_ForAsLongAsTheLoginHasTheKey()
        {

            var key       = Authorized();
            var challenge = await ChallengeAsync();

            using var signedIn = await SignInAsync("alice", challenge, key);

            Assert.That(signedIn.StatusCode, Is.EqualTo(HttpStatusCode.OK), await signedIn.Content.ReadAsStringAsync());
            Assert.That(signedIn.Headers.Contains("Set-Cookie"), Is.False, "no cookie: the client keeps the token itself");

            var json  = JsonNode.Parse(await signedIn.Content.ReadAsStringAsync())!;
            var token = json["token"]!.GetValue<String>();

            Assert.That(json["login"]!.GetValue<String>(), Is.EqualTo("alice"));
            Assert.That(json["via"]!.GetValue<String>(),   Is.EqualTo("key"));
            Assert.That(json["expires"],                   Is.Not.Null);

            Assert.That(await WithToken(token),                         Is.EqualTo(HttpStatusCode.OK));
            Assert.That(await WithToken(token, "api/v1/list/home"),     Is.EqualTo(HttpStatusCode.OK));
            Assert.That(await WithToken("not-a-token"),                 Is.EqualTo(HttpStatusCode.Unauthorized));

            // A challenge counts once.
            using (var again = await SignInAsync("alice", challenge, key))
                Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

            // The key taken from the login takes the session with it.
            Assert.That(a.SshKeys.Remove("alice", key.Fingerprint), Is.True);
            Assert.That(await WithToken(token), Is.EqualTo(HttpStatusCode.Unauthorized));

            using var refused = await SignInAsync("alice", await ChallengeAsync(), key);

            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        }

        [Test]
        public async Task AKeyOrSignatureThatIsNotRight_IsRefused()
        {

            var key      = Authorized();
            var stranger = new TestKey(SshHostKey.GenerateEd25519());

            using (var notHers = await SignInAsync("alice", await ChallengeAsync(), stranger))
                Assert.That(notHers.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "a key the login does not have");

            using (var otherChallenge = await SignInAsync("alice", await ChallengeAsync(), key, await key.SignAsync(SyncKey.SignInData("alice", "another"), default)))
                Assert.That(otherChallenge.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "a signature of something else");

            using (var otherLogin = await SignInAsync("bob", await ChallengeAsync(), key))
                Assert.That(otherLogin.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "no such login");

            using (var unknown = await SignInAsync("alice", "never-given", key))
            {
                Assert.That(unknown.StatusCode,                         Is.EqualTo(HttpStatusCode.Unauthorized));
                Assert.That(await unknown.Content.ReadAsStringAsync(),  Does.Contain("challenge is unknown or expired"));
            }

            using (var garbled = await http.PostAsJsonAsync("api/v1/session/key", new JsonObject { ["login"] = "alice" }))
                Assert.That(garbled.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        }

        [Test]
        public async Task AKeyThatIsBound_ToACommandOrToAnotherAddress_IsRefused()
        {

            var elsewhere = Authorized("from=\"10.1.2.3\"");
            var command   = Authorized("command=\"backup\"");
            var restrict  = Authorized("restrict");

            using (var refusedFrom = await SignInAsync("alice", await ChallengeAsync(), elsewhere))
                Assert.That(refusedFrom.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

            using (var refusedCommand = await SignInAsync("alice", await ChallengeAsync(), command))
                Assert.That(refusedCommand.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

            using (var restricted = await SignInAsync("alice", await ChallengeAsync(), restrict))
                Assert.That(restricted.StatusCode, Is.EqualTo(HttpStatusCode.OK), "restrict takes a pty and forwarding - nothing the API has");

        }

        [Test]
        public async Task TheSyncClient_WithAKey_SyncsAndGoesOnWithTheOtherServer()
        {

            var key = Authorized();

            await SyncAll();

            var directory = Path.Combine(root, "client");
            Directory.CreateDirectory(directory);

            using var pool = new ServerPool([ new SyncServer(a.Base, Name: "a"), new SyncServer(b.Base, Name: "b") ], "alice", key) {
                                 RetryMin = TimeSpan.FromMinutes(1)
                             };

            await using var folder = new SyncFolder(new MimirApi(pool), directory, "/home");

            await a.View("alice").WriteAsync(VirtualPath.Parse("/home/there.txt"), new MemoryStream("from a"u8.ToArray()), Overwrite: true);
            await a.Replicator.SettleAsync();

            File.WriteAllText(Path.Combine(directory, "here.txt"), "from here");

            var first = await folder.SyncAsync();

            Assert.That(first.Server!.Url,                                           Is.EqualTo(a.Base));
            Assert.That(File.ReadAllText(Path.Combine(directory, "there.txt")),     Is.EqualTo("from a"));

            await SyncAll();

            // a is gone: b, which has the key from a, takes the client.
            await a.Server.DisposeAsync();
            aStopped = true;

            File.WriteAllText(Path.Combine(directory, "while-a-is-down.txt"), "to b");

            var second = await folder.SyncAsync();

            Assert.That(second.Server!.Url,     Is.EqualTo(b.Base));
            Assert.That(second.Uploaded,       Is.EqualTo(1));

        }

        [Test]
        public async Task TheSyncClient_SignsInAgain_WhereTheServerDropsTheSession()
        {

            var key = Authorized();

            using var pool = new ServerPool([ new SyncServer(a.Base, Name: "a") ], "alice", key);

            var api = new MimirApi(pool);

            await api.GetServersAsync();

            Assert.That(a.Server.Sessions.All.Count(session => session.KeyBlob is not null), Is.EqualTo(1));

            // As after a restart of the server: every session gone.
            a.Server.Sessions.RemoveAll("alice");

            await api.GetServersAsync();

            Assert.That(a.Server.Sessions.All.Count(session => session.KeyBlob is not null), Is.EqualTo(1), "a new one");

        }

        [Test]
        public async Task TheSyncClient_WithAKeyTheLoginDoesNotHave_GetsA401()
        {

            using var pool = new ServerPool([ new SyncServer(a.Base, Name: "a") ], "alice", new TestKey(SshHostKey.GenerateEd25519()));

            var refused = await Assert.ThrowsAsync<MimirApiException>(() => new MimirApi(pool).GetServersAsync());

            Assert.That(refused!.Status, Is.EqualTo(HttpStatusCode.Unauthorized));

        }

        [Test]
        public async Task OneAddress_HasTenUnusedChallengesAtMost_AndUsingOneGivesRoom()
        {

            var given = new List<String>();

            for (var i = 0; i < MimirServer.MaxChallengesPerAddress; i++)
                given.Add(await ChallengeAsync());

            using (var refused = await http.PostAsJsonAsync("api/v1/session/challenge", new JsonObject()))
            {
                Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests), "the eleventh");
                Assert.That(refused.Headers.RetryAfter?.Delta, Is.EqualTo(MimirServer.ChallengeLifetime));
                Assert.That(JsonNode.Parse(await refused.Content.ReadAsStringAsync())!["error"]!.GetValue<String>(), Is.EqualTo("TooManyChallenges"));
            }

            // A request for a session uses its challenge up, whatever comes of it.
            using (var used = await http.PostAsJsonAsync("api/v1/session/key", new JsonObject {
                                                             ["login"]      = "alice",
                                                             ["challenge"]  = given[0],
                                                             ["publicKey"]  = "not a key",
                                                             ["signature"]  = "not a signature"
                                                         }))
                Assert.That(used.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

            await ChallengeAsync();

        }

    }

}
