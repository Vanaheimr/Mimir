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

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir.Tests
{

    /// <summary>
    /// The sync API over HTTP: hashes, preconditions, quotas, the changes as
    /// JSON and as Server-Sent Events, and uploads in pieces.
    /// </summary>
    /// <remarks>
    /// alice is in @family, bob is not. /photos is @family rw.
    /// </remarks>
    [TestFixture]
    public class SyncAPITests
    {

        #region Set-up

        private String       root      = null!;
        private Accounts     accounts  = null!;
        private MimirServer  server    = null!;

        private Uri Base
            => new ($"http://localhost:{server.Port}/");

        [SetUp]
        public async Task Start()
        {

            root      = Path.Combine(Path.GetTempPath(), "mimir-sync-api-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "photos"));

            accounts  = new Accounts(null);
            accounts.Add("alice", "alices-password", [ "family" ]);
            accounts.Add("bob",   "bobs-password");

            var mounts = new MountTable(null);
            mounts.Add(VirtualPath.Parse("/photos"), Path.Combine(root, "photos"), null, [ new MountGrant("@family", Access.Write) ]);

            server    = await MimirServer.Start(new MimirServerOptions {
                                                    FileSystem          = new VirtualFileSystem(accounts,
                                                                                                mounts,
                                                                                                login => new LocalStorage(Path.Combine(root, "homes", login), CreateRoot: true),
                                                                                                mount => new LocalStorage(mount.Directory)),
                                                    ListenAddress       = IPvXAddress.Localhost,
                                                    Port                = 0,
                                                    MaxUploadsPerLogin  = 2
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
            var client = new HttpClient { BaseAddress = Base, Timeout = TimeSpan.FromSeconds(30) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Login}:{Password}")));
            return client;
        }

        private HttpClient Alice()  => Basic("alice", "alices-password");
        private HttpClient Bob()    => Basic("bob",   "bobs-password");

        private static String Files(String VirtualPath)
            => "api/v1/files" + String.Concat(VirtualPath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(segment => "/" + Uri.EscapeDataString(segment)));

        private static async Task<JsonElement> JSON(HttpResponseMessage Response)
            => JsonDocument.Parse(await Response.Content.ReadAsStringAsync()).RootElement;

        private static String Sha256(String Text)
            => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Text)));

        private static String ReprDigest(String Text)
            => $"sha-256=:{Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(Text)))}:";

        private static async Task<HttpResponseMessage> Put(HttpClient Client, String Path, String Content, Action<HttpRequestMessage>? Decorate = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Put, Files(Path)) { Content = new StringContent(Content) };
            Decorate?.Invoke(request);
            return await Client.SendAsync(request);
        }

        private static String? Header(HttpResponseMessage Response, String Name)
            => Response.Headers.TryGetValues(Name, out var values) ||
               Response.Content.Headers.TryGetValues(Name, out values)
                   ? values.FirstOrDefault()
                   : null;

        private static async Task<String> Cursor(HttpClient Client)
        {
            using var response = await Client.GetAsync("api/v1/changes");
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            return (await JSON(response)).GetProperty("cursor").GetString()!;
        }

        #endregion


        #region Hashes and preconditions

        [Test]
        public async Task ReprDigest_IsChecked_OnUpload_AndGiven_OnDownload()
        {

            using var alice = Alice();

            using (var wrong = await Put(alice, "/home/a.txt", "hello", request => request.Headers.Add("Repr-Digest", ReprDigest("something else"))))
            {
                Assert.That(wrong.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
                Assert.That((await JSON(wrong)).GetProperty("error").GetString(), Is.EqualTo("DigestMismatch"));
            }

            using (var head = new HttpRequestMessage(HttpMethod.Head, Files("/home/a.txt")))
            using (var missing = await alice.SendAsync(head))
                Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "nothing was written");

            using (var malformed = await Put(alice, "/home/a.txt", "hello", request => request.Headers.Add("Repr-Digest", "sha-256=:dG9vIHNob3J0:")))
                Assert.That(malformed.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

            using (var right = await Put(alice, "/home/a.txt", "hello", request => request.Headers.Add("Repr-Digest", ReprDigest("hello"))))
            {
                Assert.That(right.StatusCode,               Is.EqualTo(HttpStatusCode.Created));
                Assert.That(Header(right, "Repr-Digest"),   Is.EqualTo(ReprDigest("hello")));
            }

            using (var get = await alice.GetAsync(Files("/home/a.txt")))
                Assert.That(Header(get, "Repr-Digest"),     Is.EqualTo(ReprDigest("hello")));

            using (var list = await alice.GetAsync("api/v1/list/home"))
                Assert.That((await JSON(list)).GetProperty("entries")[0].GetProperty("sha256").GetString(), Is.EqualTo(Sha256("hello")));

            // A file put there behind Mimir's back: hashed when asked for.
            await File.WriteAllTextAsync(Path.Combine(root, "photos", "b.txt"), "on the disk");

            using (var plain = await alice.GetAsync("api/v1/list/photos"))
                Assert.That((await JSON(plain)).GetProperty("entries")[0].TryGetProperty("sha256", out _), Is.False);

            using (var hashed = await alice.GetAsync("api/v1/list/photos?hashes"))
                Assert.That((await JSON(hashed)).GetProperty("entries")[0].GetProperty("sha256").GetString(), Is.EqualTo(Sha256("on the disk")));

            await File.WriteAllTextAsync(Path.Combine(root, "photos", "c.txt"), "also on the disk");

            using (var request = new HttpRequestMessage(HttpMethod.Get, Files("/photos/c.txt")))
            {
                request.Headers.Add("Want-Repr-Digest", "sha-256=1");
                using var wanted = await alice.SendAsync(request);
                Assert.That(Header(wanted, "Repr-Digest"), Is.EqualTo(ReprDigest("also on the disk")));
            }

        }

        [Test]
        public async Task DeleteAndMove_HonourIfMatch()
        {

            using var alice = Alice();

            String etag;

            using (var put = await Put(alice, "/home/a.txt", "1"))
                etag = put.Headers.ETag!.Tag;

            using (await Put(alice, "/home/a.txt", "22")) { }

            using (var request = new HttpRequestMessage(HttpMethod.Delete, Files("/home/a.txt")))
            {
                request.Headers.TryAddWithoutValidation("If-Match", etag);
                using var stale = await alice.SendAsync(request);
                Assert.That(stale.StatusCode, Is.EqualTo(HttpStatusCode.PreconditionFailed));
            }

            using (var request = new HttpRequestMessage(HttpMethod.Post, "api/v1/move") { Content = new StringContent("""{"from":"/home/a.txt","to":"/home/b.txt"}""", Encoding.UTF8, "application/json") })
            {
                request.Headers.TryAddWithoutValidation("If-Match", etag);
                using var stale = await alice.SendAsync(request);
                Assert.That(stale.StatusCode, Is.EqualTo(HttpStatusCode.PreconditionFailed));
            }

            using (var head = await alice.SendAsync(new HttpRequestMessage(HttpMethod.Head, Files("/home/a.txt"))))
            using (var request = new HttpRequestMessage(HttpMethod.Delete, Files("/home/a.txt")))
            {
                request.Headers.TryAddWithoutValidation("If-Match", head.Headers.ETag!.Tag);
                using var current = await alice.SendAsync(request);
                Assert.That(current.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
            }

        }

        #endregion

        #region Quotas

        [Test]
        public async Task AQuota_IsShown_AndWhatDoesNotFit_IsInsufficientStorage()
        {

            accounts.SetQuota("alice", 10);

            using var alice = Alice();

            using (await Put(alice, "/home/a.txt", "123456")) { }

            using (var session = await alice.GetAsync("api/v1/session"))
            {
                var quota = (await JSON(session)).GetProperty("quota");
                Assert.That(quota.GetProperty("limit").GetInt64(), Is.EqualTo(10));
                Assert.That(quota.GetProperty("used"). GetInt64(), Is.EqualTo(6));
            }

            using (var full = await Put(alice, "/home/b.txt", "12345"))
            {
                Assert.That((Int32) full.StatusCode, Is.EqualTo(507));
                Assert.That((await JSON(full)).GetProperty("error").GetString(), Is.EqualTo("QuotaExceeded"));
            }

            using (var photos = await Put(alice, "/photos/big.txt", new String('x', 100)))
                Assert.That(photos.StatusCode, Is.EqualTo(HttpStatusCode.Created), "the quota is for /home alone");

            using var bob = Bob();
            using var bobs = await bob.GetAsync("api/v1/session");

            Assert.That((await JSON(bobs)).GetProperty("quota").GetProperty("limit").ValueKind, Is.EqualTo(JsonValueKind.Null));

        }

        #endregion

        #region Changes

        [Test]
        public async Task Changes_AreListedSinceACursor_AndWaitedFor()
        {

            using var alice  = Alice();
            using var bob    = Bob();

            var cursor = await Cursor(alice);

            using (await Put(alice, "/home/a.txt",   "a")) { }
            using (await Put(alice, "/photos/p.jpg", "p")) { }
            using (await Put(bob,   "/home/b.txt",   "b")) { }

            using (var response = await alice.GetAsync($"api/v1/changes?since={Uri.EscapeDataString(cursor)}"))
            {

                var page     = await JSON(response);
                var changes  = page.GetProperty("changes").EnumerateArray().ToArray();

                Assert.That(changes.Select(change => $"{change.GetProperty("type").GetString()} {change.GetProperty("path").GetString()}"),
                            Is.EqualTo(new[] { "created /home/a.txt", "created /photos/p.jpg" }));

                Assert.That(changes[0].GetProperty("entry").GetProperty("sha256").GetString(), Is.EqualTo(Sha256("a")));
                Assert.That(changes[0].GetProperty("login").GetString(), Is.EqualTo("alice"));
                Assert.That(page.GetProperty("more").GetBoolean(), Is.False);

                cursor = page.GetProperty("cursor").GetString()!;

            }

            // Waiting: answered by the next change alice sees.
            var waiting = alice.GetAsync($"api/v1/changes?since={Uri.EscapeDataString(cursor)}&wait=20");

            await Task.Delay(200);
            Assert.That(waiting.IsCompleted, Is.False);

            using (await Put(bob,   "/home/c.txt",   "c")) { }
            await Task.Delay(100);
            Assert.That(waiting.IsCompleted, Is.False, "not by one of bob's");

            using (await Put(alice, "/photos/q.jpg", "q")) { }

            using (var answer = await waiting.WaitAsync(TimeSpan.FromSeconds(10)))
                Assert.That((await JSON(answer)).GetProperty("changes")[0].GetProperty("path").GetString(), Is.EqualTo("/photos/q.jpg"));

            using (var nothing = await alice.GetAsync($"api/v1/changes?since={Uri.EscapeDataString(cursor)}x"))
                Assert.That(nothing.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

            using (var gone = await alice.GetAsync("api/v1/changes?since=0badc0de-1"))
            {
                Assert.That(gone.StatusCode,                     Is.EqualTo(HttpStatusCode.Gone));
                Assert.That((await JSON(gone)).GetProperty("error").GetString(), Is.EqualTo("CursorExpired"));
                Assert.That(Header(gone, "Mimir-Cursor"),       Is.EqualTo(server.FileSystem.Journal.Cursor));
            }

        }

        [Test]
        public async Task Changes_AreStreamed_AsServerSentEvents()
        {

            using var alice = Alice();

            var cursor = await Cursor(alice);

            using var request  = new HttpRequestMessage(HttpMethod.Get, "api/v1/changes/stream");
            request.Headers.Add("Last-Event-ID", cursor);

            using var response = await alice.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

            Assert.That(response.StatusCode,                        Is.EqualTo(HttpStatusCode.OK));
            Assert.That(response.Content.Headers.ContentType!.MediaType, Is.EqualTo("text/event-stream"));

            using var reader   = new StreamReader(await response.Content.ReadAsStreamAsync());

            using (await Put(alice, "/home/a.txt", "a")) { }

            var lines = new List<String>();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            while (!lines.Any(line => line.StartsWith("data: ")))
            {
                var line = await reader.ReadLineAsync(timeout.Token);
                Assert.That(line, Is.Not.Null, "the stream ended");
                if (line!.Length > 0 && !line.StartsWith(':') && !line.StartsWith("retry:"))
                    lines.Add(line);
            }

            Assert.That(lines[0], Is.EqualTo("event: changes"));
            Assert.That(lines[1], Does.StartWith("id: "));

            var data = JsonDocument.Parse(lines[2]["data: ".Length..]).RootElement;

            Assert.That(data.GetProperty("changes")[0].GetProperty("path").GetString(), Is.EqualTo("/home/a.txt"));
            Assert.That(lines[1]["id: ".Length..], Is.EqualTo(data.GetProperty("cursor").GetString()), "Last-Event-ID goes on from there");

        }

        #endregion

        #region Uploads in pieces

        private static async Task<HttpResponseMessage> Patch(HttpClient Client, String Location, Int64 Offset, String Piece, Boolean Complete)
        {
            var request = new HttpRequestMessage(HttpMethod.Patch, Location) { Content = new StringContent(Piece) };
            request.Headers.Add("Upload-Offset",   Offset.ToString());
            request.Headers.Add("Upload-Complete", Complete ? "?1" : "?0");
            return await Client.SendAsync(request);
        }

        private static async Task<String> BeginUpload(HttpClient Client, String Path, String Content, Boolean WithHash = true)
        {
            using var response = await Client.PostAsync("api/v1/uploads", new StringContent(
                                                            JsonSerializer.Serialize(new { path = Path, length = Encoding.UTF8.GetByteCount(Content), sha256 = WithHash ? Sha256(Content) : null }),
                                                            Encoding.UTF8, "application/json"));
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created), await response.Content.ReadAsStringAsync());
            return response.Headers.Location!.ToString();
        }

        [Test]
        public async Task AnUpload_GoesOn_WhereItBrokeOff()
        {

            using var alice    = Alice();

            var location       = await BeginUpload(alice, "/home/big.txt", "Hello, world!");

            using (var first = await Patch(alice, location, 0, "Hello, ", Complete: false))
            {
                Assert.That(first.StatusCode,                 Is.EqualTo(HttpStatusCode.NoContent));
                Assert.That(Header(first, "Upload-Offset"),   Is.EqualTo("7"));
            }

            using (var head = await alice.SendAsync(new HttpRequestMessage(HttpMethod.Head, location)))
            {
                Assert.That(Header(head, "Upload-Offset"),    Is.EqualTo("7"));
                Assert.That(Header(head, "Upload-Length"),    Is.EqualTo("13"));
            }

            using (var again = await Patch(alice, location, 0, "Hello, ", Complete: false))
            {
                Assert.That(again.StatusCode,                 Is.EqualTo(HttpStatusCode.Conflict));
                Assert.That((await JSON(again)).GetProperty("error").GetString(), Is.EqualTo("OffsetMismatch"));
                Assert.That(Header(again, "Upload-Offset"),   Is.EqualTo("7"));
            }

            using (var bob = Bob())
            using (var foreign = await Patch(bob, location, 7, "world!", Complete: true))
                Assert.That(foreign.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "an upload is its login's alone");

            using (var missing = await alice.SendAsync(new HttpRequestMessage(HttpMethod.Head, Files("/home/big.txt"))))
                Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "not there before it is complete");

            using (var last = await Patch(alice, location, 7, "world!", Complete: true))
            {
                Assert.That(last.StatusCode,                  Is.EqualTo(HttpStatusCode.OK), await last.Content.ReadAsStringAsync());
                Assert.That(Header(last, "Repr-Digest"),      Is.EqualTo(ReprDigest("Hello, world!")));
                Assert.That((await JSON(last)).GetProperty("sha256").GetString(), Is.EqualTo(Sha256("Hello, world!")));
            }

            Assert.That(await alice.GetStringAsync(Files("/home/big.txt")), Is.EqualTo("Hello, world!"));

            using (var over = await alice.SendAsync(new HttpRequestMessage(HttpMethod.Head, location)))
                Assert.That(over.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

            Assert.That(Directory.GetFiles(Path.Combine(root, "homes", "alice"), ".mimir-*"), Is.Empty, "no leftovers");

        }

        [Test]
        public async Task AnUpload_WithAnotherHash_OrReplacingAChangedFile_IsGivenUp()
        {

            using var alice = Alice();

            var wrong = await BeginUpload(alice, "/home/a.txt", "hello");

            using (var done = await Patch(alice, wrong, 0, "HELLO", Complete: true))
            {
                Assert.That(done.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
                Assert.That((await JSON(done)).GetProperty("error").GetString(), Is.EqualTo("DigestMismatch"));
            }

            using (var over = await alice.SendAsync(new HttpRequestMessage(HttpMethod.Head, wrong)))
                Assert.That(over.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

            // An upload over version 1 - which is replaced meanwhile.
            String etag;

            using (var put = await Put(alice, "/home/b.txt", "version 1"))
                etag = put.Headers.ETag!.Tag;

            String location;

            using (var request = new HttpRequestMessage(HttpMethod.Post, "api/v1/uploads") { Content = new StringContent("""{"path":"/home/b.txt"}""", Encoding.UTF8, "application/json") })
            {
                request.Headers.TryAddWithoutValidation("If-Match", etag);
                using var begun = await alice.SendAsync(request);
                Assert.That(begun.StatusCode, Is.EqualTo(HttpStatusCode.Created));
                location = begun.Headers.Location!.ToString();
            }

            using (await Patch(alice, location, 0, "version 2", Complete: false)) { }
            using (await Put(alice, "/home/b.txt", "version 1, changed")) { }

            using (var late = await Patch(alice, location, 9, " by the upload", Complete: true))
                Assert.That(late.StatusCode, Is.EqualTo(HttpStatusCode.PreconditionFailed));

            Assert.That(await alice.GetStringAsync(Files("/home/b.txt")), Is.EqualTo("version 1, changed"));

        }

        [Test]
        public async Task Uploads_AreLimited_AndCanBeGivenUp_AndMustFit()
        {

            using var alice = Alice();

            var first   = await BeginUpload(alice, "/home/1", "1", WithHash: false);
            var second  = await BeginUpload(alice, "/home/2", "2", WithHash: false);

            using (var third = await alice.PostAsync("api/v1/uploads", new StringContent("""{"path":"/home/3"}""", Encoding.UTF8, "application/json")))
                Assert.That(third.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));

            using (var cancel = await alice.DeleteAsync(first))
                Assert.That(cancel.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

            Assert.That(server.Uploads.Count, Is.EqualTo(1));

            using (var bad = await alice.PostAsync("api/v1/uploads", new StringContent("""{"path":"/home/3","length":-1}""", Encoding.UTF8, "application/json")))
                Assert.That(bad.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

            using (var cancel = await alice.DeleteAsync(second)) { }

            accounts.SetQuota("alice", 10);

            using (var tooBig = await alice.PostAsync("api/v1/uploads", new StringContent("""{"path":"/home/big","length":100}""", Encoding.UTF8, "application/json")))
                Assert.That((Int32) tooBig.StatusCode, Is.EqualTo(507), "refused before a byte is sent");

            var unknownLength = await alice.PostAsync("api/v1/uploads", new StringContent("""{"path":"/home/big"}""", Encoding.UTF8, "application/json"));
            var location      = unknownLength.Headers.Location!.ToString();

            using (var full = await Patch(alice, location, 0, new String('x', 100), Complete: false))
            {
                Assert.That((Int32) full.StatusCode, Is.EqualTo(507));
                Assert.That(Header(full, "Upload-Offset"), Is.EqualTo("0"));
            }

        }

        #endregion

    }

}
