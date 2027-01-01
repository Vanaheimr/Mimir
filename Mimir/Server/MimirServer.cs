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
        /// The certificate with the intermediates that lead to it, asked anew
        /// at every TLS handshake - one that is renewed under the running
        /// server, from an ACME certificate authority. Where it gives none,
        /// <see cref="Certificate"/> is shown; it needs one as well.
        /// </summary>
        public Func<ServerCertificateChain?>?  CertificateChain  { get; init; }

        /// <summary>
        /// What answers the tls-alpn-01 validations of an ACME certificate
        /// authority on the server's own port (RFC 8737): a handshake that
        /// offers acme-tls/1 is its, every other one the server's.
        /// </summary>
        public Hermod.ACME.TLSALPN01ChallengeResponder?  TLSALPN01Responder  { get; init; }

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

        /// <summary>
        /// How long a browser stays signed in without being used.
        /// </summary>
        public TimeSpan                    SessionIdleTimeout  { get; init; } = TimeSpan.FromHours(12);

        /// <summary>
        /// How long a browser stays signed in at most, however much it is used.
        /// </summary>
        public TimeSpan                    SessionMaxAge       { get; init; } = TimeSpan.FromDays(30);

        /// <summary>
        /// The largest file that may be uploaded; null for Hermod's limit, 4 GiB.
        /// </summary>
        public UInt64?                     MaxUploadSize       { get; init; }

        /// <summary>
        /// How long one upload may take, all of it. Hermod's default is the
        /// receive timeout - 30 seconds for the whole body, which no large file
        /// makes over an ordinary line.
        /// </summary>
        public TimeSpan                    UploadTimeout       { get; init; } = TimeSpan.FromHours(12);

        /// <summary>
        /// How long a client may take for what is no upload: a request's
        /// header, the wait for the next request on a kept-alive connection,
        /// the JSON of a sign-in, and the rest of a body nobody reads - which
        /// is thrown away within this time or ends the connection. Only an
        /// upload, by somebody signed in, gets <see cref="UploadTimeout"/>.
        /// </summary>
        public TimeSpan                    ReceiveTimeout      { get; init; } = TimeSpan.FromSeconds(30);

        /// <summary>
        /// How many connections one address may have open at once - an IPv6
        /// address counted by its /64, which its host picks any of at will -;
        /// null for no limit but Hermod's 8192 for all of them together. Without
        /// it, one address could hold all 8192 and lock everybody else out. A
        /// browser opens six at most to one server, so 100 leave room for a
        /// dozen or so behind one NAT.
        /// </summary>
        public UInt32?                     MaxConnectionsPerAddress  { get; init; } = DefaultMaxConnectionsPerAddress;

        /// <summary>
        /// The default of <see cref="MaxConnectionsPerAddress"/>.
        /// </summary>
        public const UInt32                DefaultMaxConnectionsPerAddress  = 100;

        /// <summary>
        /// How long an upload sent in pieces waits for its next piece before
        /// it is given up, and what arrived of it thrown away.
        /// </summary>
        public TimeSpan                    UploadIdleTimeout   { get; init; } = TimeSpan.FromHours(24);

        /// <summary>
        /// How many uploads in pieces one login may have going on at once.
        /// </summary>
        public Int32                       MaxUploadsPerLogin  { get; init; } = 32;

        /// <summary>
        /// What time it is - the system's, but for tests.
        /// </summary>
        public TimeProvider?               Clock               { get; init; }

        /// <summary>
        /// The brake on guessing passwords, one-time passwords and secrets: one
        /// of its own unless given - the same as the SSH server's, so that
        /// guesses over one count over the other.
        /// </summary>
        public LoginThrottle?              Throttle            { get; init; }

        /// <summary>
        /// The links for people without a login: none, and kept in memory
        /// only, unless given.
        /// </summary>
        public Shares                      Shares              { get; init; } = new (null);

        /// <summary>
        /// The replication with other servers, which their requests are for;
        /// null for none.
        /// </summary>
        public Replicator?                 Replication         { get; init; }

        /// <summary>
        /// The SSH keys of the logins, for signing in to the API with a key
        /// (POST /api/v1/session/key); where null, those of
        /// <see cref="Replication"/>, and without either no sign-in with a key.
        /// </summary>
        public SshKeys?                    SshKeys             { get; init; }

        /// <summary>
        /// The one-time password secrets of the logins, for "Authorization:
        /// TOTP"; where null, those of <see cref="Replication"/>, and without
        /// either no one-time passwords.
        /// </summary>
        public TotpSecrets?                Totp                { get; init; }

        /// <summary>
        /// The passkeys of the logins, to sign in to the frontend with; null
        /// for those the replication keeps, or none.
        /// </summary>
        public Passkeys?                   Passkeys            { get; init; }

        /// <summary>
        /// The domain new passkeys are for; null for the host name they are
        /// made at. Servers that replicate need a domain they are all below -
        /// "example.org" for files-a.example.org and files-b.example.org - for
        /// a passkey to work at each of them.
        /// </summary>
        public String?                     PasskeyDomain       { get; init; }

        /// <summary>
        /// Who administers the server in the browser, and what they may do
        /// there; null for nobody.
        /// </summary>
        public Administration?             Administration      { get; init; }

    }


    /// <summary>
    /// A running Mimir server: the web frontend and its JSON API over HTTP(S),
    /// in front of the virtual file system.
    /// </summary>
    /// <remarks>
    /// The frontend is a single-page application, built by webpack and
    /// embedded into this library as manifest resources (see Mimir.csproj); it
    /// is served for every path the API does not claim. The API lives below
    /// "/api", in an HTTPAPI of its own, which Hermod asks first; signing in
    /// is in MimirServer.Session.cs, the files in MimirServer.Files.cs.
    /// </remarks>
    public sealed partial class MimirServer : IAsyncDisposable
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

        private readonly DateTimeOffset  startedAt  = DateTimeOffset.UtcNow;
        private readonly LoginThrottle   throttle;
        private readonly ITimer          versionsSweeper;

        #endregion

        #region Properties

        /// <summary>
        /// The brake on guessing passwords and secrets at this server - to give
        /// the SSH server as well, so that guesses over one count over the other.
        /// </summary>
        public LoginThrottle Throttle
            => throttle;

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
        /// The browsers signed in.
        /// </summary>
        public SessionStore          Sessions      { get; }

        /// <summary>
        /// The uploads in pieces going on.
        /// </summary>
        internal UploadTable         Uploads       { get; }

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
            this.Sessions    = new SessionStore(Options.SessionIdleTimeout, Options.SessionMaxAge, Options.Clock);
            this.throttle    = Options.Throttle ?? new LoginThrottle(Options.Clock);
            this.Uploads     = new UploadTable(Options.UploadIdleTimeout, Options.Clock);

            // A passkey taken from a login - here, or at another server - ends
            // the sessions it began.
            if (PasskeysForSignIn is Passkeys passkeys)
                passkeys.Changed += PasskeysChanged;

            // What is kept, and for how long: looked at soon after the start,
            // and every hour.
            this.versionsSweeper = (Options.Clock ?? TimeProvider.System).CreateTimer(
                                       _ => _ = SweepVersions(),
                                       null,
                                       TimeSpan.FromMinutes(1),
                                       TimeSpan.FromHours(1)
                                   );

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
                                                         "it was built with -p:WithoutFrontend=true, or -p:SkipFrontendBuild=true and no Frontend/dist. " +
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
                                                                         : null,
                                         ReceiveTimeout:             Options.ReceiveTimeout,
                                         MaxHTTPBodySize:            Options.MaxUploadSize,
                                         BodyReadTimeout:            Options.UploadTimeout
                                     ).ConfigureAwait(false);

            // Set as soon as the server listens, as the certificate chain below is:
            // a connection it takes before this line is not counted.
            httpServer.MaxConnectionsPerAddress = Options.MaxConnectionsPerAddress;

            if (certificate is not null && Options.CertificateChain is Func<ServerCertificateChain?> chain)
                httpServer.ServerCertificateChainSelector = (tcpServer, tcpClient) => chain();

            if (certificate is not null && Options.TLSALPN01Responder is not null)
                httpServer.TLSALPN01Responder = Options.TLSALPN01Responder;

            var server       = new MimirServer(Options, httpServer, content.Description);

            server.MapAPI();
            server.MapWebDAV();
            server.MapFrontend(content);

            Options.Logger.Log(LogLevel.Info, $"HTTP{(certificate is not null ? "S" : "")} on port {server.Port}, frontend from {content.Description}");

            return server;

        }

        #endregion


        #region (private) MapAPI()

        private void MapAPI()
        {

            // What Hermod refuses before any handler sees it - an encoded '/'
            // or '\' in a segment, a control character - is answered below
            // /api in the API's own JSON error, like every other error there.
            HTTPServer.FormatRefusal = RefusalJSON;

            // "copy%20of.txt" is a name, and is sent as "copy%2520of.txt".
            HTTPServer.MayContainPercentTriplets = HasNamesInIt;

            var api = HTTPServer.AddHTTPAPI(APIRoot);

            api.AddHandler(HTTPPath.Root + "v1/status",
                           GetStatus,
                           HTTPMethod.GET);

            MapSession(api);
            MapFiles  (api);
            MapVersions(api);
            MapPasskeys(api);
            MapAdministration(api);
            MapShares (api);
            MapDrops  (api);
            MapSync   (api);
            MapFeed   (api);
            MapReplication(api);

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
                           new JProperty("passkeys",   PasskeysForSignIn is not null && Settings(Request) is not null),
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

            var spa = web.MapSinglePageApplication(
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

            // The file browser shows the folder /photos/2026.jpg at
            // /files/photos/2026.jpg - a URL Hermod would take for a picture
            // of the bundle, and answer with 404 on a reload. Below /files
            // every URL is a page: the handler sees no "path" parameter here,
            // and so hands out the stub.
            //
            // The same for the page of a link, /s/{token}/photos/2026.jpg, and
            // the list of a login's links.
            foreach (var method in new[] { HTTPMethod.GET, HTTPMethod.HEAD })
            {
                web.AddHandler(HTTPPath.Root + "files",                    spa.HandleAsync, HTTPMethod: method);
                web.AddHandler(HTTPPath.Root + "files/{folder..}",         spa.HandleAsync, HTTPMethod: method);
                web.AddHandler(HTTPPath.Root + "s/{token}",                spa.HandleAsync, HTTPMethod: method);
                web.AddHandler(HTTPPath.Root + "s/{token}/{folder..}",     spa.HandleAsync, HTTPMethod: method);
                web.AddHandler(HTTPPath.Root + "shares",                   spa.HandleAsync, HTTPMethod: method);
                web.AddHandler(HTTPPath.Root + "trash",                    spa.HandleAsync, HTTPMethod: method);
                web.AddHandler(HTTPPath.Root + "account",                  spa.HandleAsync, HTTPMethod: method);
                web.AddHandler(HTTPPath.Root + "admin",                    spa.HandleAsync, HTTPMethod: method);
            }

        }

        #endregion

        #region (private static) JSONResponse(Request, StatusCode, JSON, Decorate = null)

        private static HTTPResponse JSONResponse(HTTPRequest                    Request,
                                                 HTTPStatusCode                 StatusCode,
                                                 JToken                         JSON,
                                                 Action<HTTPResponse.Builder>?  Decorate   = null)
        {

            var response = new HTTPResponse.Builder(Request) {
                               HTTPStatusCode  = StatusCode,
                               ContentType     = HTTPContentType.Application.JSON_UTF8,
                               Content         = Encoding.UTF8.GetBytes(JSON.ToString(Formatting.None)),
                               CacheControl    = "no-store"
                           }.WithCommonSecurityHeaders();

            Decorate?.Invoke(response);

            return response.AsImmutable;

        }

        #endregion

        #region (private static) Error(Request, StatusCode, Error, Message, Decorate = null)

        /// <summary>
        /// What went wrong, as the frontend reads it: {"error": "...", "message": "..."}.
        /// </summary>
        private static HTTPResponse Error(HTTPRequest                    Request,
                                          HTTPStatusCode                 StatusCode,
                                          String                         Error,
                                          String                         Message,
                                          Action<HTTPResponse.Builder>?  Decorate   = null)

            => JSONResponse(Request,
                            StatusCode,
                            new JObject(
                                new JProperty("error",    Error),
                                new JProperty("message",  Message)
                            ),
                            Decorate);

        #endregion

        #region (private static) HasNamesInIt(Path)

        /// <summary>
        /// Whether the path of a request may name a file or a directory: one of the
        /// API, of WebDAV, or of a page that shows a directory or a link. Hermod
        /// refuses a '%' and two hex digits in a decoded segment elsewhere, for fear
        /// of a second decoding. Here every segment is decoded exactly once, from
        /// the request-target as it was sent - and has to stay that way.
        /// </summary>
        private static Boolean HasNamesInIt(String Path)

            => Path.StartsWith($"{APIRoot}/",    StringComparison.Ordinal) ||
               Path.StartsWith($"{WebDAVRoot}/", StringComparison.Ordinal) ||
               Path.StartsWith("/files/",        StringComparison.Ordinal) ||
               Path.StartsWith("/s/",            StringComparison.Ordinal);

        #endregion

        #region (private static) RefusalJSON(RequestTarget, StatusCode, Description)

        /// <summary>
        /// The JSON error for a request Hermod refused while it read it, where
        /// it was one for the API; null leaves Hermod's plain text to the rest.
        /// </summary>
        private static (HTTPContentType, Byte[])? RefusalJSON(String?         RequestTarget,
                                                               HTTPStatusCode  StatusCode,
                                                               String          Description)
        {

            var api = APIRoot.ToString();

            if (RequestTarget is null ||
                !RequestTarget.StartsWith(api, StringComparison.Ordinal) ||
                (RequestTarget.Length > api.Length && RequestTarget[api.Length] is not ('/' or '?')))
                return null;

            var error = Description.Contains("request-target", StringComparison.OrdinalIgnoreCase)
                            ? VirtualFileSystemError.InvalidPath.ToString()
                            : StatusCode.Name.Replace(" ", "").Replace("-", "");

            return (HTTPContentType.Application.JSON_UTF8,
                    Encoding.UTF8.GetBytes(new JObject(
                        new JProperty("error",    error),
                        new JProperty("message",  Description)
                    ).ToString(Formatting.None)));

        }

        #endregion

        #region (private static) NoContent(Request, Decorate = null)

        private static HTTPResponse NoContent(HTTPRequest                    Request,
                                              Action<HTTPResponse.Builder>?  Decorate   = null)
        {

            var response = new HTTPResponse.Builder(Request) {
                               HTTPStatusCode  = HTTPStatusCode.NoContent,
                               CacheControl    = "no-store"
                           }.WithCommonSecurityHeaders();

            Decorate?.Invoke(response);

            return response.AsImmutable;

        }

        #endregion

        #region (private) ReadJSON(Request)

        /// <summary>
        /// The JSON object a request carries, or null for none or anything else.
        /// </summary>
        /// <remarks>
        /// Within <see cref="MimirServerOptions.ReceiveTimeout"/>, not the
        /// <see cref="MimirServerOptions.UploadTimeout"/> the server gives every
        /// body: a sign-in is read before anybody is signed in, and a client
        /// that sent it a byte a minute held its connection for hours. A body
        /// that does not come in time is a 408, and the connection ends.
        /// </remarks>
        /// <exception cref="HTTPReadTimeoutException">The body did not come in time.</exception>
        private async Task<JObject?> ReadJSON(HTTPRequest Request)
        {

            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(Request.CancellationToken))
            {

                timeout.CancelAfter(Options.ReceiveTimeout);

                await Request.TryReadHTTPBodyStreamAsync(timeout.Token).ConfigureAwait(false);

                if (timeout.IsCancellationRequested && !Request.CancellationToken.IsCancellationRequested)
                    throw new HTTPReadTimeoutException(Options.ReceiveTimeout);

            }

            try
            {
                return Request.HTTPBodyAsUTF8String is String text && text.Length > 0
                           ? JObject.Parse(text)
                           : null;
            }
            catch (JsonException)
            {
                return null;
            }

        }

        #endregion


        #region (private) SweepVersions()

        private Int32 sweeping;

        private async Task SweepVersions()
        {

            if (Interlocked.Exchange(ref sweeping, 1) == 1)
                return;

            try
            {
                await FileSystem.Versions.SweepAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Options.Logger.Log(LogLevel.Warning, $"Old versions and trash could not be looked through: {e.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref sweeping, 0);
            }

        }

        #endregion

        #region DisposeAsync()

        /// <summary>
        /// The server stopped.
        /// </summary>
        public async ValueTask DisposeAsync()
        {

            if (PasskeysForSignIn is Passkeys passkeys)
                passkeys.Changed -= PasskeysChanged;

            await versionsSweeper.DisposeAsync().ConfigureAwait(false);
            await HTTPServer.Stop().ConfigureAwait(false);
            await Uploads.DisposeAsync().ConfigureAwait(false);
        }

        #endregion

    }

}
