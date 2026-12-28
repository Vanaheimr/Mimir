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

using System.Buffers.Binary;
using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.MetrologicalCBOR;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir.Tests
{

    /// <summary>
    /// What a person does with their login in the browser - another password,
    /// passkeys -, letter boxes for people without one, and the administration.
    /// </summary>
    /// <remarks>
    /// alice is in @admins, bob in @family. /team is @family rw.
    /// </remarks>
    [TestFixture]
    public class AccountAPITests
    {

        #region (class) Authenticator

        /// <summary>
        /// A security key, without the key: one P-256 key pair, for one domain.
        /// </summary>
        private sealed class Authenticator(String Domain) : IDisposable
        {

            private readonly ECDsa  key           = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            private readonly Byte[] credentialId  = RandomNumberGenerator.GetBytes(16);

            public String   Id        => Base64Url.EncodeToString(credentialId);
            public String?  User      { get; set; }
            public UInt32   Counter   { get; set; }

            private Byte[] Data(Byte Flags, Boolean WithKey)
            {

                using var data = new MemoryStream();

                data.Write(SHA256.HashData(Encoding.UTF8.GetBytes(Domain)));
                data.WriteByte(Flags);

                Span<Byte> counter = stackalloc Byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(counter, Counter);
                data.Write(counter);

                if (WithKey)
                {
                    var q = key.ExportParameters(false).Q;
                    data.Write(new Byte[16]);
                    data.WriteByte(0);
                    data.WriteByte((Byte) credentialId.Length);
                    data.Write(credentialId);
                    data.Write(new CBORMap { { 1, 2 }, { 3, -7 }, { -1, 1 }, { -2, q.X! }, { -3, q.Y! } }.ToValue().ToByteArray());
                }

                return data.ToArray();

            }

            private static Byte[] ClientData(String Type, JToken Options, String Origin)

                => Encoding.UTF8.GetBytes(new JObject(
                       new JProperty("type",         Type),
                       new JProperty("challenge",    Options["challenge"]!.Value<String>()),
                       new JProperty("origin",       Origin),
                       new JProperty("crossOrigin",  false)
                   ).ToString(Newtonsoft.Json.Formatting.None));

            /// <summary>What navigator.credentials.create() gives.</summary>
            public JObject Create(JToken Options, String Origin, Boolean Verified = true)
            {

                User = Options["user"]!["id"]!.Value<String>();

                var attestation = new CBORMap {
                                      { "fmt",       "none" },
                                      { "attStmt",   new CBORMap().ToValue() },
                                      { "authData",  Data((Byte) (Verified ? 0x45 : 0x41), WithKey: true) }
                                  }.ToValue().ToByteArray();

                return new JObject(
                           new JProperty("id",        Id),
                           new JProperty("rawId",     Id),
                           new JProperty("type",      "public-key"),
                           new JProperty("response",  new JObject(
                               new JProperty("clientDataJSON",     Base64Url.EncodeToString(ClientData("webauthn.create", Options, Origin))),
                               new JProperty("attestationObject",  Base64Url.EncodeToString(attestation)),
                               new JProperty("transports",         new JArray("internal"))
                           ))
                       );

            }

            /// <summary>What navigator.credentials.get() gives.</summary>
            public JObject Get(JToken Options, String Origin, Boolean Verified = true)
            {

                Counter++;

                var data        = Data((Byte) (Verified ? 0x05 : 0x01), WithKey: false);
                var clientData  = ClientData("webauthn.get", Options, Origin);
                var signature   = key.SignData([ .. data, .. SHA256.HashData(clientData) ], HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

                return new JObject(
                           new JProperty("id",        Id),
                           new JProperty("rawId",     Id),
                           new JProperty("type",      "public-key"),
                           new JProperty("response",  new JObject(
                               new JProperty("clientDataJSON",     Base64Url.EncodeToString(clientData)),
                               new JProperty("authenticatorData",  Base64Url.EncodeToString(data)),
                               new JProperty("signature",          Base64Url.EncodeToString(signature)),
                               new JProperty("userHandle",         User)
                           ))
                       );

            }

            public void Dispose()
                => key.Dispose();

        }

        #endregion

        #region Set-up

        private const String AlicesPassword = "alices-password";
        private const String BobsPassword   = "bobs-password";

        private String             root        = null!;
        private Accounts           accounts    = null!;
        private MountTable         mounts      = null!;
        private Shares             shares      = null!;
        private Passkeys           passkeys    = null!;
        private Peers              peers       = null!;
        private ReplicationLog     log         = null!;
        private Replicator         replicator  = null!;
        private VirtualFileSystem  vfs         = null!;
        private TestClock          clock       = null!;
        private MimirServer        server      = null!;
        private readonly List<HttpClient> clients = [];

        private String Origin
            => $"http://localhost:{server.Port}";

        [SetUp]
        public async Task Start()
        {

            root        = Path.Combine(Path.GetTempPath(), "mimir-account-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "data", "team"));

            accounts    = new Accounts(null);
            accounts.Add("alice", AlicesPassword, [ "admins" ]);
            accounts.Add("bob",   BobsPassword,   [ "family" ]);

            mounts      = new MountTable(null);
            mounts.Add(VirtualPath.Parse("/team"), "team", null, [ new MountGrant("@family", Access.Write) ]);

            clock       = new TestClock();
            shares      = new Shares(Path.Combine(root, "shares.json"), clock);
            passkeys    = new Passkeys(Path.Combine(root, "passkeys"));
            peers       = new Peers(null);
            log         = new ReplicationLog(Path.Combine(root, "replication"));
            vfs         = new VirtualFileSystem(Path.Combine(root, "data"), accounts, mounts, clock);
            replicator  = new Replicator(vfs, new SshKeys(Path.Combine(root, "ssh")), shares, log, peers, Passkeys: passkeys);

            server      = await MimirServer.Start(new MimirServerOptions {
                                                      FileSystem      = vfs,
                                                      ListenAddress   = IPvXAddress.Localhost,
                                                      Port            = 0,
                                                      Shares          = shares,
                                                      Replication     = replicator,
                                                      Clock           = clock,
                                                      Administration  = new Administration {
                                                                            Group        = "admins",
                                                                            WhyNotMount  = directory => directory.StartsWith(Path.Combine(root, "data") + Path.DirectorySeparatorChar) ? null : "Not there."
                                                                        }
                                                  });

        }

        [TearDown]
        public async Task Stop()
        {

            foreach (var client in clients)
                client.Dispose();

            clients.Clear();

            await replicator.DisposeAsync();
            await server.DisposeAsync();
            log.Dispose();

            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);

        }

        /// <summary>A browser: it keeps its cookies.</summary>
        private HttpClient Browser()
        {
            var client = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = new Uri($"{Origin}/api/v1/") };
            clients.Add(client);
            return client;
        }

        private async Task<HttpClient> SignedIn(String Login, String Password)
        {
            var browser = Browser();
            var (status, _) = await Send(browser, HttpMethod.Post, "session", new { login = Login, password = Password });
            Assert.That(status, Is.EqualTo(HttpStatusCode.OK));
            return browser;
        }

        private static async Task<(HttpStatusCode Status, JObject JSON)> Send(HttpClient Client, HttpMethod Method, String Path, Object? Body = null)
        {

            using var request = new HttpRequestMessage(Method, Path);

            if (Body is not null)
                request.Content = new StringContent(Body as String ?? Newtonsoft.Json.JsonConvert.SerializeObject(Body), Encoding.UTF8, "application/json");

            using var response = await Client.SendAsync(request);

            var text = await response.Content.ReadAsStringAsync();

            return (response.StatusCode, text.StartsWith('{') ? JObject.Parse(text) : []);

        }

        private static async Task<HttpStatusCode> Status(HttpClient Client, HttpMethod Method, String Path, Object? Body = null)
            => (await Send(Client, Method, Path, Body)).Status;

        #endregion


        #region Another password

        [Test]
        public async Task APassword_IsChangedByWhoKnowsIt_AndEndsEveryOtherSession()
        {

            var here   = await SignedIn("bob", BobsPassword);
            var there  = await SignedIn("bob", BobsPassword);

            Assert.That((await Send(here, HttpMethod.Post, "session/password", new { current = "not-it-not-it", @new = "another-password" })).JSON["error"]!.Value<String>(), Is.EqualTo("WrongPassword"));
            Assert.That((await Send(here, HttpMethod.Post, "session/password", new { current = BobsPassword,    @new = "short" })).           JSON["error"]!.Value<String>(), Is.EqualTo("BadPassword"));
            Assert.That(accounts.Authenticate("bob", BobsPassword), Is.Not.Null, "unchanged");

            var (status, json) = await Send(here, HttpMethod.Post, "session/password", new { current = BobsPassword, @new = "another-password" });

            Assert.That(status,                                             Is.EqualTo(HttpStatusCode.OK));
            Assert.That(json["ended"]!.Value<Int32>(),                      Is.EqualTo(1));
            Assert.That(accounts.Authenticate("bob", "another-password"),   Is.Not.Null);
            Assert.That(await Status(here,  HttpMethod.Get, "session"),     Is.EqualTo(HttpStatusCode.OK), "this browser goes on");
            Assert.That(await Status(there, HttpMethod.Get, "session"),     Is.EqualTo(HttpStatusCode.Unauthorized));

        }

        [Test]
        public async Task GuessingAtTheOldPassword_IsSlowedDown_AsAtTheSignIn()
        {

            var browser = await SignedIn("bob", BobsPassword);
            var last    = HttpStatusCode.OK;

            for (var i = 0; i < 10 && last != HttpStatusCode.TooManyRequests; i++)
                last = await Status(browser, HttpMethod.Post, "session/password", new { current = $"guess-{i}", @new = "another-password" });

            Assert.That(last, Is.EqualTo(HttpStatusCode.TooManyRequests));

        }

        #endregion

        #region Passkeys

        private async Task<Authenticator> WithPasskey(HttpClient Browser, String Password)
        {

            var authenticator      = new Authenticator("localhost");
            var (status, options)  = await Send(Browser, HttpMethod.Post, "passkeys/options", new { password = Password });

            Assert.That(status, Is.EqualTo(HttpStatusCode.OK), options.ToString());

            var (added, passkey)   = await Send(Browser, HttpMethod.Post, "passkeys",
                                                new JObject(new JProperty("ceremony",    options["ceremony"]),
                                                            new JProperty("name",        "My laptop"),
                                                            new JProperty("credential",  authenticator.Create(options["options"]!, Origin))).ToString());

            Assert.That(added, Is.EqualTo(HttpStatusCode.Created), passkey.ToString());

            return authenticator;

        }

        private async Task<(HttpClient Browser, HttpStatusCode Status, JObject JSON)> SignInWith(Authenticator Authenticator, String? Origin = null, Boolean Verified = true)
        {

            var browser       = Browser();
            var (_, options)  = await Send(browser, HttpMethod.Post, "session/passkey/options");
            var (status, json) = await Send(browser, HttpMethod.Post, "session/passkey",
                                            new JObject(new JProperty("ceremony",    options["ceremony"]),
                                                        new JProperty("credential",  Authenticator.Get(options["options"]!, Origin ?? this.Origin, Verified))).ToString());

            return (browser, status, json);

        }

        [Test]
        public async Task APasskey_SignsIn_AndItsSessionsEndWithIt()
        {

            var browser         = await SignedIn("bob", BobsPassword);

            Assert.That((await Send(browser, HttpMethod.Post, "passkeys/options", new { password = "not-it" })).JSON["error"]!.Value<String>(), Is.EqualTo("WrongPassword"), "a browser left open is not enough");

            using var passkey   = await WithPasskey(browser, BobsPassword);

            var (other, status, json) = await SignInWith(passkey);

            Assert.That(status,                          Is.EqualTo(HttpStatusCode.OK), json.ToString());
            Assert.That(json["login"]!.Value<String>(),  Is.EqualTo("bob"));
            Assert.That(json["via"]!.  Value<String>(),  Is.EqualTo("passkey"));

            var listed          = (await Send(browser, HttpMethod.Get, "passkeys")).JSON["passkeys"]!.Single();

            Assert.That(listed["name"]!.Value<String>(), Is.EqualTo("My laptop"));
            Assert.That(listed["lastUsed"]!.Type,        Is.Not.EqualTo(JTokenType.Null));

            // A new password leaves it as it is.
            accounts.SetPassword("bob", "another-password");
            Assert.That((await SignInWith(passkey)).Status, Is.EqualTo(HttpStatusCode.OK));

            browser             = await SignedIn("bob", "another-password");
            other               = (await SignInWith(passkey)).Browser;

            Assert.That(await Status(browser, HttpMethod.Delete, $"passkeys/{passkey.Id}"),  Is.EqualTo(HttpStatusCode.NoContent));
            Assert.That(await Status(other,   HttpMethod.Get,    "session"),                 Is.EqualTo(HttpStatusCode.Unauthorized), "ended with the passkey");
            Assert.That(await Status(browser, HttpMethod.Get,    "session"),                 Is.EqualTo(HttpStatusCode.OK));
            Assert.That((await SignInWith(passkey)).Status,                                  Is.EqualTo(HttpStatusCode.Unauthorized));

        }

        [Test]
        public async Task APasskey_IsRefused_FromAnotherPage_WithoutItsHolder_Copied_OrTwice()
        {

            using var passkey = await WithPasskey(await SignedIn("bob", BobsPassword), BobsPassword);

            Assert.That((await SignInWith(passkey, Origin: "https://localhost.evil.example")).Status,  Is.EqualTo(HttpStatusCode.Unauthorized), "a page that looks like this one");
            Assert.That((await SignInWith(passkey, Verified: false)).Status,                           Is.EqualTo(HttpStatusCode.Unauthorized), "nobody showed that it is theirs");

            // The same answer sent once more.
            var browser       = Browser();
            var (_, options)  = await Send(browser, HttpMethod.Post, "session/passkey/options");
            var answer        = new JObject(new JProperty("ceremony", options["ceremony"]), new JProperty("credential", passkey.Get(options["options"]!, Origin))).ToString();

            Assert.That(await Status(browser, HttpMethod.Post, "session/passkey", answer), Is.EqualTo(HttpStatusCode.OK));
            Assert.That(await Status(browser, HttpMethod.Post, "session/passkey", answer), Is.EqualTo(HttpStatusCode.Unauthorized));

            // A counter that goes backwards: there is a copy of it.
            passkey.Counter = 0;
            Assert.That((await SignInWith(passkey)).Status, Is.EqualTo(HttpStatusCode.Unauthorized));

        }

        [Test]
        public async Task APasskeysChallenge_Expires_AndIsForTheLoginItWasMadeFor()
        {

            var bob                 = await SignedIn("bob",   BobsPassword);
            var alice               = await SignedIn("alice", AlicesPassword);
            using var authenticator = new Authenticator("localhost");

            async Task<HttpStatusCode> Add(HttpClient For, HttpClient By, TimeSpan After)
            {
                var (_, options) = await Send(For, HttpMethod.Post, "passkeys/options", new { password = For == bob ? BobsPassword : AlicesPassword });
                clock.Now += After;
                return await Status(By, HttpMethod.Post, "passkeys",
                                    new JObject(new JProperty("ceremony", options["ceremony"]), new JProperty("credential", authenticator.Create(options["options"]!, Origin))).ToString());
            }

            Assert.That(await Add(alice, bob, TimeSpan.Zero),              Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(await Add(bob,   bob, TimeSpan.FromMinutes(3)),    Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(await Add(bob,   bob, TimeSpan.Zero),              Is.EqualTo(HttpStatusCode.Created));

        }

        #endregion

        #region Letter boxes

        private static async Task<HttpResponseMessage> Piece(HttpClient Client, String Path, Int64 Offset, Byte[] Bytes, Boolean Complete)
        {
            var request = new HttpRequestMessage(HttpMethod.Patch, Path) { Content = new ByteArrayContent(Bytes) };
            request.Headers.TryAddWithoutValidation("Upload-Offset",    Offset.ToString());
            request.Headers.TryAddWithoutValidation("Upload-Complete",  Complete ? "?1" : "?0");
            return await Client.SendAsync(request);
        }

        private static async Task<(HttpStatusCode Status, String Text)> Drop(HttpClient Client, String Token, String Name, String Text)
        {

            var bytes          = Encoding.UTF8.GetBytes(Text);
            var (begun, json)  = await Send(Client, HttpMethod.Post, $"shared/{Token}/uploads", new { name = Name, length = bytes.Length });

            if (begun != HttpStatusCode.Created)
                return (begun, json.ToString());

            using var response = await Piece(Client, $"shared/{Token}/uploads/{json["id"]}", 0, bytes, Complete: true);

            return (response.StatusCode, json + await response.Content.ReadAsStringAsync());

        }

        [Test]
        public async Task ALetterBox_TakesFiles_AndTellsNothingOfWhatIsInIt()
        {

            await File.WriteAllTextAsync(Path.Combine(root, "data", "team", "plan.txt"), "bob's plan");

            var bob             = await SignedIn("bob", BobsPassword);
            var (made, share)   = await Send(bob, HttpMethod.Post, "shares", new { path = "/team", kind = "drop", label = "Photos of the party" });

            Assert.That(made,                                   Is.EqualTo(HttpStatusCode.Created), share.ToString());
            Assert.That(share["maxBytes"]!.Value<Int64>(),      Is.EqualTo(MimirServer.DefaultDropBytes));

            var token           = share["token"]!.Value<String>()!;
            var stranger        = Browser();
            var info            = (await Send(stranger, HttpMethod.Get, $"shared/{token}")).JSON;

            Assert.That(info["kind"]!. Value<String>(),         Is.EqualTo("drop"));
            Assert.That(info["label"]!.Value<String>(),         Is.EqualTo("Photos of the party"));
            Assert.That(info.ToString(),                        Does.Not.Contain("team").And.Not.Contain("bob"));

            foreach (var hidden in new[] { "list", "files/plan.txt", "list/plan.txt", "files" })
                Assert.That(await Status(stranger, HttpMethod.Get, $"shared/{token}/{hidden}"), Is.EqualTo(HttpStatusCode.Forbidden), hidden);

            // A name that is taken: kept beside, and the visitor sees no difference.
            var taken           = await Drop(stranger, token, "plan.txt",  "a stranger's plan");
            var free            = await Drop(stranger, token, "other.txt", "a stranger's file");

            Assert.That(taken.Status,                           Is.EqualTo(HttpStatusCode.OK), taken.Text);
            Assert.That(free. Status,                           Is.EqualTo(HttpStatusCode.OK));
            Assert.That(taken.Text,                             Does.Not.Contain("(2)").And.Not.Contain("team"));

            Assert.That(Directory.GetFiles(Path.Combine(root, "data", "team")).Select(Path.GetFileName).Order(), Is.EqualTo(new[] { "other.txt", "plan (2).txt", "plan.txt" }));
            Assert.That(await File.ReadAllTextAsync(Path.Combine(root, "data", "team", "plan.txt")), Is.EqualTo("bob's plan"));

            Assert.That((await Send(bob, HttpMethod.Get, "shares")).JSON["shares"]!.Single()["received"]!.Value<Int64>(), Is.EqualTo("a stranger's plan".Length + "a stranger's file".Length));
            Assert.That(new Shares(Path.Combine(root, "shares.json"), clock).All.Single(), Is.EqualTo(shares.All.Single()), "as it is in the file");

            foreach (var name in new[] { "../plan.txt", "a/b.txt", "", ".mimir-x", "..", "a\\b" })
                Assert.That((await Drop(stranger, token, name, "x")).Status, Is.EqualTo(HttpStatusCode.BadRequest), $"'{name}'");

        }

        [Test]
        public async Task ALetterBox_GoesOnAfterABreak_AndTakesNoMoreThanItMay()
        {

            var bob         = await SignedIn("bob", BobsPassword);
            var token       = (await Send(bob, HttpMethod.Post, "shares", new { path = "/team", kind = "drop", maxBytes = 100 })).JSON["token"]!.Value<String>()!;
            var stranger    = Browser();

            Assert.That((await Drop(stranger, token, "large.bin", new String('x', 101))).Status, Is.EqualTo(HttpStatusCode.InsufficientStorage));

            var begun       = (await Send(stranger, HttpMethod.Post, $"shared/{token}/uploads", new { name = "a.bin", length = 60 })).JSON;
            var upload      = $"shared/{token}/uploads/{begun["id"]}";

            Assert.That((await Drop(stranger, token, "b.bin", new String('x', 60))).Status, Is.EqualTo(HttpStatusCode.InsufficientStorage), "what is on its way counts");

            using (var piece = await Piece(stranger, upload, 0, new Byte[20], Complete: false))
                Assert.That(piece.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

            using (var head = await stranger.SendAsync(new HttpRequestMessage(HttpMethod.Head, upload)))
                Assert.That(head.Headers.GetValues("Upload-Offset").Single(), Is.EqualTo("20"));

            // The upload of one letter box is none of another's, nor a login's.
            var other       = (await Send(bob, HttpMethod.Post, "shares", new { path = "/team", kind = "drop" })).JSON["token"]!.Value<String>()!;

            Assert.That(await Status(stranger, HttpMethod.Get, $"shared/{other}/uploads/{begun["id"]}"),  Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(await Status(bob,      HttpMethod.Get, $"uploads/{begun["id"]}"),                 Is.EqualTo(HttpStatusCode.NotFound));

            using (var piece = await Piece(stranger, upload, 20, new Byte[40], Complete: true))
                Assert.That(piece.StatusCode, Is.EqualTo(HttpStatusCode.OK));

            Assert.That(new FileInfo(Path.Combine(root, "data", "team", "a.bin")).Length, Is.EqualTo(60));

            // Taken back: it works no more.
            await Status(bob, HttpMethod.Delete, $"shares/{shares.Find(token)!.Id}");
            Assert.That((await Drop(stranger, token, "c.bin", "x")).Status, Is.EqualTo(HttpStatusCode.NotFound));

        }

        [Test]
        public async Task ALinkToRead_TakesNothing_AndOfAFileShowsThatFileOnly()
        {

            await File.WriteAllTextAsync(Path.Combine(root, "data", "team", "plan.txt"),  "the plan");
            await File.WriteAllTextAsync(Path.Combine(root, "data", "team", "other.txt"), "something else");

            var bob        = await SignedIn("bob", BobsPassword);
            var token      = (await Send(bob, HttpMethod.Post, "shares", new { path = "/team/plan.txt" })).JSON["token"]!.Value<String>()!;
            var stranger   = Browser();

            Assert.That(await stranger.GetStringAsync($"shared/{token}/files"), Is.EqualTo("the plan"));

            foreach (var path in new[] { "files/other.txt", "files/..%2Fother.txt", "list/other.txt", "files/plan.txt" })
                Assert.That((Int32) await Status(stranger, HttpMethod.Get, $"shared/{token}/{path}"), Is.InRange(400, 499), path);

            Assert.That((await Drop(stranger, token, "x.txt", "x")).Status,                                       Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That((Int32) await Status(stranger, HttpMethod.Put,    $"shared/{token}/files", "{}"),         Is.InRange(400, 499));
            Assert.That((Int32) await Status(stranger, HttpMethod.Delete, $"shared/{token}/files"),               Is.InRange(400, 499));
            Assert.That(await File.ReadAllTextAsync(Path.Combine(root, "data", "team", "plan.txt")),              Is.EqualTo("the plan"));

            // Neither a file nor something one may only read is a letter box.
            Assert.That(await Status(bob, HttpMethod.Post, "shares", new { path = "/team/plan.txt", kind = "drop" }),   Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(await Status(bob, HttpMethod.Post, "shares", new { path = "/team", kind = "drop", maxBytes = 0 }), Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(await Status(bob, HttpMethod.Post, "shares", new { path = "/team", kind = "both" }),              Is.EqualTo(HttpStatusCode.BadRequest));

        }

        #endregion

        #region Administration

        [Test]
        public async Task Administration_IsForAdministratorsAlone_WhoShowedItLately()
        {

            var bob    = await SignedIn("bob",   BobsPassword);
            var alice  = await SignedIn("alice", AlicesPassword);

            foreach (var path in new[] { "admin/accounts", "admin/mounts", "admin/peers" })
            {
                Assert.That(await Status(bob,       HttpMethod.Get, path), Is.EqualTo(HttpStatusCode.Forbidden));
                Assert.That(await Status(Browser(), HttpMethod.Get, path), Is.EqualTo(HttpStatusCode.Unauthorized));
                Assert.That(await Status(alice,     HttpMethod.Get, path), Is.EqualTo(HttpStatusCode.OK));
            }

            Assert.That(await Status(bob, HttpMethod.Post, "admin/accounts", new { login = "eve", generate = true, groups = new[] { "admins" } }), Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(await Status(bob, HttpMethod.Post, "admin/confirm",  new { password = BobsPassword }),                                     Is.EqualTo(HttpStatusCode.Forbidden));

            clock.Now += TimeSpan.FromMinutes(20);

            var (status, json) = await Send(alice, HttpMethod.Post, "admin/accounts", new { login = "carol", generate = true });

            Assert.That(status,                          Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(json["error"]!.Value<String>(),  Is.EqualTo("ConfirmPassword"));
            Assert.That(accounts.Find("carol"),          Is.Null);

            Assert.That(await Status(alice, HttpMethod.Post, "admin/confirm",  new { password = "not-it" }),        Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(await Status(alice, HttpMethod.Post, "admin/confirm",  new { password = AlicesPassword }),  Is.EqualTo(HttpStatusCode.NoContent));
            Assert.That(await Status(alice, HttpMethod.Post, "admin/accounts", new { login = "carol", generate = true }), Is.EqualTo(HttpStatusCode.Created));

        }

        [Test]
        public async Task Logins_AreAdded_Changed_AndRemoved()
        {

            var alice           = await SignedIn("alice", AlicesPassword);
            var (made, carol)   = await Send(alice, HttpMethod.Post, "admin/accounts", new { login = "carol", generate = true, groups = new[] { "family" }, quota = 1000 });

            Assert.That(made, Is.EqualTo(HttpStatusCode.Created), carol.ToString());

            var password        = carol["generated"]!.Value<String>()!;

            Assert.That(accounts.Authenticate("carol", password)?.IsIn("family"),  Is.True);
            Assert.That(accounts.Find("carol")!.Quota,                             Is.EqualTo(1000));

            var listed          = (await Send(alice, HttpMethod.Get, "admin/accounts")).JSON.ToString();
            Assert.That(listed, Does.Contain("carol").And.Not.Contain(password).And.Not.Contain("pbkdf2"));

            var browser         = await SignedIn("carol", password);

            Assert.That(await Status(alice, HttpMethod.Patch, "admin/accounts/carol", new { groups = Array.Empty<String>(), quota = (Int64?) null }), Is.EqualTo(HttpStatusCode.OK));
            Assert.That(accounts.Find("carol")!.Groups,                            Is.Empty);
            Assert.That(accounts.Find("carol")!.Quota,                             Is.Null);
            Assert.That(accounts.Authenticate("carol", password),                  Is.Not.Null, "what is not named stays");

            Assert.That(await Status(alice, HttpMethod.Delete, "admin/accounts/carol/sessions"),  Is.EqualTo(HttpStatusCode.NoContent));
            Assert.That(await Status(browser, HttpMethod.Get, "session"),                         Is.EqualTo(HttpStatusCode.Unauthorized));

            using (await WithPasskey(await SignedIn("carol", password), password))
            {
                shares.Create("carol", VirtualPath.Parse("/home"));
                Assert.That(await Status(alice, HttpMethod.Delete, "admin/accounts/carol"),       Is.EqualTo(HttpStatusCode.NoContent));
            }

            Assert.That(accounts.Find("carol"),  Is.Null);
            Assert.That(passkeys.Of("carol"),    Is.Empty, "the next one of that name does not inherit them");
            Assert.That(shares.  Of("carol"),    Is.Empty);

            foreach (var (method, path, body, expected) in new (HttpMethod, String, Object?, HttpStatusCode)[] {
                         (HttpMethod.Post,    "admin/accounts",        new { login = "bob", generate = true },              HttpStatusCode.Conflict),
                         (HttpMethod.Post,    "admin/accounts",        new { login = "Bad Name", generate = true },         HttpStatusCode.BadRequest),
                         (HttpMethod.Post,    "admin/accounts",        new { login = "dave", password = "short" },          HttpStatusCode.BadRequest),
                         (HttpMethod.Post,    "admin/accounts",        new { login = "dave", groups = "family" },           HttpStatusCode.BadRequest),
                         (HttpMethod.Post,    "admin/accounts",        new { login = "dave", quota = -1 },                  HttpStatusCode.BadRequest),
                         (HttpMethod.Patch,   "admin/accounts/nobody", new { groups = new[] { "family" } },                 HttpStatusCode.NotFound),
                         (HttpMethod.Delete,  "admin/accounts/alice",  null,                                                HttpStatusCode.Conflict),
                         (HttpMethod.Patch,   "admin/accounts/alice",  new { groups = new[] { "family" } },                 HttpStatusCode.Conflict)
                     })
                Assert.That(await Status(alice, method, path, body), Is.EqualTo(expected), $"{method} {path}");

            Assert.That(accounts.Find("dave"),                   Is.Null);
            Assert.That(accounts.Find("alice")!.IsIn("admins"),  Is.True, "the last one");

            // One's own password: this browser stays signed in.
            Assert.That(await Status(alice, HttpMethod.Patch, "admin/accounts/alice", new { password = "alices-next-password" }), Is.EqualTo(HttpStatusCode.OK));
            Assert.That(await Status(alice, HttpMethod.Get,   "session"),                                                          Is.EqualTo(HttpStatusCode.OK));

        }

        [Test]
        public async Task Mounts_AreMade_Granted_AndRemoved()
        {

            var alice = await SignedIn("alice", AlicesPassword);

            Object Grants(params (String, String)[] For)
                => For.Select(grant => new { principal = grant.Item1, access = grant.Item2 });

            var (status, json) = await Send(alice, HttpMethod.Post, "admin/mounts", new { path = "/photos of us", directory = "photos", create = true, grants = Grants(("@family", "rw"), ("*", "r")) });

            Assert.That(status, Is.EqualTo(HttpStatusCode.Created), json.ToString());
            Assert.That(Directory.Exists(Path.Combine(root, "data", "photos")), Is.True);

            var path = VirtualPath.Parse("/photos of us");

            Assert.That(mounts.Find(path)!.AccessFor(accounts.Find("bob")!),    Is.EqualTo(Access.Write));
            Assert.That(mounts.Find(path)!.AccessFor(accounts.Find("alice")!),  Is.EqualTo(Access.Read));

            Assert.That(await Status(alice, HttpMethod.Patch, "admin/mounts/photos%20of%20us", new { grants = Grants(("alice", "rw")) }), Is.EqualTo(HttpStatusCode.OK));
            Assert.That(mounts.Find(path)!.AccessFor(accounts.Find("bob")!),    Is.EqualTo(Access.None));

            Assert.That(await Status(alice, HttpMethod.Patch, "admin/mounts/photos%20of%20us", new { grants = Grants(("alice", "rw"), ("alice", "r")) }), Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(await Status(alice, HttpMethod.Post,  "admin/mounts", new { path = "/etc", directory = OperatingSystem.IsWindows() ? "C:\\Windows" : "/etc", grants = Grants() }), Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(await Status(alice, HttpMethod.Post,  "admin/mounts", new { path = "/up",  directory = "../..",  grants = Grants() }), Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(await Status(alice, HttpMethod.Post,  "admin/mounts", new { path = "/no",  directory = "no-such", grants = Grants() }), Is.EqualTo(HttpStatusCode.BadRequest));

            Assert.That(await Status(alice, HttpMethod.Delete, "admin/mounts/photos%20of%20us"), Is.EqualTo(HttpStatusCode.NoContent));
            Assert.That(await Status(alice, HttpMethod.Delete, "admin/mounts/photos%20of%20us"), Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(Directory.Exists(Path.Combine(root, "data", "photos")), Is.True, "what is in it stays");

        }

        [Test]
        public async Task OtherServers_AreAdded_WithASecretShownOnce_AndRemoved()
        {

            var alice           = await SignedIn("alice", AlicesPassword);
            var (status, json)  = await Send(alice, HttpMethod.Post, "admin/peers", new { name = "b", url = "https://b.example.org:8443/" });

            Assert.That(status, Is.EqualTo(HttpStatusCode.Created), json.ToString());

            var secret          = json["secret"]!.Value<String>()!;

            Assert.That(peers.Find("b")!.Secret,       Is.EqualTo(secret));
            Assert.That(json["url"]!.Value<String>(),  Is.EqualTo($"{Origin}/"));

            Assert.That((await Send(alice, HttpMethod.Get, "admin/peers")).JSON.ToString(), Does.Contain("b.example.org").And.Not.Contain(secret));

            Assert.That(await Status(alice, HttpMethod.Post,   "admin/peers", new { name = "b", url = "https://other.example.org/" }),                    Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(await Status(alice, HttpMethod.Post,   "admin/peers", new { name = "c", url = "file:///etc/passwd" }),                             Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(await Status(alice, HttpMethod.Post,   "admin/peers", new { name = "c", url = "https://c.example.org/", secret = "too short" }),   Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(await Status(alice, HttpMethod.Delete, "admin/peers/b"),  Is.EqualTo(HttpStatusCode.NoContent));
            Assert.That(await Status(alice, HttpMethod.Delete, "admin/peers/b"),  Is.EqualTo(HttpStatusCode.NotFound));

        }

        #endregion

    }

}
