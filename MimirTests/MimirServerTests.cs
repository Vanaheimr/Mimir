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
