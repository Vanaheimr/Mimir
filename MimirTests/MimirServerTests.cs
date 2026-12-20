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
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

using org.GraphDefined.Vanaheimr.Hermod;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir.Tests
{

    /// <summary>
    /// The server over HTTP: its status, and the frontend built into it.
    /// </summary>
    [TestFixture]
    public class MimirServerTests
    {

        private MimirServer  server = null!;
        private HttpClient   client = null!;

        [OneTimeSetUp]
        public async Task Start()
        {

            server = await MimirServer.Start(new MimirServerOptions {
                                                 FileSystem     = new VirtualFileSystem(new Accounts(null), new MountTable(null), _ => new MemoryStorage(), _ => new MemoryStorage()),
                                                 ListenAddress  = IPvXAddress.Localhost,
                                                 Port           = 0,
                                                 ServerName     = "Test Mimir"
                                             });

            client = new HttpClient { BaseAddress = new Uri($"http://localhost:{server.Port}/") };

        }

        [OneTimeTearDown]
        public async Task Stop()
        {
            client.Dispose();
            await server.DisposeAsync();
        }


        [Test]
        public void OneAddress_Has100ConnectionsAtMost_ByDefault()

            => Assert.That(server.HTTPServer.MaxConnectionsPerAddress, Is.EqualTo(MimirServerOptions.DefaultMaxConnectionsPerAddress).And.EqualTo(100));

        /// <summary>
        /// One address holding as many connections as it may gets no further one - not
        /// even for a request -, until one of them has ended.
        /// </summary>
        [Test]
        [CancelAfter(20000)]
        public async Task OneAddress_GetsNoMoreConnections_ThanItMayHave(CancellationToken CancellationToken)
        {

            await using var limited = await MimirServer.Start(new MimirServerOptions {
                                                                  FileSystem                = new VirtualFileSystem(new Accounts(null), new MountTable(null), _ => new MemoryStorage(), _ => new MemoryStorage()),
                                                                  ListenAddress             = IPvXAddress.Localhost,
                                                                  Port                      = 0,
                                                                  MaxConnectionsPerAddress  = 2
                                                              });

            using var http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.Zero }) {
                                 BaseAddress = new Uri($"http://127.0.0.1:{limited.Port}/")
                             };

            using var first  = new TcpClient(AddressFamily.InterNetwork);
            using var second = new TcpClient(AddressFamily.InterNetwork);
            await first. ConnectAsync(System.Net.IPAddress.Loopback, limited.Port, CancellationToken);
            await second.ConnectAsync(System.Net.IPAddress.Loopback, limited.Port, CancellationToken);

            Assert.That(async () => await http.GetAsync("api/v1/status", CancellationToken), Throws.InstanceOf<HttpRequestException>(), "a third");

            first.Dispose();

            // Once the server has seen the first one go.
            HttpResponseMessage? response = null;

            while (response is null)
            {
                try
                {
                    response = await http.GetAsync("api/v1/status", CancellationToken);
                }
                catch (HttpRequestException)
                {
                    await Task.Delay(50, CancellationToken);
                }
            }

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), "a third, once the first has ended");

            response.Dispose();

        }

        /// <summary>
        /// What fail2ban looks for: a wrong password is a warning that names the
        /// address it came from, before "failed:", and ends the line - a sign-in
        /// and HTTP Basic alike. The login the client sent comes before the
        /// address, so that a filter anchored at the end of the line takes the
        /// address the server wrote, not one written into a login.
        /// </summary>
        [Test]
        public async Task AWrongPassword_IsAWarning_ThatNamesTheAddress_ForFail2ban()
        {

            var log = new RecordingLogger();

            await using var logged = await MimirServer.Start(new MimirServerOptions {
                                                                 FileSystem     = new VirtualFileSystem(new Accounts(null), new MountTable(null), _ => new MemoryStorage(), _ => new MemoryStorage()),
                                                                 ListenAddress  = IPvXAddress.Localhost,
                                                                 Port           = 0,
                                                                 Logger         = log
                                                             });

            using var http   = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{logged.Port}/") };

            using var signIn = await http.PostAsync("api/v1/session",
                                                    new StringContent("""{ "login": "mallory", "password": "not-the-password" }""", Encoding.UTF8, "application/json"));

            using var dav    = new HttpRequestMessage(HttpMethod.Get, "dav/");
            dav.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("mallory:not-the-password")));
            using var basic  = await http.SendAsync(dav);

            Assert.That(signIn.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(basic. StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

            Assert.That(log.At(LogLevel.Warning), Is.EqualTo(new[] {
                                                      "Sign-in as 'mallory' from 127.0.0.1 failed: wrong login or password.",
                                                      "HTTP Basic as 'mallory' from 127.0.0.1 failed: wrong login or password."
                                                  }));

        }

        /// <summary>
        /// A body that stops coming - a byte of it a minute is the same - holds
        /// its connection no longer than the receive timeout, whether a handler
        /// reads it before anybody signed in (a sign-in), or nobody does (a
        /// status with a body): the server gives every body the hours of an
        /// upload, and these are no uploads.
        /// </summary>
        [TestCase("POST /api/v1/session",  "HTTP/1.1 408")]
        [TestCase("GET /api/v1/status",    "HTTP/1.1 200")]
        [TestCase("PUT /dav/a.txt",        "HTTP/1.1 401")]
        [CancelAfter(30000)]
        public async Task ABodyThatStopsComing_HoldsItsConnectionNoLongerThanTheReceiveTimeout(String Request, String Answer, CancellationToken CancellationToken)
        {

            await using var strict = await MimirServer.Start(new MimirServerOptions {
                                                                 FileSystem      = new VirtualFileSystem(new Accounts(null), new MountTable(null), _ => new MemoryStorage(), _ => new MemoryStorage()),
                                                                 ListenAddress   = IPvXAddress.Localhost,
                                                                 Port            = 0,
                                                                 ReceiveTimeout  = TimeSpan.FromSeconds(1)
                                                             });

            using var tcp   = new TcpClient(AddressFamily.InterNetwork);
            await tcp.ConnectAsync(System.Net.IPAddress.Loopback, strict.Port, CancellationToken);

            var stream      = tcp.GetStream();
            var watch       = System.Diagnostics.Stopwatch.StartNew();

            await stream.WriteAsync(Encoding.ASCII.GetBytes($"{Request} HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/json\r\nContent-Length: 1000\r\n\r\n{{\"lo"), CancellationToken);

            var answer      = new MemoryStream();
            var buffer      = new Byte[4096];
            Int32 read;

            try
            {
                while ((read = await stream.ReadAsync(buffer, CancellationToken)) > 0)
                    answer.Write(buffer, 0, read);
            }
            catch (IOException)
            {
                // Closed with a reset: the rest of the body was not read.
            }

            var text = Encoding.ASCII.GetString(answer.ToArray());

            Assert.Multiple(() => {
                Assert.That(text,           Does.StartWith(Answer), text);
                Assert.That(text,           Does.Contain("Connection: close").IgnoreCase, text);
                Assert.That(watch.Elapsed,  Is.LessThan(TimeSpan.FromSeconds(10)), "the connection was held");
            });

        }

        [Test]
        public async Task Status_SaysWhoTheServerIs()
        {

            using var response = await client.GetAsync("api/v1/status");

            Assert.That(response.StatusCode,                         Is.EqualTo(HttpStatusCode.OK));
            Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo("application/json"));

            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            Assert.That(json.RootElement.GetProperty("service").GetString(), Is.EqualTo("Test Mimir"));
            Assert.That(json.RootElement.GetProperty("version").GetString(), Is.EqualTo(MimirServer.Version));

        }

        [Test]
        public async Task Frontend_IsServed_WithItsPlaceholdersFilled()
        {

            using var response = await client.GetAsync("/");

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));

            var html = await response.Content.ReadAsStringAsync();

            Assert.That(html, Does.Contain("<div id=\"app\">"));
            Assert.That(html, Does.Contain("content=\"Test Mimir\""));
            Assert.That(html, Does.Contain($"content=\"v{MimirServer.Version}\""));
            Assert.That(html, Does.Not.Contain("{{"));

            Assert.That(response.Headers.GetValues("Content-Security-Policy").Single(), Does.Contain("script-src 'self'"));

        }

        [Test]
        public async Task PagesOfTheFrontend_AreServedTheSameStub()
        {

            using var response = await client.GetAsync("/some/deep/page");

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(await response.Content.ReadAsStringAsync(), Does.Contain("<div id=\"app\">"));

        }

        [TestCase("/files")]
        [TestCase("/files/home")]
        [TestCase("/files/photos/2026.jpg")]
        [TestCase("/files/backup/site.html")]
        [TestCase("/files/a%20b/v1.0.js")]
        public async Task FoldersOfTheBrowser_ArePages_WhateverTheyEndIn(String URL)
        {

            using var response = await client.GetAsync(URL);

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(await response.Content.ReadAsStringAsync(), Does.Contain("<div id=\"app\">"));

        }

        [Test]
        public async Task AMissingFileOfTheBundle_IsStillA404()
        {

            using var response = await client.GetAsync("/assets/app.0123456789abcdef.js");

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        }

        [Test]
        public async Task TheBundle_IsServed()
        {

            var html    = await client.GetStringAsync("/");
            var script  = System.Text.RegularExpressions.Regex.Match(html, "src=\"(/assets/[^\"]+\\.js)\"").Groups[1].Value;

            Assert.That(script, Is.Not.Empty, "index.html names no script");

            using var response = await client.GetAsync(script);

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(response.Headers.CacheControl?.ToString(), Does.Contain("immutable"));

        }

    }

}
