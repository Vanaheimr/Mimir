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
using System.Text;
using System.Text.Json;

using org.GraphDefined.Vanaheimr.Hermod;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir.Tests
{

    /// <summary>
    /// The shares themselves: made, found by their token only, kept as hashes,
    /// expired and taken back.
    /// </summary>
    [TestFixture]
    public class SharesTests
    {

        private String     directory  = null!;
        private TestClock  clock      = null!;

        [SetUp]
        public void Start()
        {
            directory  = Path.Combine(Path.GetTempPath(), "mimir-shares-tests", Guid.NewGuid().ToString("N"));
            clock      = new TestClock();
        }

        [TearDown]
        public void Stop()
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }

        [Test]
        public void ACreatedShare_IsFoundByItsToken_AndOnlyByIt()
        {

            var shares          = new Shares(null, clock);
            var (share, token)  = shares.Create("alice", VirtualPath.Parse("/home/a.txt"));

            Assert.Multiple(() => {
                Assert.That(token.Length,                   Is.EqualTo(43), "256 bits, base64url");
                Assert.That(share.Id.Length,                Is.EqualTo(Shares.IdLength));
                Assert.That(shares.Find(token),             Is.EqualTo(share));
                Assert.That(shares.Find(token + "x"),       Is.Null);
                Assert.That(shares.Find(share.Id),          Is.Null, "the id opens nothing");
                Assert.That(shares.Find(""),                Is.Null);
                Assert.That(shares.Find(null),              Is.Null);
                Assert.That(shares.Of("alice"),             Is.EqualTo(new[] { share }));
                Assert.That(shares.Of("bob"),               Is.Empty);
                Assert.That(shares.Count,                   Is.EqualTo(1));
            });

        }

        [Test]
        public void TheFile_KeepsHashes_NotTheLinksNorThePasswords()
        {

            var file            = Path.Combine(directory, "shares.json");
            var (share, token)  = new Shares(file, clock).Create("alice", VirtualPath.Parse("/home/a.txt"), clock.Now.AddDays(7), "the-share-password");
            var text            = File.ReadAllText(file);

            Assert.That(text, Does.Not.Contain(token));
            Assert.That(text, Does.Not.Contain("the-share-password"));
            Assert.That(text, Does.Contain("$pbkdf2-sha256$"));

            var again = new Shares(file, clock).Find(token);

            Assert.That(again,                                       Is.Not.Null);
            Assert.That(again!.Path,                                 Is.EqualTo(share.Path));
            Assert.That(again.Expires,                               Is.EqualTo(share.Expires));
            Assert.That(again.Password!.Value.Verify("the-share-password"),  Is.True);

        }

        [Test]
        public void AnExpiredShare_IsNotFound_AndTheNextChangeTakesItAway()
        {

            var shares          = new Shares(null, clock);
            var (share, token)  = shares.Create("alice", VirtualPath.Parse("/home/a.txt"), clock.Now.AddHours(1));

            clock.Now = clock.Now.AddHours(1);

            Assert.That(shares.Find(token),  Is.Null);
            Assert.That(shares.Count,        Is.EqualTo(0));
            Assert.That(shares.All,          Has.Count.EqualTo(1), "until the next change");

            shares.Create("alice", VirtualPath.Parse("/home/b.txt"));

            Assert.That(shares.Get(share.Id), Is.Null);

            Assert.That(() => shares.Create("alice", VirtualPath.Parse("/home/c.txt"), clock.Now.AddSeconds(-1)),
                        Throws.ArgumentException);

        }

        [Test]
        public void Shares_AreTakenBack_OneByOne_OrAllOfALogin()
        {

            var shares          = new Shares(null, clock);
            var (first,  _)     = shares.Create("alice", VirtualPath.Parse("/home/a.txt"));
            var (second, _)     = shares.Create("alice", VirtualPath.Parse("/home/b.txt"));
            var (third,  token) = shares.Create("bob",   VirtualPath.Parse("/home/c.txt"));

            Assert.That(shares.Remove(first.Id),   Is.True);
            Assert.That(shares.Remove(first.Id),   Is.False);
            Assert.That(shares.RemoveAll("alice"), Is.EqualTo(1));
            Assert.That(shares.Get(second.Id),     Is.Null);
            Assert.That(shares.Find(token),        Is.EqualTo(third));

        }

    }


    /// <summary>
    /// The links over HTTP: who may make one, what a visitor without a login
    /// sees through it, its password, its expiry, and taking it back.
    /// </summary>
    /// <remarks>
    /// alice is in @family, bob is not. /photos is @family rw and * r.
    /// </remarks>
    [TestFixture]
    public class ShareAPITests
    {

        private String       root      = null!;
        private Accounts     accounts  = null!;
        private TestClock    clock     = null!;
        private MimirServer  server    = null!;

        private Uri Base
            => new ($"http://localhost:{server.Port}/");

        [SetUp]
        public async Task Start()
        {

            root      = Path.Combine(Path.GetTempPath(), "mimir-share-api-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "photos", "album", "sub"));
            File.WriteAllText(Path.Combine(root, "photos", "album", "one.txt"),        "one");
            File.WriteAllText(Path.Combine(root, "photos", "album", "sub", "two.txt"), "two");
            File.WriteAllText(Path.Combine(root, "photos", "outside.txt"),             "outside");

            accounts  = new Accounts(null);
            accounts.Add("alice", "alices-password", [ "family" ]);
            accounts.Add("bob",   "bobs-password");

            var mounts = new MountTable(null);
            mounts.Add(VirtualPath.Parse("/photos"), Path.Combine(root, "photos"), null, [ new MountGrant("@family", Access.Write), new MountGrant("*", Access.Read) ]);

            clock     = new TestClock();

            server    = await MimirServer.Start(new MimirServerOptions {
                                                    FileSystem     = new VirtualFileSystem(accounts,
                                                                                           mounts,
                                                                                           login => new LocalStorage(Path.Combine(root, "homes", login), CreateRoot: true),
                                                                                           mount => new LocalStorage(mount.Directory)),
                                                    ListenAddress  = IPvXAddress.Localhost,
                                                    Port           = 0,
                                                    Clock          = clock,
                                                    Shares         = new Shares(null, clock)
                                                });

        }

        [TearDown]
        public async Task Stop()
        {

            await server.DisposeAsync();

            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);

        }

        #region Helpers

        private HttpClient Basic(String Login, String Password)
        {
            var client = new HttpClient { BaseAddress = Base };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Login}:{Password}")));
            return client;
        }

        private HttpClient Alice()    => Basic("alice", "alices-password");
        private HttpClient Bob()      => Basic("bob",   "bobs-password");
        private HttpClient Visitor()  => new () { BaseAddress = Base };

        private static async Task<JsonDocument> JSON(HttpResponseMessage Response)
            => JsonDocument.Parse(await Response.Content.ReadAsStringAsync());

        private static async Task<HttpResponseMessage> Share(HttpClient Client, String Path, String? Expires = null, String? Password = null)
            => await Client.PostAsync("api/v1/shares",
                                      new StringContent(JsonSerializer.Serialize(new { path = Path, expires = Expires, password = Password }), Encoding.UTF8, "application/json"));

        /// <summary>
        /// A share made by alice: its id and token.
        /// </summary>
        private async Task<(String Id, String Token)> AliceShares(String Path, String? Expires = null, String? Password = null)
        {

            using var client    = Alice();
            using var response  = await Share(client, Path, Expires, Password);

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created), await response.Content.ReadAsStringAsync());

            using var json = await JSON(response);

            return (json.RootElement.GetProperty("id").   GetString()!,
                    json.RootElement.GetProperty("token").GetString()!);

        }

        private static async Task<(HttpStatusCode Status, String Error, String Message)> Answer(HttpResponseMessage Response)
        {
            using var json = await JSON(Response);
            return (Response.StatusCode,
                    json.RootElement.GetProperty("error").  GetString()!,
                    json.RootElement.GetProperty("message").GetString()!);
        }

        #endregion


        [Test]
        public async Task AFile_IsShared_AndDownloaded_WithoutALogin()
        {

            using (var alice = Alice())
                (await alice.PutAsync("api/v1/files/home/report.txt", new StringContent("the report"))).Dispose();

            using var client    = Alice();
            using var response  = await Share(client, "/home/report.txt");

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created));

            using var made  = await JSON(response);
            var token       = made.RootElement.GetProperty("token").GetString()!;

            Assert.That(made.RootElement.GetProperty("link").    GetString(), Is.EqualTo($"/s/{token}"));
            Assert.That(made.RootElement.GetProperty("path").    GetString(), Is.EqualTo("/home/report.txt"));
            Assert.That(made.RootElement.GetProperty("password").GetBoolean(), Is.False);

            using var visitor = Visitor();

            using (var info = await visitor.GetAsync($"api/v1/shared/{token}"))
            {
                Assert.That(info.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                using var json = await JSON(info);
                Assert.That(json.RootElement.GetProperty("locked").GetBoolean(), Is.False);
                var entry = json.RootElement.GetProperty("entry");
                Assert.That(entry.GetProperty("name").GetString(), Is.EqualTo("report.txt"));
                Assert.That(entry.GetProperty("path").GetString(), Is.EqualTo("/"));
                Assert.That(entry.GetProperty("type").GetString(), Is.EqualTo("file"));
                Assert.That(entry.GetProperty("size").GetInt64(),  Is.EqualTo(10));
                Assert.That(entry.TryGetProperty("canWrite", out _), Is.False);
            }

            using (var download = await visitor.GetAsync($"api/v1/shared/{token}/files"))
            {
                Assert.That(download.StatusCode,                                    Is.EqualTo(HttpStatusCode.OK));
                Assert.That(await download.Content.ReadAsStringAsync(),             Is.EqualTo("the report"));
                Assert.That(download.Content.Headers.ContentDisposition?.FileName,  Does.Contain("report.txt"));
                Assert.That(download.Headers.ETag,                                  Is.Not.Null);
            }

            var range = new HttpRequestMessage(HttpMethod.Get, $"api/v1/shared/{token}/files");
            range.Headers.Range = new RangeHeaderValue(4, 9);

            using (var partial = await visitor.SendAsync(range))
            {
                Assert.That(partial.StatusCode,                         Is.EqualTo(HttpStatusCode.PartialContent));
                Assert.That(await partial.Content.ReadAsStringAsync(),  Is.EqualTo("report"));
            }

            using (var below = await visitor.GetAsync($"api/v1/shared/{token}/files/x"))
                Assert.That(below.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "below a file there is nothing");

        }

        [Test]
        public async Task AFolder_IsShared_WithWhatIsBelowIt_AndNothingElse()
        {

            var (_, token) = await AliceShares("/photos/album");

            using var visitor = Visitor();

            using (var list = await visitor.GetAsync($"api/v1/shared/{token}/list"))
            {
                Assert.That(list.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                using var json = await JSON(list);
                Assert.That(json.RootElement.GetProperty("path").GetString(), Is.EqualTo("/"));
                Assert.That(json.RootElement.GetProperty("entries").EnumerateArray().Select(entry => entry.GetProperty("path").GetString()),
                            Is.EqualTo(new[] { "/one.txt", "/sub" }));
            }

            using (var sub = await visitor.GetAsync($"api/v1/shared/{token}/list/sub"))
            {
                using var json = await JSON(sub);
                Assert.That(json.RootElement.GetProperty("entries")[0].GetProperty("path").GetString(), Is.EqualTo("/sub/two.txt"));
            }

            Assert.That(await visitor.GetStringAsync($"api/v1/shared/{token}/files/sub/two.txt"), Is.EqualTo("two"));

            using (var directory = await visitor.GetAsync($"api/v1/shared/{token}/files/sub"))
                Assert.That(await Answer(directory), Is.EqualTo((HttpStatusCode.Conflict, "IsADirectory", "'/sub' is a directory: list it.")));

            using (var nothing = await visitor.GetAsync($"api/v1/shared/{token}/files/no-such.txt"))
                Assert.That(await Answer(nothing), Is.EqualTo((HttpStatusCode.NotFound, "NotFound", "There is nothing at '/no-such.txt'.")),
                            "in the link's paths - nothing of /photos/album");

            foreach (var escape in new[] { "..", "%2E%2E", "sub/../..", "..%2Foutside.txt" })
                using (var outside = await visitor.GetAsync($"api/v1/shared/{token}/files/{escape}/outside.txt"))
                    Assert.That(outside.StatusCode, Is.Not.EqualTo(HttpStatusCode.OK), escape);

        }

        /// <summary>
        /// A name such as "copy%20of.txt" behind a link - and one that would be a
        /// way out, were it decoded twice, is a name that is not there.
        /// </summary>
        [Test]
        public async Task ANameWithAPercentTriplet_BehindALink_IsANameLikeAnyOther()
        {

            File.WriteAllText(Path.Combine(root, "photos", "album", "copy%20of.txt"), "copy");

            var (_, token)    = await AliceShares("/photos/album");
            using var visitor = Visitor();

            Assert.That(await visitor.GetStringAsync($"api/v1/shared/{token}/files/copy%2520of.txt"), Is.EqualTo("copy"));

            using (var page = await visitor.GetAsync($"s/{token}/copy%2520of.txt"))
                Assert.That(page.StatusCode, Is.EqualTo(HttpStatusCode.OK), "a reload of the page");

            foreach (var escape in new[] { "%252E%252E", "..%252F", "%252E%252E%252F%252E%252E", "%25252E%25252E" })
                using (var outside = await visitor.GetAsync($"api/v1/shared/{token}/files/{escape}/outside.txt"))
                    Assert.That((await Answer(outside)).Status, Is.EqualTo(HttpStatusCode.NotFound), escape);

        }

        [Test]
        public async Task OnlyWhoMayChangeIt_MayShareIt()
        {

            using var bob = Bob();

            using (var readOnly = await Share(bob, "/photos/album"))
                Assert.That(await Answer(readOnly), Is.EqualTo((HttpStatusCode.Forbidden, "AccessDenied", "You may read '/photos/album', and not share it.")));

            using (var mimirsOwn = await Share(bob, "/"))
                Assert.That((await Answer(mimirsOwn)).Status, Is.EqualTo(HttpStatusCode.Forbidden));

            using (var nothing = await Share(bob, "/home/no-such.txt"))
                Assert.That((await Answer(nothing)).Status, Is.EqualTo(HttpStatusCode.NotFound));

            using (var past = await Share(bob, "/home", Expires: clock.Now.AddMinutes(-1).ToString("o")))
                Assert.That((await Answer(past)).Status, Is.EqualTo(HttpStatusCode.BadRequest));

            using var visitor = Visitor();

            using (var noLogin = await Share(visitor, "/home"))
                Assert.That(noLogin.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        }

        [Test]
        public async Task ALinkWithAPassword_OpensWithIt_InThisBrowser()
        {

            var (_, token) = await AliceShares("/photos/album", Password: "the-share-password");

            var cookies = new CookieContainer();
            using var handler = new HttpClientHandler { CookieContainer = cookies };
            using var visitor = new HttpClient(handler) { BaseAddress = Base };

            using (var info = await visitor.GetAsync($"api/v1/shared/{token}"))
            {
                using var json = await JSON(info);
                Assert.That(json.RootElement.GetProperty("locked").GetBoolean(),  Is.True);
                Assert.That(json.RootElement.TryGetProperty("entry", out _),       Is.False, "nothing about it before the password");
            }

            using (var locked = await visitor.GetAsync($"api/v1/shared/{token}/list"))
            {
                Assert.That((await Answer(locked)).Error,                         Is.EqualTo("PasswordRequired"));
                Assert.That(locked.StatusCode,                                    Is.EqualTo(HttpStatusCode.Unauthorized));
                Assert.That(locked.Headers.WwwAuthenticate.Single().Scheme,       Is.EqualTo("MimirShare"));
            }

            using (var wrong = await visitor.PostAsync($"api/v1/shared/{token}/unlock", new StringContent("{\"password\":\"nope\"}", Encoding.UTF8, "application/json")))
                Assert.That(wrong.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

            using (var right = await visitor.PostAsync($"api/v1/shared/{token}/unlock", new StringContent("{\"password\":\"the-share-password\"}", Encoding.UTF8, "application/json")))
                Assert.That(right.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

            using (var open = await visitor.GetAsync($"api/v1/shared/{token}/list"))
                Assert.That(open.StatusCode, Is.EqualTo(HttpStatusCode.OK));

            Assert.That(await visitor.GetStringAsync($"api/v1/shared/{token}/files/one.txt"), Is.EqualTo("one"));

            using (var other = Visitor())
            using (var elsewhere = await other.GetAsync($"api/v1/shared/{token}/files/one.txt"))
                Assert.That(elsewhere.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "another browser has no cookie");

            clock.Now = clock.Now.AddHours(13);

            using (var later = await visitor.GetAsync($"api/v1/shared/{token}/list"))
                Assert.That(later.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "the cookie lasts as long as an unused session");

        }

        [Test]
        public async Task ALink_StopsWorking_WhenItExpires_IsTakenBack_OrItsLoginIsGone()
        {

            var (_, expiring)   = await AliceShares("/photos/album", Expires: clock.Now.AddDays(1).ToString("o"));
            var (id, revoked)   = await AliceShares("/photos/album");
            var (_, orphaned)   = await AliceShares("/photos/album/one.txt");

            using var visitor = Visitor();

            async Task<(HttpStatusCode, String)> Info(String Token)
            {
                using var response = await visitor.GetAsync($"api/v1/shared/{Token}");
                if (response.StatusCode == HttpStatusCode.OK)
                    return (response.StatusCode, "");
                using var json = await JSON(response);
                return (response.StatusCode, json.RootElement.GetProperty("error").GetString()!);
            }

            Assert.That(await Info(expiring), Is.EqualTo((HttpStatusCode.OK, "")));

            clock.Now = clock.Now.AddDays(1);

            Assert.That(await Info(expiring), Is.EqualTo((HttpStatusCode.NotFound, "NoSuchShare")));

            using (var bob = Bob())
            using (var notBobs = await bob.DeleteAsync($"api/v1/shares/{id}"))
                Assert.That(notBobs.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

            using (var alice = Alice())
            using (var taken = await alice.DeleteAsync($"api/v1/shares/{id}"))
                Assert.That(taken.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

            Assert.That(await Info(revoked),  Is.EqualTo((HttpStatusCode.NotFound, "NoSuchShare")));

            File.Delete(Path.Combine(root, "photos", "album", "one.txt"));

            Assert.That(await Info(orphaned), Is.EqualTo((HttpStatusCode.NotFound, "NoSuchShare")), "the file is gone");

            var (_, aliceGone) = await AliceShares("/photos/album");

            accounts.SetGroups("alice", []);

            Assert.That(await Info(aliceGone), Is.EqualTo((HttpStatusCode.NotFound, "NoSuchShare")), "alice may only read it now - and sharing reads through her");

            accounts.Remove("alice");

            Assert.That(await Info("no-such-token"), Is.EqualTo((HttpStatusCode.NotFound, "NoSuchShare")));

        }

        [Test]
        public async Task TheLoginsLinks_AreListed_WithoutTheirTokens()
        {

            var (id, _) = await AliceShares("/photos/album", Expires: clock.Now.AddDays(7).ToString("o"), Password: "pw");

            using var alice     = Alice();
            using var response  = await alice.GetAsync("api/v1/shares");
            using var json      = await JSON(response);

            var shares = json.RootElement.GetProperty("shares").EnumerateArray().ToArray();

            Assert.That(shares,                                         Has.Length.EqualTo(1));
            Assert.That(shares[0].GetProperty("id").GetString(),        Is.EqualTo(id));
            Assert.That(shares[0].GetProperty("path").GetString(),      Is.EqualTo("/photos/album"));
            Assert.That(shares[0].GetProperty("password").GetBoolean(), Is.True);
            Assert.That(shares[0].GetProperty("expires").GetString(),   Is.Not.Null);
            Assert.That(shares[0].TryGetProperty("token", out _),       Is.False);

            using var bob           = Bob();
            using var bobsResponse  = await bob.GetAsync("api/v1/shares");
            using var bobsJSON      = await JSON(bobsResponse);

            Assert.That(bobsJSON.RootElement.GetProperty("shares").GetArrayLength(), Is.EqualTo(0));

        }

    }

}
