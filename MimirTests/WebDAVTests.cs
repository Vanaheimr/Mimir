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
using System.Xml.Linq;
using System.Net.Http.Headers;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Mimir.WebDAV;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir.Tests
{

    /// <summary>
    /// The If header of WebDAV, parsed.
    /// </summary>
    [TestFixture]
    public class IfHeaderTests
    {

        [Test]
        public void Lists_Tags_Tokens_AndETags_AreRead()
        {

            var header = IfHeader.Parse("<http://h/dav/a> (<urn:uuid:1> [\"e1\"]) (Not <DAV:no-lock>) <http://h/dav/b> (<urn:uuid:2>)");

            Assert.That(header.Lists,                       Has.Count.EqualTo(3));
            Assert.That(header.Lists[0].Resource,           Is.EqualTo("http://h/dav/a"));
            Assert.That(header.Lists[0].Conditions[1].ETag, Is.EqualTo("\"e1\""));
            Assert.That(header.Lists[1].Conditions[0].Not,  Is.True);
            Assert.That(header.Lists[2].Resource,           Is.EqualTo("http://h/dav/b"));
            Assert.That(header.Tokens,                      Is.EqualTo(new[] { "urn:uuid:1", "urn:uuid:2" }));

            Assert.That(IfHeader.Parse("(<urn:uuid:x>)").Lists.Single().Resource, Is.Null);

        }

        [TestCase("")]
        [TestCase("<urn:uuid:1>")]
        [TestCase("()")]
        [TestCase("(<urn:uuid:1>")]
        [TestCase("(urn:uuid:1)")]
        [TestCase("(<a>) <http://h/x> (<b>)")]
        public void Malformed_IsRefused(String Text)

            => Assert.That(IfHeader.TryParse(Text, out _), Is.False);

    }


    /// <summary>
    /// WebDAV over HTTP, on directories on disk - in the manner of litmus:
    /// the basics, copying and moving, properties, and locks.
    /// </summary>
    /// <remarks>
    /// alice and carol are in @family, bob is not. /photos is @family rw and
    /// * r; /team is @family rw - another mount, for moves between them.
    /// </remarks>
    [TestFixture]
    public class WebDAVTests
    {

        private static readonly XNamespace D = "DAV:";

        private String       root    = null!;
        private TestClock    clock   = null!;
        private MimirServer  server  = null!;

        private Uri Base
            => new ($"http://localhost:{server.Port}/");

        [SetUp]
        public async Task Start()
        {

            root = Path.Combine(Path.GetTempPath(), "mimir-webdav-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "photos", "album"));
            Directory.CreateDirectory(Path.Combine(root, "team"));
            File.WriteAllText(Path.Combine(root, "photos", "album", "one.txt"),  "one");
            File.WriteAllText(Path.Combine(root, "photos", "my file.txt"),       "mine");

            var accounts = new Accounts(null);
            accounts.Add("alice", "alices-password", [ "family" ]);
            accounts.Add("carol", "carols-password", [ "family" ]);
            accounts.Add("bob",   "bobs-password");

            var mounts = new MountTable(null);
            mounts.Add(VirtualPath.Parse("/photos"), Path.Combine(root, "photos"), null, [ new MountGrant("@family", Access.Write), new MountGrant("*", Access.Read) ]);
            mounts.Add(VirtualPath.Parse("/team"),   Path.Combine(root, "team"),   null, [ new MountGrant("@family", Access.Write) ]);

            clock  = new TestClock();

            server = await MimirServer.Start(new MimirServerOptions {
                                                 FileSystem     = new VirtualFileSystem(accounts,
                                                                                        mounts,
                                                                                        login => new LocalStorage(Path.Combine(root, "homes", login), CreateRoot: true),
                                                                                        mount => new LocalStorage(mount.Directory),
                                                                                        clock),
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

        #region Helpers

        private HttpClient Basic(String Login, String Password)
        {
            var client = new HttpClient { BaseAddress = Base };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Login}:{Password}")));
            return client;
        }

        private HttpClient Alice()  => Basic("alice", "alices-password");
        private HttpClient Carol()  => Basic("carol", "carols-password");
        private HttpClient Bob()    => Basic("bob",   "bobs-password");

        private static Task<HttpResponseMessage> Send(HttpClient                      Client,
                                                      String                          Method,
                                                      String                          Path,
                                                      String?                         XML      = null,
                                                      params (String Name, String Value)[]  Headers)
        {

            var request = new HttpRequestMessage(new HttpMethod(Method), Path);

            if (XML is not null)
                request.Content = new StringContent(XML, Encoding.UTF8, "application/xml");

            foreach (var (name, value) in Headers)
                request.Headers.TryAddWithoutValidation(name, value);

            return Client.SendAsync(request);

        }

        private static Task<HttpResponseMessage> Put(HttpClient Client, String Path, String Content, params (String Name, String Value)[] Headers)
        {

            var request = new HttpRequestMessage(HttpMethod.Put, Path) { Content = new StringContent(Content) };

            foreach (var (name, value) in Headers)
                request.Headers.TryAddWithoutValidation(name, value);

            return Client.SendAsync(request);

        }

        private static async Task<XElement> XML(HttpResponseMessage Response)
            => XElement.Parse(await Response.Content.ReadAsStringAsync());

        private const String LockExclusive = "<?xml version=\"1.0\"?><d:lockinfo xmlns:d=\"DAV:\"><d:lockscope><d:exclusive/></d:lockscope><d:locktype><d:write/></d:locktype><d:owner><d:href>mailto:alice@example.org</d:href></d:owner></d:lockinfo>";
        private const String LockShared    = "<?xml version=\"1.0\"?><d:lockinfo xmlns:d=\"DAV:\"><d:lockscope><d:shared/></d:lockscope><d:locktype><d:write/></d:locktype></d:lockinfo>";

        private static async Task<String> Lock(HttpClient Client, String Path, String Body = LockExclusive, String Depth = "infinity")
        {
            using var response = await Send(Client, "LOCK", Path, Body, ("Depth", Depth), ("Timeout", "Second-600"));
            Assert.That(response.StatusCode, Is.AnyOf(HttpStatusCode.OK, HttpStatusCode.Created), await response.Content.ReadAsStringAsync());
            return response.Headers.GetValues("Lock-Token").Single().Trim('<', '>');
        }

        #endregion


        [Test]
        public async Task Options_SaysClass1And2_WithoutSigningIn()
        {

            using var client    = new HttpClient { BaseAddress = Base };
            using var response  = await Send(client, "OPTIONS", "dav/photos/");

            Assert.That(response.StatusCode,                              Is.EqualTo(HttpStatusCode.OK));
            Assert.That(response.Headers.GetValues("DAV").Single(),       Is.EqualTo("1, 2"));
            Assert.That(response.Content.Headers.Allow,                   Does.Contain("PROPFIND").And.Contain("LOCK"));

            using var refused   = await Send(client, "PROPFIND", "dav/", null, ("Depth", "0"));

            Assert.That(refused.StatusCode,                                Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(refused.Headers.WwwAuthenticate.Single().Scheme,  Is.EqualTo("Basic"));

        }

        [Test]
        public async Task PropFind_ListsWhatTheLoginSees()
        {

            using var alice = Alice();

            using (var top = await Send(alice, "PROPFIND", "dav", null, ("Depth", "1")))
            {

                Assert.That(top.StatusCode, Is.EqualTo((HttpStatusCode) 207));

                var hrefs = (await XML(top)).Descendants(D + "href").Select(href => href.Value).ToArray();

                Assert.That(hrefs, Is.EquivalentTo(new[] { "/dav/", "/dav/home/", "/dav/photos/", "/dav/team/" }));

            }

            using (var bob = Bob())
            using (var top = await Send(bob, "PROPFIND", "dav/", null, ("Depth", "1")))
                Assert.That((await XML(top)).Descendants(D + "href").Select(href => href.Value), Does.Not.Contain("/dav/team/"));

            using var photos = await Send(alice, "PROPFIND", "dav/photos/", null, ("Depth", "1"));
            var       xml    = await XML(photos);
            var       file   = xml.Elements(D + "response").Single(response => response.Element(D + "href")!.Value == "/dav/photos/my%20file.txt");

            Assert.That(file.Descendants(D + "getcontentlength").Single().Value,   Is.EqualTo("4"));
            Assert.That(file.Descendants(D + "getetag").Single().Value,            Does.StartWith("\""));
            Assert.That(file.Descendants(D + "resourcetype").Single().HasElements, Is.False);
            Assert.That(xml.Elements(D + "response").Single(response => response.Element(D + "href")!.Value == "/dav/photos/album/").
                            Descendants(D + "collection").Any(),                   Is.True);

            using var infinite = await Send(alice, "PROPFIND", "dav/photos/");

            Assert.That(infinite.StatusCode,                                         Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That((await XML(infinite)).Element(D + "propfind-finite-depth"),  Is.Not.Null);

            using var asked = await Send(alice, "PROPFIND", "dav/photos/my%20file.txt",
                                         "<d:propfind xmlns:d=\"DAV:\" xmlns:x=\"urn:x\"><d:prop><d:getcontentlength/><x:colour/></d:prop></d:propfind>",
                                         ("Depth", "0"));

            var stats = (await XML(asked)).Descendants(D + "propstat").ToArray();

            Assert.That(stats.Select(stat => stat.Element(D + "status")!.Value), Is.EqualTo(new[] { "HTTP/1.1 200 OK", "HTTP/1.1 404 Not Found" }));
            Assert.That(stats[1].Descendants(XName.Get("colour", "urn:x")).Any(), Is.True);

            using var names = await Send(alice, "PROPFIND", "dav/photos/", "<d:propfind xmlns:d=\"DAV:\"><d:propname/></d:propfind>", ("Depth", "0"));

            Assert.That((await XML(names)).Descendants(D + "lockdiscovery").Single().IsEmpty, Is.True);

            using var nothing = await Send(alice, "PROPFIND", "dav/photos/no-such", null, ("Depth", "0"));

            Assert.That(nothing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        }

        [Test]
        public async Task ADoctypeInTheXML_IsRefused()
        {

            using var alice     = Alice();
            using var response  = await Send(alice, "PROPFIND", "dav/",
                                             "<?xml version=\"1.0\"?><!DOCTYPE d [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><d:propfind xmlns:d=\"DAV:\"><d:prop>&x;</d:prop></d:propfind>",
                                             ("Depth", "0"));

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        }

        [Test]
        public async Task Put_BeyondTheQuota_IsInsufficientStorage_AndIfMatchIsAskedAgainLate()
        {

            server.FileSystem.Accounts.SetQuota("alice", 4);

            using var alice = Alice();

            using (var full = await Put(alice, "dav/home/a.txt", "12345"))
            {
                Assert.That((Int32) full.StatusCode, Is.EqualTo(507));
                Assert.That((await XML(full)).Descendants(D + "quota-not-exceeded").Count(), Is.EqualTo(1), "RFC 4331, Section 6");
            }

            using (var fits = await Put(alice, "dav/home/a.txt", "1234"))
                Assert.That(fits.StatusCode, Is.EqualTo(HttpStatusCode.Created));

            using (var stale = await Put(alice, "dav/home/a.txt", "12", ("If-Match", "\"not-the-version\"")))
                Assert.That(stale.StatusCode, Is.EqualTo(HttpStatusCode.PreconditionFailed));

        }

        [Test]
        public async Task Put_Get_MkCol_Delete()
        {

            using var alice = Alice();

            using (var created = await Put(alice, "dav/photos/new.txt", "new"))
            {
                Assert.That(created.StatusCode,    Is.EqualTo(HttpStatusCode.Created));
                Assert.That(created.Headers.ETag,  Is.Not.Null);
            }

            using (var replaced = await Put(alice, "dav/photos/new.txt", "newer"))
                Assert.That(replaced.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

            Assert.That(await alice.GetStringAsync("dav/photos/new.txt"), Is.EqualTo("newer"));

            using (var noParent = await Put(alice, "dav/photos/none/new.txt", "x"))
                Assert.That(noParent.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));

            using (var onDirectory = await Put(alice, "dav/photos/album", "x"))
                Assert.That(onDirectory.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));

            using (var made = await Send(alice, "MKCOL", "dav/photos/folder"))
                Assert.That(made.StatusCode, Is.EqualTo(HttpStatusCode.Created));

            using (var again = await Send(alice, "MKCOL", "dav/photos/folder"))
                Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));

            using (var deep = await Send(alice, "MKCOL", "dav/photos/a/b"))
                Assert.That(deep.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));

            using (var withBody = await Send(alice, "MKCOL", "dav/photos/other", "<x/>"))
                Assert.That(withBody.StatusCode, Is.EqualTo(HttpStatusCode.UnsupportedMediaType));

            using (var inRoot = await Send(alice, "MKCOL", "dav/stuff"))
                Assert.That(inRoot.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

            File.WriteAllText(Path.Combine(root, "photos", "folder", "inside.txt"), "inside");

            using (var removed = await alice.DeleteAsync("dav/photos/folder"))
                Assert.That(removed.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

            Assert.That(Directory.Exists(Path.Combine(root, "photos", "folder")), Is.False);

            using (var mountPoint = await alice.DeleteAsync("dav/photos"))
                Assert.That(mountPoint.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

            using (var listing = await alice.GetAsync("dav/photos/"))
            {
                Assert.That(listing.StatusCode,                          Is.EqualTo(HttpStatusCode.OK));
                Assert.That(await listing.Content.ReadAsStringAsync(),   Does.Contain("my file.txt"));
            }

        }

        [Test]
        public async Task OwnCloudsMtime_AndWindowsLastModifiedTime_AreKept()
        {

            using var alice = Alice();

            using (var put = await Put(alice, "dav/photos/old.txt", "old", ("X-OC-Mtime", "1262304000")))
                Assert.That(put.Headers.GetValues("X-OC-MTime").Single(), Is.EqualTo("accepted"));

            Assert.That(File.GetLastWriteTimeUtc(Path.Combine(root, "photos", "old.txt")), Is.EqualTo(new DateTime(2010, 1, 1, 0, 0, 0, DateTimeKind.Utc)));

            using (var patch = await Send(alice, "PROPPATCH", "dav/photos/old.txt",
                                          "<d:propertyupdate xmlns:d=\"DAV:\" xmlns:z=\"urn:schemas-microsoft-com:\"><d:set><d:prop>" +
                                          "<z:Win32LastModifiedTime>Mon, 01 Feb 2021 10:00:00 GMT</z:Win32LastModifiedTime>" +
                                          "<z:Win32FileAttributes>00000020</z:Win32FileAttributes>" +
                                          "</d:prop></d:set></d:propertyupdate>"))
            {
                Assert.That(patch.StatusCode, Is.EqualTo((HttpStatusCode) 207));
                Assert.That((await XML(patch)).Descendants(D + "status").Select(status => status.Value), Is.EqualTo(new[] { "HTTP/1.1 200 OK" }));
            }

            Assert.That(File.GetLastWriteTimeUtc(Path.Combine(root, "photos", "old.txt")), Is.EqualTo(new DateTime(2021, 2, 1, 10, 0, 0, DateTimeKind.Utc)));

            // All or nothing: one property it does not keep, and the time stays.
            using (var mixed = await Send(alice, "PROPPATCH", "dav/photos/old.txt",
                                          "<d:propertyupdate xmlns:d=\"DAV:\" xmlns:z=\"urn:schemas-microsoft-com:\" xmlns:x=\"urn:x\"><d:set><d:prop>" +
                                          "<z:Win32LastModifiedTime>Tue, 02 Feb 2021 10:00:00 GMT</z:Win32LastModifiedTime><x:colour>red</x:colour>" +
                                          "</d:prop></d:set></d:propertyupdate>"))
            {
                var statuses = (await XML(mixed)).Descendants(D + "status").Select(status => status.Value).ToArray();
                Assert.That(statuses, Is.EquivalentTo(new[] { "HTTP/1.1 424 Failed Dependency", "HTTP/1.1 403 Forbidden" }));
            }

            Assert.That(File.GetLastWriteTimeUtc(Path.Combine(root, "photos", "old.txt")), Is.EqualTo(new DateTime(2021, 2, 1, 10, 0, 0, DateTimeKind.Utc)));

            using var bob = Bob();
            using var readOnly = await Send(bob, "PROPPATCH", "dav/photos/old.txt",
                                            "<d:propertyupdate xmlns:d=\"DAV:\" xmlns:z=\"urn:schemas-microsoft-com:\"><d:set><d:prop><z:Win32FileAttributes>00000020</z:Win32FileAttributes></d:prop></d:set></d:propertyupdate>");

            Assert.That((await XML(readOnly)).Descendants(D + "status").Single().Value, Is.EqualTo("HTTP/1.1 403 Forbidden"));

        }

        [Test]
        public async Task WhoMayOnlyRead_ReadsAndChangesNothing()
        {

            using var bob = Bob();

            Assert.That(await bob.GetStringAsync("dav/photos/my%20file.txt"), Is.EqualTo("mine"));

            using (var put = await Put(bob, "dav/photos/bobs.txt", "bob"))
                Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

            using (var delete = await bob.DeleteAsync("dav/photos/my%20file.txt"))
                Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

            using (var team = await Send(bob, "PROPFIND", "dav/team/", null, ("Depth", "0")))
                Assert.That(team.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

            // A copy into its own private directory is reading.
            using (var copy = await Send(bob, "COPY", "dav/photos/album", null, ("Destination", "/dav/home/album")))
                Assert.That(copy.StatusCode, Is.EqualTo(HttpStatusCode.Created));

            Assert.That(File.ReadAllText(Path.Combine(root, "homes", "bob", "album", "one.txt")), Is.EqualTo("one"));

        }

        [Test]
        public async Task Copy_AndMove()
        {

            using var alice = Alice();
            var       here  = Base.ToString().TrimEnd('/');

            using (var copy = await Send(alice, "COPY", "dav/photos/my%20file.txt", null, ("Destination", $"{here}/dav/photos/copy%20of%20mine.txt")))
                Assert.That(copy.StatusCode, Is.EqualTo(HttpStatusCode.Created));

            Assert.That(File.ReadAllText(Path.Combine(root, "photos", "copy of mine.txt")), Is.EqualTo("mine"));
            Assert.That(File.GetLastWriteTimeUtc(Path.Combine(root, "photos", "copy of mine.txt")),
                        Is.EqualTo(File.GetLastWriteTimeUtc(Path.Combine(root, "photos", "my file.txt"))));

            using (var refused = await Send(alice, "COPY", "dav/photos/my%20file.txt", null, ("Destination", "/dav/photos/copy%20of%20mine.txt"), ("Overwrite", "F")))
                Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.PreconditionFailed));

            using (var over = await Send(alice, "COPY", "dav/photos/album", null, ("Destination", "/dav/photos/copy%20of%20mine.txt")))
                Assert.That(over.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

            Assert.That(File.ReadAllText(Path.Combine(root, "photos", "copy of mine.txt", "one.txt")), Is.EqualTo("one"));

            using (var shallow = await Send(alice, "COPY", "dav/photos/album", null, ("Destination", "/dav/team/empty"), ("Depth", "0")))
                Assert.That(shallow.StatusCode, Is.EqualTo(HttpStatusCode.Created));

            Assert.That(Directory.EnumerateFileSystemEntries(Path.Combine(root, "team", "empty")), Is.Empty);

            using (var intoItself = await Send(alice, "COPY", "dav/photos/album", null, ("Destination", "/dav/photos/album/inner")))
                Assert.That(intoItself.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

            using (var across = await Send(alice, "MOVE", "dav/photos/album", null, ("Destination", "/dav/team/album")))
                Assert.That(across.StatusCode, Is.EqualTo(HttpStatusCode.BadGateway));

            Assert.That(Directory.Exists(Path.Combine(root, "photos", "album")), Is.True);

            using (var moved = await Send(alice, "MOVE", "dav/photos/album", null, ("Destination", "/dav/photos/renamed")))
                Assert.That(moved.StatusCode, Is.EqualTo(HttpStatusCode.Created));

            Assert.That(File.ReadAllText(Path.Combine(root, "photos", "renamed", "one.txt")), Is.EqualTo("one"));

            // Overwrite: T replaces a directory with all in it.
            using (var replaced = await Send(alice, "MOVE", "dav/photos/renamed", null, ("Destination", "/dav/photos/copy%20of%20mine.txt")))
                Assert.That(replaced.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

            Assert.That(Directory.Exists(Path.Combine(root, "photos", "renamed")), Is.False);

            using (var elsewhere = await Send(alice, "MOVE", "dav/photos/my%20file.txt", null, ("Destination", "http://example.org/dav/photos/x.txt")))
                Assert.That(elsewhere.StatusCode, Is.EqualTo(HttpStatusCode.BadGateway));

            using (var outside = await Send(alice, "MOVE", "dav/photos/my%20file.txt", null, ("Destination", "/api/v1/files/photos/x.txt")))
                Assert.That(outside.StatusCode, Is.EqualTo(HttpStatusCode.BadGateway));

            using (var itself = await Send(alice, "MOVE", "dav/photos/my%20file.txt", null, ("Destination", "/dav/photos/my%20file.txt")))
                Assert.That(itself.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

        }

        /// <summary>
        /// "copy%20of.txt" is a name like any other: encoded once more in every
        /// request, in the Destination and in the hrefs of a listing.
        /// </summary>
        [Test]
        public async Task ANameWithAPercentTriplet_IsANameLikeAnyOther()
        {

            using var alice = Alice();

            using (var put = await Put(alice, "dav/team/copy%2520of.txt", "x"))
                Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.Created), await put.Content.ReadAsStringAsync());

            Assert.That(File.Exists(Path.Combine(root, "team", "copy%20of.txt")), Is.True);

            using (var list = await Send(alice, "PROPFIND", "dav/team/", null, ("Depth", "1")))
                Assert.That((await XML(list)).Descendants(D + "href").Select(href => href.Value), Is.EquivalentTo(new[] { "/dav/team/", "/dav/team/copy%2520of.txt" }));

            using (var moved = await Send(alice, "MOVE", "dav/team/copy%2520of.txt", null, ("Destination", "/dav/team/50%25AB.txt")))
                Assert.That(moved.StatusCode, Is.EqualTo(HttpStatusCode.Created));

            Assert.That(await alice.GetStringAsync("dav/team/50%25AB.txt"), Is.EqualTo("x"));

            using (var delete = await alice.DeleteAsync("dav/team/50%25AB.txt"))
                Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

            Assert.That(Directory.GetFileSystemEntries(Path.Combine(root, "team")), Is.Empty);

        }

        [Test]
        public async Task ALockedFile_IsChangedOnlyWithItsToken_ByItsLogin()
        {

            using var alice = Alice();
            using var carol = Carol();

            var token = await Lock(alice, "dav/photos/my%20file.txt");

            using (var without = await Put(alice, "dav/photos/my%20file.txt", "x"))
            {
                Assert.That(without.StatusCode,                                     Is.EqualTo((HttpStatusCode) 423));
                Assert.That((await XML(without)).Element(D + "lock-token-submitted"), Is.Not.Null);
            }

            using (var stolen = await Put(carol, "dav/photos/my%20file.txt", "carol", ("If", $"(<{token}>)")))
                Assert.That(stolen.StatusCode, Is.EqualTo((HttpStatusCode) 423), "a token counts only for its login");

            using (var api = await alice.PutAsync("api/v1/files/photos/my%20file.txt", new StringContent("api")))
            {
                Assert.That(api.StatusCode,                              Is.EqualTo((HttpStatusCode) 423));
                Assert.That(await api.Content.ReadAsStringAsync(),       Does.Contain("\"Locked\""));
            }

            using (var removed = await alice.DeleteAsync("api/v1/files/photos/my%20file.txt"))
                Assert.That(removed.StatusCode, Is.EqualTo((HttpStatusCode) 423));

            using (var with = await Put(alice, "dav/photos/my%20file.txt", "with the token", ("If", $"(<{token}>)")))
                Assert.That(with.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

            using (var seen = await Send(carol, "PROPFIND", "dav/photos/my%20file.txt", "<d:propfind xmlns:d=\"DAV:\"><d:prop><d:lockdiscovery/></d:prop></d:propfind>", ("Depth", "0")))
            {
                var active = (await XML(seen)).Descendants(D + "activelock").Single();
                Assert.That(active.Element(D + "locktoken"),                    Is.Null, "nobody else sees the token");
                Assert.That(active.Descendants(D + "href").Last().Value,        Is.EqualTo("/dav/photos/my%20file.txt"));
                Assert.That(active.Element(D + "owner")!.Value,                 Is.EqualTo("mailto:alice@example.org"));
            }

            using (var refresh = await Send(alice, "LOCK", "dav/photos/my%20file.txt", null, ("If", $"(<{token}>)"), ("Timeout", "Second-300")))
            {
                Assert.That(refresh.StatusCode,                                         Is.EqualTo(HttpStatusCode.OK));
                Assert.That((await XML(refresh)).Descendants(D + "timeout").Single().Value, Is.EqualTo("Second-300"));
            }

            using (var wrongToken = await Send(alice, "UNLOCK", "dav/photos/my%20file.txt", null, ("Lock-Token", "<urn:uuid:00000000-0000-0000-0000-000000000000>")))
                Assert.That(wrongToken.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));

            using (var notHers = await Send(carol, "UNLOCK", "dav/photos/my%20file.txt", null, ("Lock-Token", $"<{token}>")))
                Assert.That(notHers.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

            using (var unlock = await Send(alice, "UNLOCK", "dav/photos/my%20file.txt", null, ("Lock-Token", $"<{token}>")))
                Assert.That(unlock.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

            using (var free = await Put(carol, "dav/photos/my%20file.txt", "carol"))
                Assert.That(free.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

        }

        [Test]
        public async Task Locks_Conflict_Expire_AndLockWhatIsNotThereYet()
        {

            using var alice = Alice();
            using var carol = Carol();

            using (var created = await Send(alice, "LOCK", "dav/photos/fresh.docx", LockExclusive, ("Timeout", "Second-600")))
                Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.Created));

            Assert.That(new FileInfo(Path.Combine(root, "photos", "fresh.docx")).Length, Is.Zero);

            using (var conflict = await Send(carol, "LOCK", "dav/photos/fresh.docx", LockShared))
            {
                Assert.That(conflict.StatusCode,                                    Is.EqualTo((HttpStatusCode) 423));
                Assert.That((await XML(conflict)).Element(D + "no-conflicting-lock"), Is.Not.Null);
            }

            var first   = await Lock(alice, "dav/photos/album/one.txt", LockShared);
            var second  = await Lock(carol, "dav/photos/album/one.txt", LockShared);

            Assert.That(second, Is.Not.EqualTo(first), "two shared locks");

            using (var exclusive = await Send(carol, "LOCK", "dav/photos/album", LockExclusive))
                Assert.That(exclusive.StatusCode, Is.EqualTo((HttpStatusCode) 423), "an exclusive lock on the directory would cover them");

            // Ten minutes and one second later, every lock has run out.
            clock.Now += TimeSpan.FromSeconds(601);

            using (var expired = await Put(carol, "dav/photos/fresh.docx", "carol"))
                Assert.That(expired.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

            Assert.That(server.FileSystem.Locks.All, Is.Empty);

        }

        [Test]
        public async Task ALockedDirectory_KeepsWhatIsInIt()
        {

            using var alice = Alice();
            using var carol = Carol();

            var shallow = await Lock(alice, "dav/photos/album", Depth: "0");

            using (var add = await Put(carol, "dav/photos/album/two.txt", "two"))
                Assert.That(add.StatusCode, Is.EqualTo((HttpStatusCode) 423), "a member added");

            using (var change = await Put(carol, "dav/photos/album/one.txt", "changed"))
                Assert.That(change.StatusCode, Is.EqualTo(HttpStatusCode.NoContent), "a member's content is not the directory's");

            using (var remove = await carol.DeleteAsync("dav/photos/album/one.txt"))
                Assert.That(remove.StatusCode, Is.EqualTo((HttpStatusCode) 423), "a member removed");

            // An untagged list is about the file itself, which the lock does not cover...
            using (var untagged = await Put(alice, "dav/photos/album/two.txt", "two", ("If", $"(<{shallow}>)")))
                Assert.That(untagged.StatusCode, Is.EqualTo(HttpStatusCode.PreconditionFailed));

            // ...one tagged with the directory is about the lock that does.
            using (var withToken = await Put(alice, "dav/photos/album/two.txt", "two", ("If", $"</dav/photos/album/> (<{shallow}>)")))
                Assert.That(withToken.StatusCode, Is.EqualTo(HttpStatusCode.Created));

            using (var unlock = await Send(alice, "UNLOCK", "dav/photos/album", null, ("Lock-Token", $"<{shallow}>")))
                Assert.That(unlock.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

            var deep = await Lock(alice, "dav/photos/album");

            using (var change = await Put(carol, "dav/photos/album/one.txt", "again"))
                Assert.That(change.StatusCode, Is.EqualTo((HttpStatusCode) 423), "Depth: infinity covers what is below");

            using (var moveAway = await Send(carol, "MOVE", "dav/photos/album", null, ("Destination", "/dav/photos/elsewhere")))
                Assert.That(moveAway.StatusCode, Is.EqualTo((HttpStatusCode) 423));

            // Moved with the token, the lock stays behind - and ends.
            using (var moved = await Send(alice, "MOVE", "dav/photos/album", null, ("Destination", "/dav/photos/elsewhere"), ("If", $"(<{deep}>)")))
                Assert.That(moved.StatusCode, Is.EqualTo(HttpStatusCode.Created));

            Assert.That(server.FileSystem.Locks.All, Is.Empty);

        }

        [Test]
        public async Task AnIfHeaderThatDoesNotHold_FailsTheRequest()
        {

            using var alice = Alice();

            using (var etag = await Put(alice, "dav/photos/my%20file.txt", "x", ("If", "([\"not-the-etag\"])")))
                Assert.That(etag.StatusCode, Is.EqualTo(HttpStatusCode.PreconditionFailed));

            using (var noLock = await Put(alice, "dav/photos/my%20file.txt", "x", ("If", "(<DAV:no-lock>)")))
                Assert.That(noLock.StatusCode, Is.EqualTo(HttpStatusCode.PreconditionFailed), "no resource has the lock DAV:no-lock");

            using (var always = await Put(alice, "dav/photos/my%20file.txt", "x", ("If", "(Not <DAV:no-lock>)")))
                Assert.That(always.StatusCode, Is.EqualTo(HttpStatusCode.NoContent), "and so 'Not' it always holds");

            using (var either = await Put(alice, "dav/photos/my%20file.txt", "x", ("If", "(<urn:uuid:unknown>) (Not <DAV:no-lock>) ([\"x\"]) (Not [\"x\"])")))
                Assert.That(either.StatusCode, Is.EqualTo(HttpStatusCode.NoContent), "one list that holds is enough");

            using (var malformed = await Put(alice, "dav/photos/my%20file.txt", "x", ("If", "<urn:uuid:1>")))
                Assert.That(malformed.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        }

    }

}
