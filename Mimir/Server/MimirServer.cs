/*
 * Copyright (c) 2010-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of Vanaheimr Mimir <https://www.github.com/Vanaheimr/Mimir>
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

#region Usings

using System.Text;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// What a Mimir server is started with.
    /// </summary>
    public sealed class MimirServerOptions
    {

        /// <summary>
        /// The virtual file system it serves.
        /// </summary>
        public required VirtualFileSystem  FileSystem          { get; init; }

        /// <summary>
        /// The address the HTTP port is bound on: every IPv4 and IPv6 address by default.
        /// </summary>
        public IPAddress                   ListenAddress       { get; init; } = IPvXAddress.Any;

        /// <summary>
        /// The HTTP port; 0 for one the operating system picks - in the tests.
        /// </summary>
        public UInt16                      Port                { get; init; } = 8443;

        /// <summary>
        /// The certificate for TLS; null for plain HTTP, behind a reverse proxy
        /// that speaks TLS for it.
        /// </summary>
        public X509Certificate2?           Certificate         { get; init; }

        /// <summary>
        /// Where the frontend is served from: null for the bundle built into
        /// this library, a directory - the webpack output - while working on it.
        /// </summary>
        public String?                     FrontendDirectory   { get; init; }

        /// <summary>
        /// The name the server gives itself, in its HTTP headers and to the frontend.
        /// </summary>
        public String                      ServerName          { get; init; } = "Mimir";

        /// <summary>
        /// Where it says what it does.
        /// </summary>
        public ILogger                     Logger              { get; init; } = NullLogger.Instance;

    }


    /// <summary>
    /// A running Mimir server: the web frontend and its JSON API over HTTP(S),
    /// in front of the virtual file system.
    /// </summary>
    /// <remarks>
    /// The frontend is a single-page application, built by webpack and
    /// embedded into this library as manifest resources (see Mimir.csproj); it
    /// is served for every path the API does not claim. The API lives below
    /// "/api", in an HTTPAPI of its own, which Hermod asks first.
    /// </remarks>
    public sealed class MimirServer : IAsyncDisposable
    {

        #region Data

        /// <summary>
        /// The common prefix of the embedded frontend bundle's resource names.
        /// </summary>
        public const String HTTPRoot = "org.GraphDefined.Vanaheimr.Mimir.HTTPRoot.";

        /// <summary>
        /// Where the JSON API is.
        /// </summary>
        public static readonly HTTPPath APIRoot = HTTPPath.Parse("/api");

        private readonly DateTimeOffset startedAt = DateTimeOffset.UtcNow;

        #endregion

        #region Properties

        /// <summary>
        /// What the server was started with.
        /// </summary>
        public MimirServerOptions    Options       { get; }

        /// <summary>
        /// The virtual file system it serves.
        /// </summary>
        public VirtualFileSystem     FileSystem
            => Options.FileSystem;

        /// <summary>
        /// The HTTP server.
        /// </summary>
        public HTTPServer            HTTPServer    { get; }

        /// <summary>
        /// The port the HTTP server listens on - the one the operating system
        /// picked, where it was asked for port 0.
        /// </summary>
        public UInt16                Port
            => HTTPServer.TCPPort.ToUInt16();

        /// <summary>
        /// Whether it speaks TLS.
        /// </summary>
        public Boolean               UsesTLS
            => Options.Certificate is not null;

        /// <summary>
        /// Where the frontend comes from, as a person reads it.
        /// </summary>
        public String                Frontend      { get; }

        /// <summary>
        /// The version of this library.
        /// </summary>
        public static String         Version
            => typeof(MimirServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

        #endregion

        #region Constructor(s)

        private MimirServer(MimirServerOptions  Options,
                            HTTPServer          HTTPServer,
                            String              Frontend)
        {

            this.Options     = Options;
            this.HTTPServer  = HTTPServer;
            this.Frontend    = Frontend;

        }

        #endregion


        #region (static) Start(Options)

        /// <summary>
        /// A server, started with the given options.
        /// </summary>
        public static async Task<MimirServer> Start(MimirServerOptions Options)
        {

            #region The frontend: built in, or from a directory

            IStaticContentSource content;

            if (Options.FrontendDirectory is not null)
                content = new FileSystemContentSource(Options.FrontendDirectory);

            else
            {

                var embedded = new EmbeddedContentSource(HTTPRoot, typeof(MimirServer).Assembly);

                if (embedded.Count == 0)
                    throw new InvalidOperationException($"No frontend is built into {typeof(MimirServer).Assembly.GetName().Name}: " +
                                                         "it was built with -p:SkipFrontendBuild=true and no Frontend/dist. " +
                                                         "Build it again without that, or give a frontend directory.");

                content = embedded;

            }

            #endregion

            var certificate  = Options.Certificate;

            var httpServer   = await HTTPServer.StartNew(
                                         Options.ListenAddress,
                                         IPPort.Parse(Options.Port),
                                         HTTPServerName:             Options.ServerName,
                                         ServerCertificateSelector:  certificate is not null
                                                                         ? (tcpServer, tcpClient) => certificate
                                                                         : null
                                     ).ConfigureAwait(false);

            var server       = new MimirServer(Options, httpServer, content.Description);

            server.MapAPI();
            server.MapFrontend(content);

            Options.Logger.Log(LogLevel.Info, $"HTTP{(certificate is not null ? "S" : "")} on port {server.Port}, frontend from {content.Description}");

            return server;

        }

        #endregion


        #region (private) MapAPI()

        private void MapAPI()
        {

            var api = HTTPServer.AddHTTPAPI(APIRoot);

            api.AddHandler(HTTPPath.Root + "v1/status",
                           GetStatus,
                           HTTPMethod.GET);

        }

        #endregion

        #region (private) GetStatus(Request)

        /// <summary>
        /// Who the server is - for the frontend's first look, and for anybody
        /// who wants to know whether it is up. Says nothing about logins or
        /// mounts: it is asked before anybody signed in.
        /// </summary>
        private Task<HTTPResponse> GetStatus(HTTPRequest Request)

            => Task.FromResult(
                   JSONResponse(
                       Request,
                       HTTPStatusCode.OK,
                       new JObject(
                           new JProperty("service",    Options.ServerName),
                           new JProperty("version",    Version),
                           new JProperty("hermod",     typeof(HTTPServer).Assembly.GetName().Version?.ToString(3)),
                           new JProperty("startedAt",  startedAt.ToString("o")),
                           new JProperty("timestamp",  DateTimeOffset.UtcNow.ToString("o"))
                       )
                   )
               );

        #endregion

        #region (private) MapFrontend(Content)

        private void MapFrontend(IStaticContentSource Content)
        {

            var web = HTTPServer.AddHTTPAPI();

            web.MapSinglePageApplication(
                Content,
                new SinglePageAppOptions {

                    IndexTransform   = html => html.Replace("{{ServerVersion}}", $"v{Version}",                                  StringComparison.Ordinal).
                                                    Replace("{{ServerName}}",    Options.ServerName,                             StringComparison.Ordinal).
                                                    Replace("{{DevMode}}",       Options.FrontendDirectory is not null ? "true" : "false", StringComparison.Ordinal),

                    SecurityHeaders  = SecurityHeaderOptions.Default with {

                                           // Nothing from anywhere else: no foreign scripts,
                                           // styles, fonts, frames or connections. Pictures
                                           // may be data: and blob: URLs as well, for the
                                           // previews of files the page makes itself.
                                           ContentSecurityPolicy    = "default-src 'self'; script-src 'self'; style-src 'self'; " +
                                                                      "img-src 'self' data: blob:; font-src 'self'; connect-src 'self'; " +
                                                                      "object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'",

                                           // HSTS only makes sense, and is only honoured, over TLS.
                                           StrictTransportSecurity  = UsesTLS
                                                                          ? SecurityHeaderOptions.DefaultStrictTransportSecurity
                                                                          : null

                                       }

                }
            );

        }

        #endregion

        #region (private static) JSONResponse(Request, StatusCode, JSON)

        private static HTTPResponse JSONResponse(HTTPRequest     Request,
                                                 HTTPStatusCode  StatusCode,
                                                 JToken          JSON)

            => new HTTPResponse.Builder(Request) {
                   HTTPStatusCode  = StatusCode,
                   ContentType     = HTTPContentType.Application.JSON_UTF8,
                   Content         = Encoding.UTF8.GetBytes(JSON.ToString(Formatting.None)),
                   CacheControl    = "no-store"
               }.WithCommonSecurityHeaders().AsImmutable;

        #endregion


        #region DisposeAsync()

        /// <summary>
        /// The server stopped.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            await HTTPServer.Stop().ConfigureAwait(false);
        }

        #endregion

    }

}
