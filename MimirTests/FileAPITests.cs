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
    /// A clock that stands still until it is moved.
    /// </summary>
    public sealed class TestClock : TimeProvider
    {

        public DateTimeOffset Now { get; set; } = new (2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
            => Now;

    }


    /// <summary>
    /// The HTTP API over HTTP, on directories on disk: signing in, listing,
    /// downloading with ranges and preconditions, uploading, and who may do
    /// what.
    /// </summary>
    /// <remarks>
    /// alice is in @family, bob is not. /photos is @family rw and * r,
    /// /private is alice r.
    /// </remarks>
    [TestFixture]
    public class FileAPITests
    {

        #region Set-up

        private String       root      = null!;
        private Accounts     accounts  = null!;
        private TestClock    clock     = null!;
        private MimirServer  server    = null!;

        private Uri Base
            => new ($"http://localhost:{server.Port}/");

        [SetUp]
        public async Task Start()
        {

            root      = Path.Combine(Path.GetTempPath(), "mimir-api-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "photos"));
            Directory.CreateDirectory(Path.Combine(root, "private"));

            accounts  = new Accounts(null);
            accounts.Add("alice", "alices-password", [ "family" ]);
            accounts.Add("bob",   "bobs-password");

            var mounts = new MountTable(null);
            mounts.Add(VirtualPath.Parse("/photos"),   Path.Combine(root, "photos"),   null, [ new MountGrant("@family", Access.Write), new MountGrant("*", Access.Read) ]);
            mounts.Add(VirtualPath.Parse("/private"),  Path.Combine(root, "private"),  null, [ new MountGrant("alice",   Access.Read) ]);

            clock     = new TestClock();

            server    = await MimirServer.Start(new MimirServerOptions {
                                                    FileSystem     = new VirtualFileSystem(accounts,
                                                                                           mounts,
                                                                                           login => new LocalStorage(Path.Combine(root, "homes", login), CreateRoot: true),
                                                                                           mount => new LocalStorage(mount.Directory)),
                                                    ListenAddress  = IPvXAddress.Localhost,
                                                    Port           = 0,
                                                    Clock          = clock
                                                });

        }

        [TearDown]
        public async Task Stop()
        {

            await server.DisposeAsync();

            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);

        }

        private HttpClient Basic(String Login, String Password)
        {

            var client = new HttpClient { BaseAddress = Base };

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Login}:{Password}")));

            return client;

        }

        private HttpClient Alice()  => Basic("alice", "alices-password");
        private HttpClient Bob()    => Basic("bob",   "bobs-password");

        private static String Files(String VirtualPath)
            => "api/v1/files" + Encode(VirtualPath);

        private static String List(String VirtualPath)
            => "api/v1/list" + Encode(VirtualPath);

        private static String Encode(String VirtualPath)
            => String.Concat(VirtualPath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(segment => "/" + Uri.EscapeDataString(segment)));

        private static async Task<JsonDocument> JSON(HttpResponseMessage Response)
            => JsonDocument.Parse(await Response.Content.ReadAsStringAsync());

        private static async Task<HttpResponseMessage> Put(HttpClient Client, String Path, Byte[] Content, Action<HttpRequestMessage>? Decorate = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Put, Files(Path)) { Content = new ByteArrayContent(Content) };
            Decorate?.Invoke(request);
            return await Client.SendAsync(request);
        }

        private static Byte[] Numbers(Int32 Length)
            => [ .. Enumerable.Range(0, Length).Select(i => (Byte) (i % 251)) ];

        #endregion


        #region Signing in

        [Test]
        public async Task WithoutLogin_IsUnauthorized_AndOnlyNonBrowsersAreChallengedForBasic()
        {

            using var client  = new HttpClient { BaseAddress = Base };

            using var plain   = await client.GetAsync(List("/"));

            Assert.That(plain.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(plain.Headers.WwwAuthenticate.Single().Scheme, Is.EqualTo("Basic"));

            var request = new HttpRequestMessage(HttpMethod.Get, List("/"));
            request.Headers.Add("Sec-Fetch-Site", "same-origin");

            using var browser = await client.SendAsync(request);

            Assert.That(browser.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(browser.Headers.WwwAuthenticate.Single().Scheme, Is.EqualTo("MimirSession"), "RFC 9110 wants a challenge - one no browser has a dialog for");

        }

        [Test]
        public async Task Session_SignIn_Use_SignOut()
        {

            var cookies = new CookieContainer();
            using var handler = new HttpClientHandler { CookieContainer = cookies };
            using var client  = new HttpClient(handler) { BaseAddress = Base };

            using (var wrong = await client.PostAsync("api/v1/session", new StringContent("{\"login\":\"alice\",\"password\":\"nope\"}", Encoding.UTF8, "application/json")))
            {
                Assert.That(wrong.StatusCode,               Is.EqualTo(HttpStatusCode.Unauthorized));
                Assert.That(wrong.Headers.WwwAuthenticate,  Is.Not.Empty);
            }

            using (var right = await client.PostAsync("api/v1/session", new StringContent("{\"login\":\"alice\",\"password\":\"alices-password\"}", Encoding.UTF8, "application/json")))
            {

                Assert.That(right.StatusCode, Is.EqualTo(HttpStatusCode.OK));

                var setCookie = right.Headers.GetValues("Set-Cookie").Single();

                Assert.That(setCookie, Does.StartWith("mimir-session="));
                Assert.That(setCookie, Does.Contain("HttpOnly").IgnoreCase);
                Assert.That(setCookie, Does.Contain("SameSite=Strict").IgnoreCase);

                using var json = await JSON(right);
                Assert.That(json.RootElement.GetProperty("login").GetString(), Is.EqualTo("alice"));

            }

            using (var session = await client.GetAsync("api/v1/session"))
            {
                using var json = await JSON(session);
                Assert.That(json.RootElement.GetProperty("via").GetString(), Is.EqualTo("session"));
            }

            using (var list = await client.GetAsync(List("/")))
                Assert.That(list.StatusCode, Is.EqualTo(HttpStatusCode.OK));

            Assert.That(server.Sessions.All.Select(session => session.Login), Is.EqualTo(new[] { "alice" }));

            using (var signOut = await client.DeleteAsync("api/v1/session"))
                Assert.That(signOut.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

            using (var after = await client.GetAsync("api/v1/session"))
                Assert.That(after.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

            Assert.That(server.Sessions.All, Is.Empty);

        }

        [Test]
        public async Task Sessions_End_WithANewPassword_AndWhenIdle()
        {

            var cookies = new CookieContainer();
            using var handler = new HttpClientHandler { CookieContainer = cookies };
            using var client  = new HttpClient(handler) { BaseAddress = Base };

            async Task SignIn()
            {
                using var response = await client.PostAsync("api/v1/session", new StringContent("{\"login\":\"alice\",\"password\":\"alices-password\"}", Encoding.UTF8, "application/json"));
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }

            async Task<HttpStatusCode> Who()
            {
                using var response = await client.GetAsync("api/v1/session");
                return response.StatusCode;
            }

            await SignIn();
            clock.Now += TimeSpan.FromHours(11);
            Assert.That(await Who(), Is.EqualTo(HttpStatusCode.OK));

            clock.Now += TimeSpan.FromHours(13);
            Assert.That(await Who(), Is.EqualTo(HttpStatusCode.Unauthorized));

            await SignIn();
            accounts.SetPassword("alice", "alices-password");
            Assert.That(await Who(), Is.EqualTo(HttpStatusCode.Unauthorized), "the same password, hashed anew, is a new password");

        }

        [Test]
        public async Task WrongPasswords_AreThrottled()
        {

            using var client = Basic("alice", "wrong");

            for (var i = 0; i < LoginThrottle.FreeAttempts; i++)
            {
                using var wrong = await client.GetAsync(List("/"));
                Assert.That(wrong.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), $"attempt {i + 1}");
            }

            using (var blocked = await client.GetAsync(List("/")))
            {
                Assert.That(blocked.StatusCode,               Is.EqualTo((HttpStatusCode) 429));
                Assert.That(blocked.Headers.RetryAfter?.Delta, Is.Not.Null);
            }

            using (var rightButBlocked = await Alice().GetAsync(List("/")))
                Assert.That(rightButBlocked.StatusCode, Is.EqualTo((HttpStatusCode) 429));

            clock.Now += TimeSpan.FromSeconds(2);

            using (var right = await Alice().GetAsync(List("/")))
                Assert.That(right.StatusCode, Is.EqualTo(HttpStatusCode.OK));

            // A right password clears nothing - or a login of one's own would
            // clear the count between two guesses at another's: the next wrong
            // one counts on, and the one after it waits.
            using (var wrongAgain = await client.GetAsync(List("/")))
                Assert.That(wrongAgain.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

            using (var blockedAgain = await client.GetAsync(List("/")))
                Assert.That(blockedAgain.StatusCode, Is.EqualTo((HttpStatusCode) 429));

        }

        [Test]
        public async Task ChangesFromOtherSites_AreRefused()
        {

            using var client = Alice();

            using (var crossSite = await Put(client, "/home/a.txt", [ 1 ], request => request.Headers.Add("Sec-Fetch-Site", "cross-site")))
                Assert.That(crossSite.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

            using (var foreignOrigin = await Put(client, "/home/a.txt", [ 1 ], request => request.Headers.Add("Origin", "https://evil.example")))
                Assert.That(foreignOrigin.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

            using (var ownOrigin = await Put(client, "/home/a.txt", [ 1 ], request => { request.Headers.Add("Origin", $"http://localhost:{server.Port}"); request.Headers.Add("Sec-Fetch-Site", "same-origin"); }))
                Assert.That(ownOrigin.StatusCode, Is.EqualTo(HttpStatusCode.Created));

            using (var crossSiteSignIn = new HttpClient { BaseAddress = Base })
            {
                var request = new HttpRequestMessage(HttpMethod.Post, "api/v1/session") { Content = new StringContent("{\"login\":\"alice\",\"password\":\"alices-password\"}", Encoding.UTF8, "application/json") };
                request.Headers.Add("Sec-Fetch-Site", "cross-site");
                using var response = await crossSiteSignIn.SendAsync(request);
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            }

        }

        #endregion

        #region Listing

        [Test]
        public async Task List_ShowsWhatTheLoginSees()
        {

            using var alice = await Alice().GetAsync(List("/"));
            using var json  = await JSON(alice);

            var entries = json.RootElement.GetProperty("entries").EnumerateArray().ToArray();

            Assert.That(entries.Select(entry => entry.GetProperty("name").GetString()),  Is.EqualTo(new[] { "home", "photos", "private" }));
            Assert.That(entries.Select(entry => entry.GetProperty("type").GetString()),  Is.EqualTo(new[] { "home", "mount", "mount" }));
            Assert.That(json.RootElement.GetProperty("entry").GetProperty("type").GetString(), Is.EqualTo("virtual"));

            using var bob   = await Bob().GetAsync(List("/private"));

            Assert.That(bob.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        }

        [Test]
        public async Task Names_TravelAsTheyAre()
        {

            using var client = Alice();

            foreach (var name in new[] { "a+b c.txt", "100%.txt", "Ünïcödé ñ.md", "#hash.txt", "semi;colon=.txt" })
                using (var put = await Put(client, "/home/" + name, Encoding.UTF8.GetBytes(name)))
                    Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.Created), name);

            using var list = await client.GetAsync(List("/home"));
            using var json = await JSON(list);

            Assert.That(json.RootElement.GetProperty("entries").EnumerateArray().Select(entry => entry.GetProperty("name").GetString()),
                        Is.EquivalentTo(new[] { "a+b c.txt", "100%.txt", "Ünïcödé ñ.md", "#hash.txt", "semi;colon=.txt" }));

            Assert.That(await client.GetStringAsync(Files("/home/a+b c.txt")), Is.EqualTo("a+b c.txt"));

            using var slash = await client.GetAsync("api/v1/files/home/a%2Fb.txt");
            Assert.That(slash.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

            using var dots  = await client.GetAsync("api/v1/files/home/%2E%2E/%2E%2E/etc/passwd");
            Assert.That(dots.StatusCode, Is.AnyOf(HttpStatusCode.BadRequest, HttpStatusCode.NotFound));

        }

        /// <summary>
        /// A browser that saves "copy of.txt" may call it "copy%20of.txt": a name
        /// like any other, sent as "copy%2520of.txt" - in the API, and for the
        /// page that shows a directory of that name.
        /// </summary>
        [TestCase("copy%20of.txt",       TestName = "{m}(%20)")]
        [TestCase("50%AB.pdf",           TestName = "{m}(% and two hex digits)")]
        [TestCase("a%2Fb.txt",           TestName = "{m}(what would be a slash, decoded twice)")]
        [TestCase("%2e%2e",              TestName = "{m}(what would be '..', decoded twice)")]
        [TestCase("%252e%252E%5c.txt",   TestName = "{m}(encoded over and over)")]
        public async Task ANameWithAPercentTriplet_IsANameLikeAnyOther(String Name)
        {

            using var client = Alice();

            using (var put = await Put(client, "/home/" + Name, Encoding.UTF8.GetBytes(Name)))
                Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.Created), await put.Content.ReadAsStringAsync());

            Assert.That(Directory.GetFileSystemEntries(Path.Combine(root, "homes", "alice")).Select(Path.GetFileName), Is.EqualTo(new[] { Name }), "on the disk, and nothing beside it");

            using (var list = await JSON(await client.GetAsync(List("/home"))))
                Assert.That(list.RootElement.GetProperty("entries").EnumerateArray().Select(entry => entry.GetProperty("name").GetString()), Is.EqualTo(new[] { Name }));

            Assert.That(await client.GetStringAsync(Files("/home/" + Name)), Is.EqualTo(Name));

            using (var delete = await client.DeleteAsync(Files("/home/" + Name)))
                Assert.That(delete.IsSuccessStatusCode, Is.True, delete.StatusCode.ToString());

            // A directory of that name, a file in it, and the page that shows it.
            using (var folder = await client.PostAsync("api/v1/folders" + Encode("/home/" + Name), null))
                Assert.That(folder.StatusCode, Is.EqualTo(HttpStatusCode.Created));

            using (var put = await Put(client, $"/home/{Name}/in it.txt", "x"u8.ToArray()))
                Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.Created));

            Assert.That(File.Exists(Path.Combine(root, "homes", "alice", Name, "in it.txt")), Is.True);

            using (var page = await client.GetAsync("files" + Encode("/home/" + Name)))
            {
                Assert.That(page.StatusCode,                             Is.EqualTo(HttpStatusCode.OK), "a reload of the page");
                Assert.That(page.Content.Headers.ContentType?.MediaType, Is.EqualTo("text/html"));
            }

            // Elsewhere there are no such names, and Hermod refuses them as before.
            using (var other = await client.GetAsync("assets/" + Uri.EscapeDataString(Name)))
                Assert.That(other.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        }

        #endregion

        #region Downloading

        [Test]
        public async Task Download_HasValidators_AndAnswersConditionalRequests()
        {

            using var client = Alice();

            using (var put = await Put(client, "/home/data.bin", Numbers(1000)))
                Assert.That(put.Headers.ETag, Is.Not.Null);

            using var full = await client.GetAsync(Files("/home/data.bin"));

            Assert.That(full.StatusCode,                                Is.EqualTo(HttpStatusCode.OK));
            Assert.That(await full.Content.ReadAsByteArrayAsync(),      Is.EqualTo(Numbers(1000)));
            Assert.That(full.Content.Headers.ContentLength,             Is.EqualTo(1000));
            Assert.That(full.Headers.AcceptRanges,                      Does.Contain("bytes"));
            Assert.That(full.Content.Headers.ContentDisposition?.DispositionType, Is.EqualTo("attachment"));
            Assert.That(full.Headers.GetValues("Content-Security-Policy").Single(), Does.StartWith("sandbox"));

            var etag = full.Headers.ETag!;

            var conditional = new HttpRequestMessage(HttpMethod.Get, Files("/home/data.bin"));
            conditional.Headers.IfNoneMatch.Add(etag);

            using (var notModified = await client.SendAsync(conditional))
                Assert.That(notModified.StatusCode, Is.EqualTo(HttpStatusCode.NotModified));

            var ifMatch = new HttpRequestMessage(HttpMethod.Get, Files("/home/data.bin"));
            ifMatch.Headers.IfMatch.Add(new EntityTagHeaderValue("\"other\""));

            using (var failed = await client.SendAsync(ifMatch))
                Assert.That(failed.StatusCode, Is.EqualTo(HttpStatusCode.PreconditionFailed));

            using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, Files("/home/data.bin")));

            Assert.That(head.StatusCode,                     Is.EqualTo(HttpStatusCode.OK));
            Assert.That(head.Content.Headers.ContentLength,  Is.EqualTo(1000));

        }

        [TestCase("bytes=10-19",   10,  10)]
        [TestCase("bytes=990-",    990, 10)]
        [TestCase("bytes=-5",      995, 5)]
        [TestCase("bytes=0-",      0,   1000)]
        [TestCase("bytes=995-5000", 995, 5)]
        public async Task Download_OneRange(String Range, Int32 Start, Int32 Count)
        {

            using var client = Alice();
            (await Put(client, "/home/data.bin", Numbers(1000))).Dispose();

            var request = new HttpRequestMessage(HttpMethod.Get, Files("/home/data.bin"));
            request.Headers.TryAddWithoutValidation("Range", Range);

            using var response = await client.SendAsync(request);

            Assert.That(response.StatusCode,                           Is.EqualTo(HttpStatusCode.PartialContent));
            Assert.That(response.Content.Headers.ContentRange?.ToString(), Is.EqualTo($"bytes {Start}-{Start + Count - 1}/1000"));
            Assert.That(await response.Content.ReadAsByteArrayAsync(), Is.EqualTo(Numbers(1000).Skip(Start).Take(Count).ToArray()));

        }

        [Test]
        public async Task Download_RangesItDoesNotAnswer()
        {

            using var client = Alice();
            (await Put(client, "/home/data.bin", Numbers(1000))).Dispose();

            async Task<HttpResponseMessage> Get(String Range, String? IfRange = null)
            {
                var request = new HttpRequestMessage(HttpMethod.Get, Files("/home/data.bin"));
                request.Headers.TryAddWithoutValidation("Range", Range);
                if (IfRange is not null)
                    request.Headers.TryAddWithoutValidation("If-Range", IfRange);
                return await client.SendAsync(request);
            }

            using (var outside = await Get("bytes=1000-"))
            {
                Assert.That(outside.StatusCode,                          Is.EqualTo(HttpStatusCode.RequestedRangeNotSatisfiable));
                Assert.That(outside.Content.Headers.ContentRange?.ToString(), Is.EqualTo("bytes */1000"));
            }

            using (var several = await Get("bytes=0-1,5-6"))
                Assert.That(several.StatusCode, Is.EqualTo(HttpStatusCode.OK));

            using (var nonsense = await Get("pages=1-2"))
                Assert.That(nonsense.StatusCode, Is.EqualTo(HttpStatusCode.OK));

            using (var changed = await Get("bytes=0-9", "\"an-older-version\""))
            {
                Assert.That(changed.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(changed.Content.Headers.ContentLength, Is.EqualTo(1000));
            }

        }

        [Test]
        public async Task AFileBeingDownloaded_CanBeReplaced_OverHTTP_AndWebDAV()
        {

            using var alice   = Alice();
            var       before  = new Byte[40_000_000];
            new Random(1).NextBytes(before);

            File.WriteAllBytes(Path.Combine(root, "photos", "film.bin"), before);

            // More than all buffers on the way hold: the server is still reading.
            using var download  = await alice.GetAsync(Files("/photos/film.bin"), HttpCompletionOption.ResponseHeadersRead);
            await using var content = await download.Content.ReadAsStreamAsync();
            var       begun     = new Byte[1000];
            await content.ReadExactlyAsync(begun);

            using var put       = await Put(alice, "/photos/film.bin", "over HTTP"u8.ToArray());
            Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.OK), await put.Content.ReadAsStringAsync());

            using var second    = await alice.GetAsync(Files("/photos/film.bin"));
            Assert.That(await second.Content.ReadAsStringAsync(), Is.EqualTo("over HTTP"));

            File.WriteAllBytes(Path.Combine(root, "photos", "other.bin"), before);

            using var another   = await alice.GetAsync(Files("/photos/other.bin"), HttpCompletionOption.ResponseHeadersRead);
            await (await another.Content.ReadAsStreamAsync()).ReadExactlyAsync(new Byte[1000]);

            using var davPut    = await alice.PutAsync("dav/photos/other.bin", new ByteArrayContent("over WebDAV"u8.ToArray()));
            Assert.That((Int32) davPut.StatusCode, Is.EqualTo(204).Or.EqualTo(200), await davPut.Content.ReadAsStringAsync());
            Assert.That(File.ReadAllText(Path.Combine(root, "photos", "other.bin")), Is.EqualTo("over WebDAV"));

            // The first download ends with the file it began with.
            var rest = new MemoryStream();
            await content.CopyToAsync(rest);
            Assert.That(begun.Concat(rest.ToArray()).SequenceEqual(before), Is.True);

        }

        [Test]
        public async Task Download_ClosesTheFile()
        {

            using var client = Alice();
            (await Put(client, "/home/data.bin", Numbers(100_000))).Dispose();

            var physical = Path.Combine(root, "homes", "alice", "data.bin");

            (await client.GetByteArrayAsync(Files("/home/data.bin"))).ToString();

            var request = new HttpRequestMessage(HttpMethod.Get, Files("/home/data.bin"));
            request.Headers.TryAddWithoutValidation("Range", "bytes=100-199");
            (await (await client.SendAsync(request)).Content.ReadAsByteArrayAsync()).ToString();

            // Nobody else may have it open, not even for reading.
            Assert.That(() => new FileStream(physical, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose(), Throws.Nothing);

        }

        [Test]
        public async Task Download_ShowsWhatIsSafeToShow()
        {

            using var client = Alice();
            (await Put(client, "/home/picture.png", [ 0x89, 0x50, 0x4E, 0x47 ])).Dispose();
            (await Put(client, "/home/page.html",   Encoding.UTF8.GetBytes("<script>alert(1)</script>"))).Dispose();

            using var picture = await client.GetAsync(Files("/home/picture.png"));
            Assert.That(picture.Content.Headers.ContentType?.MediaType,                Is.EqualTo("image/png"));
            Assert.That(picture.Content.Headers.ContentDisposition?.DispositionType,   Is.EqualTo("inline"));

            using var forced  = await client.GetAsync(Files("/home/picture.png") + "?download");
            Assert.That(forced.Content.Headers.ContentDisposition?.DispositionType,    Is.EqualTo("attachment"));

            using var page    = await client.GetAsync(Files("/home/page.html"));
            Assert.That(page.Content.Headers.ContentDisposition?.DispositionType,      Is.EqualTo("attachment"));

        }

        [Test]
        public async Task Download_OfWhatIsNoFile()
        {

            using var client = Alice();

            using (var directory = await client.GetAsync(Files("/home")))
                Assert.That(directory.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));

            using (var missing = await client.GetAsync(Files("/home/nothing.txt")))
            {
                Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
                using var json = await JSON(missing);
                Assert.That(json.RootElement.GetProperty("error").GetString(), Is.EqualTo("NotFound"));
            }

        }

        #endregion

        #region Uploading

        [Test]
        public async Task Upload_Creates_Replaces_AndHonoursPreconditions()
        {

            using var client = Alice();

            using (var created = await Put(client, "/home/a.txt", Encoding.UTF8.GetBytes("one")))
            {
                Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.Created));
                using var json = await JSON(created);
                Assert.That(json.RootElement.GetProperty("size").GetInt64(), Is.EqualTo(3));
                Assert.That(json.RootElement.GetProperty("path").GetString(), Is.EqualTo("/home/a.txt"));
            }

            using (var onlyNew = await Put(client, "/home/a.txt", Encoding.UTF8.GetBytes("two"), request => request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any)))
                Assert.That(onlyNew.StatusCode, Is.EqualTo(HttpStatusCode.PreconditionFailed));

            using (var wrongVersion = await Put(client, "/home/a.txt", Encoding.UTF8.GetBytes("two"), request => request.Headers.IfMatch.Add(new EntityTagHeaderValue("\"older\""))))
                Assert.That(wrongVersion.StatusCode, Is.EqualTo(HttpStatusCode.PreconditionFailed));

            Assert.That(await client.GetStringAsync(Files("/home/a.txt")), Is.EqualTo("one"));

            using var current = await client.GetAsync(Files("/home/a.txt"));

            using (var rightVersion = await Put(client, "/home/a.txt", Encoding.UTF8.GetBytes("three"), request => request.Headers.IfMatch.Add(current.Headers.ETag!)))
                Assert.That(rightVersion.StatusCode, Is.EqualTo(HttpStatusCode.OK));

            Assert.That(await client.GetStringAsync(Files("/home/a.txt")), Is.EqualTo("three"));

            // If-Unmodified-Since, for clients that guard with dates: a date
            // before the file's Last-Modified is 412, the file's own date goes
            // through, and where there is no file the field is ignored.
            using var dated     = await client.GetAsync(Files("/home/a.txt"));
            var       modified  = dated.Content.Headers.LastModified!.Value;

            using (var older = await Put(client, "/home/a.txt", Encoding.UTF8.GetBytes("four"), request => request.Headers.IfUnmodifiedSince = modified.AddSeconds(-1)))
                Assert.That(older.StatusCode, Is.EqualTo(HttpStatusCode.PreconditionFailed));

            Assert.That(await client.GetStringAsync(Files("/home/a.txt")), Is.EqualTo("three"));

            using (var same = await Put(client, "/home/a.txt", Encoding.UTF8.GetBytes("four"), request => request.Headers.IfUnmodifiedSince = modified))
                Assert.That(same.StatusCode, Is.EqualTo(HttpStatusCode.OK));

            using (var none = await Put(client, "/home/dated.txt", Encoding.UTF8.GetBytes("five"), request => request.Headers.IfUnmodifiedSince = modified.AddYears(-1)))
                Assert.That(none.StatusCode, Is.EqualTo(HttpStatusCode.Created));

            using (var empty = await Put(client, "/home/empty.txt", []))
                Assert.That(empty.StatusCode, Is.EqualTo(HttpStatusCode.Created));

            Assert.That(await client.GetByteArrayAsync(Files("/home/empty.txt")), Is.Empty);

        }

        [Test]
        public async Task Upload_LargerThanHermodBuffers_IsStreamed()
        {

            using var client  = Alice();
            var content       = Numbers(20 * 1024 * 1024);

            using (var put = await Put(client, "/photos/large.bin", content))
                Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.Created));

            Assert.That(new FileInfo(Path.Combine(root, "photos", "large.bin")).Length, Is.EqualTo(content.Length));
            Assert.That(await client.GetByteArrayAsync(Files("/photos/large.bin")),    Is.EqualTo(content));

        }

        [Test]
        public async Task Upload_NeedsWriteAccess()
        {

            using (var intoReadOnly = await Put(Bob(), "/photos/b.jpg", [ 1 ]))
                Assert.That(intoReadOnly.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

            // A mount bob may not see answers as a directory that is not there.
            using (var intoInvisible = await Put(Bob(), "/private/b.txt", [ 1 ]))
            using (var intoNothing   = await Put(Bob(), "/nothing/b.txt", [ 1 ]))
            {
                Assert.That(intoInvisible.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
                Assert.That(intoNothing.StatusCode,   Is.EqualTo(intoInvisible.StatusCode));
                Assert.That(await intoNothing.Content.ReadAsStringAsync(), Is.EqualTo((await intoInvisible.Content.ReadAsStringAsync()).Replace("private", "nothing")));
            }

            using (var intoTheRoot = await Put(Alice(), "/loose.txt", [ 1 ]))
                Assert.That(intoTheRoot.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

            using (var noParent = await Put(Alice(), "/home/missing/a.txt", [ 1 ]))
                Assert.That(noParent.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));

        }

        #endregion

        #region Folders, removing, moving

        [Test]
        public async Task Folders_AreMade_AndRemoved()
        {

            using var client = Alice();

            using (var made = await client.PostAsync("api/v1/folders/home/2026", null))
                Assert.That(made.StatusCode, Is.EqualTo(HttpStatusCode.Created));

            using (var again = await client.PostAsync("api/v1/folders/home/2026", null))
                Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));

            (await Put(client, "/home/2026/a.txt", [ 1 ])).Dispose();

            using (var notEmpty = await client.DeleteAsync(Files("/home/2026")))
                Assert.That(notEmpty.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));

            using (var recursive = await client.DeleteAsync(Files("/home/2026") + "?recursive"))
                Assert.That(recursive.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

            using (var gone = await client.GetAsync(List("/home/2026")))
                Assert.That(gone.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

            using (var mountPoint = await client.DeleteAsync(Files("/photos") + "?recursive"))
                Assert.That(mountPoint.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

        }

        [Test]
        public async Task Move_WithinAMount()
        {

            using var client = Alice();
            (await Put(client, "/home/a.txt", Encoding.UTF8.GetBytes("a"))).Dispose();

            using (var moved = await client.PostAsync("api/v1/move", new StringContent("{\"from\":\"/home/a.txt\",\"to\":\"/home/b.txt\"}", Encoding.UTF8, "application/json")))
            {
                Assert.That(moved.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                using var json = await JSON(moved);
                Assert.That(json.RootElement.GetProperty("path").GetString(), Is.EqualTo("/home/b.txt"));
            }

            Assert.That(await client.GetStringAsync(Files("/home/b.txt")), Is.EqualTo("a"));

            using (var crossMount = await client.PostAsync("api/v1/move", new StringContent("{\"from\":\"/home/b.txt\",\"to\":\"/photos/b.txt\"}", Encoding.UTF8, "application/json")))
            {
                Assert.That(crossMount.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
                using var json = await JSON(crossMount);
                Assert.That(json.RootElement.GetProperty("error").GetString(), Is.EqualTo("CrossMount"));
            }

            using (var nonsense = await client.PostAsync("api/v1/move", new StringContent("{\"from\":\"/home/b.txt\"}", Encoding.UTF8, "application/json")))
                Assert.That(nonsense.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        }

        #endregion

        #region Errors

        /// <summary>
        /// A storage knows only its own paths; the message names them as the
        /// login sees them - below the mount, below /home - in the same words
        /// whether the storage or the view found it out.
        /// </summary>
        [Test]
        public async Task ErrorMessages_NameThePaths_AsTheLoginSeesThem()
        {

            using var client = Alice();

            async Task<(HttpStatusCode Status, String Error, String Message)> Answer(HttpResponseMessage Response)
            {
                using var json = await JSON(Response);
                return (Response.StatusCode,
                        json.RootElement.GetProperty("error").  GetString()!,
                        json.RootElement.GetProperty("message").GetString()!);
            }

            using (var inMount = await Put(client, "/photos/no-such/x.txt", [ 1 ]))
                Assert.That(await Answer(inMount), Is.EqualTo((HttpStatusCode.Conflict, "ParentMissing", "There is no directory '/photos/no-such' to write 'x.txt' into.")));

            using (var inHome = await Put(client, "/home/no-such/x.txt", [ 1 ]))
                Assert.That(await Answer(inHome), Is.EqualTo((HttpStatusCode.Conflict, "ParentMissing", "There is no directory '/home/no-such' to write 'x.txt' into.")));

            using (var madeUp = await Put(client, "/no-such/x.txt", [ 1 ]))
                Assert.That(await Answer(madeUp), Is.EqualTo((HttpStatusCode.Conflict, "ParentMissing", "There is no directory '/no-such' to write 'x.txt' into.")));

            using (var mkdir = await client.PostAsync("api/v1/folders/photos/no-such/inner", null))
                Assert.That((await Answer(mkdir)).Message, Is.EqualTo("There is no directory '/photos/no-such' to make 'inner' in."));

            (await client.PostAsync("api/v1/folders/photos/full", null)).Dispose();
            (await Put(client, "/photos/full/a.txt", [ 1 ])).Dispose();

            using (var notEmpty = await client.DeleteAsync(Files("/photos/full")))
                Assert.That(await Answer(notEmpty), Is.EqualTo((HttpStatusCode.Conflict, "NotEmpty", "'/photos/full' is not empty.")));

            using (var nothing = await client.GetAsync(Files("/photos/full/b.txt")))
                Assert.That(await Answer(nothing), Is.EqualTo((HttpStatusCode.NotFound, "NotFound", "There is nothing at '/photos/full/b.txt'.")));

            using (var belowAFile = await client.GetAsync(List("/photos/full/a.txt/deeper")))
                Assert.That((await Answer(belowAFile)).Message, Is.EqualTo("There is nothing at '/photos/full/a.txt/deeper'."));

        }

        /// <summary>
        /// What Hermod refuses before Mimir sees it - an encoded '/' or '\', a
        /// control character - is answered below /api in the API's JSON error,
        /// and elsewhere as Hermod answers it.
        /// </summary>
        [TestCase("a%2Fb")]
        [TestCase("a%5Cb")]
        [TestCase("a%01b")]
        public async Task RefusedPaths_BelowTheAPI_GetTheJSONError(String Name)
        {

            using var client = Alice();

            using (var api = await client.GetAsync("api/v1/files/photos/" + Name))
            {
                Assert.That(api.StatusCode,                         Is.EqualTo(HttpStatusCode.BadRequest));
                Assert.That(api.Content.Headers.ContentType?.MediaType, Is.EqualTo("application/json"));
                using var json = await JSON(api);
                Assert.That(json.RootElement.GetProperty("error").GetString(),   Is.EqualTo("InvalidPath"));
                Assert.That(json.RootElement.GetProperty("message").GetString(), Is.Not.Empty);
            }

            using (var page = await client.GetAsync("files/" + Name))
            {
                Assert.That(page.StatusCode,                             Is.EqualTo(HttpStatusCode.BadRequest));
                Assert.That(page.Content.Headers.ContentType?.MediaType, Is.Not.EqualTo("application/json"));
            }

        }

        #endregion

    }

}
