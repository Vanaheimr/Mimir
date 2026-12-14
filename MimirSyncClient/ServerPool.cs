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
using System.Net.Security;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir.SyncClient
{

    /// <summary>
    /// How one server of the pool is doing.
    /// </summary>
    /// <param name="Server">The server.</param>
    /// <param name="IsCurrent">Whether it is the one being talked to.</param>
    /// <param name="DownUntil">Until when it is passed over, where it was down last time.</param>
    /// <param name="Failures">How often in a row it could not be reached.</param>
    /// <param name="LastError">Why not, the last time.</param>
    public sealed record ServerStatus(SyncServer       Server,
                                      Boolean          IsCurrent,
                                      DateTimeOffset?  DownUntil,
                                      Int32            Failures,
                                      String?          LastError);


    /// <summary>
    /// The servers a client knows, the first the one it prefers: every
    /// request goes to the first one that is up, and a server that is down
    /// is passed over for a while - a little longer every time - and then
    /// asked first again.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A server counts as down where it cannot be reached, does not answer in
    /// time, or a gateway in front of it answers 502 or 504. Every other
    /// answer - an error of Mimir's included - is its answer.
    /// </para>
    /// <para>
    /// With a password, every request carries it, as HTTP Basic. With an
    /// SSH key, the pool signs in to each server when it first talks to it,
    /// and sends the session's token as a Bearer token from then on; a token
    /// the server does not take any more - it restarted, the session ran out -
    /// is replaced by a new sign-in, and the request sent once more. Where
    /// the server refuses the sign-in, its answer is the answer to the
    /// request: a 401 as for a wrong password.
    /// </para>
    /// <para>
    /// With a one-time password secret, every request carries a time-based
    /// one-time password made of it just before it goes out, as
    /// "Authorization: TOTP" - good for a minute and a half at most, wherever
    /// it ends up. Making them is up to the program, as signing with a key.
    /// </para>
    /// <para>
    /// A server of an ssh:// URL is talked to over the sync subsystem of its
    /// SSH: one channel, which <see cref="OpenChannel"/> of the program opens
    /// - and opens anew where it went. It stands in the same order as the
    /// others: down, it is passed over as they are.
    /// </para>
    /// </remarks>
    public sealed class ServerPool : IDisposable
    {

        #region (private class) Member

        private sealed class Member(SyncServer Server)
        {
            public SyncServer       Server     { get; } = Server;
            public HttpClient?      Client     { get; set; }
            public DateTimeOffset   DownUntil  { get; set; } = DateTimeOffset.MinValue;
            public Int32            Failures   { get; set; }
            public String?          LastError  { get; set; }
            public String?          Token      { get; set; }
            public DateTimeOffset   TokenUntil { get; set; }
            public SemaphoreSlim    SigningIn  { get; } = new (1, 1);
            public SyncConnection?  Connection { get; set; }
            public SemaphoreSlim    Connecting { get; } = new (1, 1);
        }

        #endregion

        #region Data

        private readonly Lock                   padlock  = new();
        private readonly List<Member>           members  = [];
        private readonly AuthenticationHeaderValue? authorization;
        private readonly SyncKey?               key;
        private readonly Func<String>?          totp;
        private readonly TimeProvider           clock;
        private          SyncServer?            current;

        #endregion

        #region Properties

        /// <summary>
        /// The servers, the preferred first.
        /// </summary>
        public IReadOnlyList<SyncServer> Servers
        {
            get
            {
                lock (padlock)
                    return [ .. members.Select(member => member.Server) ];
            }
        }

        /// <summary>
        /// The server that answered last.
        /// </summary>
        public SyncServer? Current
        {
            get
            {
                lock (padlock)
                    return current;
            }
        }

        /// <summary>
        /// The login the requests are made with.
        /// </summary>
        public String    Login            { get; }

        /// <summary>
        /// The SSH key the pool signs in with; null where it sends a password.
        /// </summary>
        public SyncKey?  Key              => key;

        /// <summary>
        /// Whether the pool signs in with one-time passwords.
        /// </summary>
        public Boolean   UsesTotp         => totp is not null;

        /// <summary>
        /// How long a server may take to accept a connection.
        /// </summary>
        public TimeSpan  ConnectTimeout   { get; init; } = TimeSpan.FromSeconds(5);

        /// <summary>
        /// How long a request may take until the answer begins - beyond the
        /// time it asks the server to wait for changes.
        /// </summary>
        public TimeSpan  RequestTimeout   { get; init; } = TimeSpan.FromSeconds(60);

        /// <summary>
        /// How long a server that was down is passed over at first; every time
        /// after twice as long, up to <see cref="RetryMax"/>.
        /// </summary>
        public TimeSpan  RetryMin         { get; init; } = TimeSpan.FromSeconds(5);

        /// <summary>
        /// How long a server that was down is passed over at most.
        /// </summary>
        public TimeSpan  RetryMax         { get; init; } = TimeSpan.FromMinutes(5);

        /// <summary>
        /// Opens the channel of the sync subsystem of a server of an ssh:// URL:
        /// the program's, which speaks SSH. Without, such servers are passed over.
        /// </summary>
        public SyncChannelOpener? OpenChannel { get; init; }

        #endregion

        #region Events

        /// <summary>
        /// Another server answers now than before: the one before, null at the
        /// first answer, and the one now.
        /// </summary>
        public event Action<SyncServer?, SyncServer>? Switched;

        #endregion

        #region Constructor(s)

        /// <summary>
        /// The servers, the preferred first, and the login and password for them.
        /// </summary>
        public ServerPool(IEnumerable<SyncServer>  Servers,
                          String                   Login,
                          String                   Password,
                          TimeProvider?            Clock = null)
        {

            this.Login          = Login;
            this.authorization  = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Login}:{Password}")));
            this.clock          = Clock ?? TimeProvider.System;

            foreach (var server in Servers)
                Add(server);

            if (members.Count == 0)
                throw new ArgumentException("A client needs at least one server.", nameof(Servers));

        }

        /// <summary>
        /// The servers, the preferred first, the login, and what makes the
        /// time-based one-time password of its secret for now - asked anew for
        /// every request.
        /// </summary>
        public ServerPool(IEnumerable<SyncServer>  Servers,
                          String                   Login,
                          Func<String>             Totp,
                          TimeProvider?            Clock = null)
        {

            this.Login  = Login;
            this.totp   = Totp;
            this.clock  = Clock ?? TimeProvider.System;

            foreach (var server in Servers)
                Add(server);

            if (members.Count == 0)
                throw new ArgumentException("A client needs at least one server.", nameof(Servers));

        }

        /// <summary>
        /// The servers, the preferred first, and the login and the SSH key it
        /// signs in to them with.
        /// </summary>
        public ServerPool(IEnumerable<SyncServer>  Servers,
                          String                   Login,
                          SyncKey                  Key,
                          TimeProvider?            Clock = null)
        {

            this.Login  = Login;
            this.key    = Key;
            this.clock  = Clock ?? TimeProvider.System;

            foreach (var server in Servers)
                Add(server);

            if (members.Count == 0)
                throw new ArgumentException("A client needs at least one server.", nameof(Servers));

        }

        #endregion


        #region Learn(Servers)

        /// <summary>
        /// More servers, as a server named them: those not known yet are added
        /// after the others. Whether any were new.
        /// </summary>
        public Boolean Learn(IEnumerable<SyncServer> Servers)
        {

            var learned = false;

            lock (padlock)
            {
                foreach (var server in Servers)
                {
                    if (!members.Any(member => member.Server.IsAt(server.Url)))
                    {
                        Add(server);
                        learned = true;
                    }
                }
            }

            return learned;

        }

        private void Add(SyncServer Server)
        {

            if (!members.Any(member => member.Server.IsAt(Server.Url)))
                members.Add(new Member(Server));

        }

        /// <summary>
        /// The HTTP client of a server, made when it is first needed - once
        /// the settings of the pool are what they will be.
        /// </summary>
        private HttpClient ClientOf(Member Member)
        {

            lock (padlock)
            {

                if (Member.Client is HttpClient made)
                    return made;

                var server  = Member.Server;
                var handler = new SocketsHttpHandler {
                                  ConnectTimeout            = ConnectTimeout,
                                  PooledConnectionLifetime  = TimeSpan.FromMinutes(5),
                                  AutomaticDecompression    = DecompressionMethods.None,
                                  AllowAutoRedirect         = false
                              };

                if (server.Certificate is String pin)
                    handler.SslOptions = new SslClientAuthenticationOptions {
                                             RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                                                 errors == SslPolicyErrors.None ||
                                                 (certificate is not null &&
                                                  Convert.ToHexStringLower(SHA256.HashData(certificate.GetRawCertData())) == pin)
                                         };

                var client = new HttpClient(handler, disposeHandler: true) {
                                 BaseAddress  = server.Url,
                                 Timeout      = Timeout.InfiniteTimeSpan
                             };

                if (authorization is not null)
                    client.DefaultRequestHeaders.Authorization = authorization;
                client.DefaultRequestHeaders.UserAgent.ParseAdd("MimirSyncClient/1.0");

                return Member.Client = client;

            }

        }

        #endregion

        #region Status()

        /// <summary>
        /// How every server is doing.
        /// </summary>
        public IReadOnlyList<ServerStatus> Status()
        {
            lock (padlock)
                return [ .. members.Select(member => new ServerStatus(member.Server,
                                                                      member.Server == current,
                                                                      member.DownUntil > clock.GetUtcNow() ? member.DownUntil : null,
                                                                      member.Failures,
                                                                      member.LastError)) ];
        }

        #endregion


        #region SendAsync(Request, Completion, Wait, CancellationToken)

        /// <summary>
        /// The request, sent to the first server that is up and speaks HTTP -
        /// made anew for every server it is tried with - and the answer, with
        /// the server that gave it.
        /// </summary>
        /// <param name="Request">Makes the request for a server.</param>
        /// <param name="Completion">Whether the answer is read whole, or its headers only.</param>
        /// <param name="Wait">How long the server is asked to wait, beyond <see cref="RequestTimeout"/>.</param>
        /// <param name="CancellationToken">Stops it all.</param>
        public Task<(SyncServer Server, HttpResponseMessage Response)> SendAsync(Func<SyncServer, HttpRequestMessage>  Request,
                                                                                 HttpCompletionOption                  Completion         = HttpCompletionOption.ResponseContentRead,
                                                                                 TimeSpan                              Wait               = default,
                                                                                 CancellationToken                     CancellationToken  = default)

            => UseAsync(async server => (server, await SendToServerAsync(server, () => Request(server), Completion, Wait, CancellationToken).ConfigureAwait(false)),
                        CancellationToken,
                        Where: server => !server.IsSsh);

        #endregion

        #region (internal) UseAsync(Attempt, CancellationToken)

        /// <summary>
        /// What the attempt gives with the first server that is up: one after
        /// the other, the preferred first, as long as each fails with a
        /// <see cref="ServerFailedException"/>.
        /// </summary>
        internal async Task<T> UseAsync<T>(Func<SyncServer, Task<T>>  Attempt,
                                           CancellationToken          CancellationToken,
                                           Func<SyncServer, Boolean>? Where = null)
        {

            var errors = new List<String>();

            foreach (var member in Candidates().Where(member => Where?.Invoke(member.Server) != false))
            {

                CancellationToken.ThrowIfCancellationRequested();

                try
                {

                    var result = await Attempt(member.Server).ConfigureAwait(false);

                    if (member.Server.IsSsh)
                        Up(member);

                    return result;

                }
                catch (ServerFailedException e)
                {

                    // Over HTTP, the server is marked down where it failed.
                    if (member.Server.IsSsh)
                        Down(member, e.Message);

                    errors.Add($"{member.Server}: {e.Message}");

                }
                catch (MimirApiException) when (member.Server.IsSsh)
                {
                    // It answered: it is up.
                    Up(member);
                    throw;
                }

            }

            throw new ServersUnavailableException("No server could be reached - " + String.Join("; ", errors));

        }

        #endregion

        #region (internal) SendToServerAsync(Server, Request, Completion, Wait, CancellationToken)

        /// <summary>
        /// The request, sent to the given server of an http(s):// URL - once
        /// more, with a new sign-in, where it did not take the token any more.
        /// </summary>
        internal async Task<HttpResponseMessage> SendToServerAsync(SyncServer                Server,
                                                                   Func<HttpRequestMessage>  Request,
                                                                   HttpCompletionOption      Completion,
                                                                   TimeSpan                  Wait,
                                                                   CancellationToken         CancellationToken)
        {

            var member = MemberOf(Server);

            var (response, stale) = await SendAsync(member, Request(), Completion, Wait, CancellationToken).ConfigureAwait(false);

            // The token it does not take any more is forgotten: once
            // more, with a new sign-in.
            if (stale)
            {
                response.Dispose();
                (response, _) = await SendAsync(member, Request(), Completion, Wait, CancellationToken).ConfigureAwait(false);
            }

            return response;

        }

        #endregion

        #region (internal) ConnectionOfAsync(Server, CancellationToken)

        /// <summary>
        /// The connection to the sync subsystem of a server of an ssh:// URL:
        /// the one there is, or a new one.
        /// </summary>
        internal async Task<SyncConnection> ConnectionOfAsync(SyncServer         Server,
                                                              CancellationToken  CancellationToken)
        {

            var member = MemberOf(Server);

            if (member.Connection is { IsOpen: true } open)
                return open;

            var opener = OpenChannel ?? throw new ServerFailedException(Server, "this program does not speak SSH");

            await member.Connecting.WaitAsync(CancellationToken).ConfigureAwait(false);

            try
            {

                if (member.Connection is { IsOpen: true } opened)
                    return opened;

                if (member.Connection is SyncConnection old)
                {
                    member.Connection = null;
                    await old.DisposeAsync().ConfigureAwait(false);
                }

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
                timeout.CancelAfter(ConnectTimeout + RequestTimeout);

                try
                {
                    return member.Connection = await SyncConnection.OpenAsync(Server, Login, opener, timeout.Token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not MimirApiException and not ServerFailedException &&
                                          !CancellationToken.IsCancellationRequested)
                {
                    throw new ServerFailedException(Server,
                                                    e is OperationCanceledException
                                                        ? "no SSH in time"
                                                        : e.InnerException?.Message ?? e.Message,
                                                    e);
                }

            }
            finally
            {
                member.Connecting.Release();
            }

        }

        #endregion

        #region (private) MemberOf(Server)

        private Member MemberOf(SyncServer Server)
        {
            lock (padlock)
                return members.FirstOrDefault(member => member.Server == Server)
                           ?? throw new ArgumentException($"{Server} is none of the pool's servers.", nameof(Server));
        }

        #endregion

        #region SendToAsync(Server, Request, Completion, Wait, CancellationToken)

        /// <summary>
        /// The request, sent to the given server only - for what lives on one
        /// server alone, such as an upload in pieces. Throws a
        /// <see cref="ServerFailedException"/> where it is down.
        /// </summary>
        public async Task<HttpResponseMessage> SendToAsync(SyncServer            Server,
                                                           HttpRequestMessage    Request,
                                                           HttpCompletionOption  Completion         = HttpCompletionOption.ResponseContentRead,
                                                           TimeSpan              Wait               = default,
                                                           CancellationToken     CancellationToken  = default)
        {

            return (await SendAsync(MemberOf(Server), Request, Completion, Wait, CancellationToken).ConfigureAwait(false)).Response;

        }

        #endregion

        #region Failed(Server, Error)

        /// <summary>
        /// The server failed while its answer was read: it is passed over for a while.
        /// </summary>
        public void Failed(SyncServer  Server,
                           String      Error)
        {

            Member? member;

            lock (padlock)
                member = members.FirstOrDefault(member => member.Server == Server);

            if (member is not null)
                Down(member, Error);

        }

        #endregion


        #region (private) Candidates()

        /// <summary>
        /// The servers to try, in this order: those that are not passed over,
        /// the preferred first; then those that are, the soonest back first -
        /// so that a request still goes out where every server seems down.
        /// </summary>
        private IReadOnlyList<Member> Candidates()
        {

            var now = clock.GetUtcNow();

            lock (padlock)
                return [ .. members.Where  (member => member.DownUntil <= now),
                         .. members.Where  (member => member.DownUntil >  now).
                                    OrderBy(member => member.DownUntil) ];

        }

        #endregion

        #region (private) SendAsync(Member, Request, Completion, Wait, CancellationToken)

        /// <summary>
        /// The answer of the server, and whether it did not take the token it
        /// was sent - which is forgotten then.
        /// </summary>
        private async Task<(HttpResponseMessage Response, Boolean Stale)> SendAsync(Member                Member,
                                                                                    HttpRequestMessage    Request,
                                                                                    HttpCompletionOption  Completion,
                                                                                    TimeSpan              Wait,
                                                                                    CancellationToken     CancellationToken)
        {

            String? token = null;

            if (key is not null)
            {

                HttpResponseMessage? refused;

                try
                {
                    (token, refused) = await TokenOfAsync(Member, CancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    Request.Dispose();
                    throw;
                }

                if (refused is not null)
                {
                    Request.Dispose();
                    Up(Member);
                    return (refused, false);
                }

                Request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            }

            else if (totp is not null)
                Request.Headers.TryAddWithoutValidation("Authorization",
                                                        $"TOTP login=\"{Convert.ToBase64String(Encoding.UTF8.GetBytes(Login))}\", " +
                                                        $"totp=\"{Convert.ToBase64String(Encoding.UTF8.GetBytes(totp()))}\"");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
            timeout.CancelAfter(RequestTimeout + Wait);

            HttpResponseMessage response;

            try
            {
                response = await ClientOf(Member).SendAsync(Request, Completion, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is HttpRequestException or IOException ||
                                      (e is OperationCanceledException && !CancellationToken.IsCancellationRequested))
            {

                var why = e is OperationCanceledException
                              ? "no answer in time"
                              : e.InnerException?.Message ?? e.Message;

                Down(Member, why);

                throw new ServerFailedException(Member.Server, why, e);

            }
            finally
            {
                Request.Dispose();
            }

            if (response.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout)
            {

                var why = $"{(Int32) response.StatusCode} {response.ReasonPhrase} from a gateway in front of it";

                response.Dispose();
                Down(Member, why);

                throw new ServerFailedException(Member.Server, why);

            }

            Up(Member);

            if (token is not null && response.StatusCode == HttpStatusCode.Unauthorized)
            {
                lock (padlock)
                    if (Member.Token == token)
                        Member.Token = null;
                return (response, true);
            }

            return (response, false);

        }

        #endregion

        #region (private) TokenOfAsync(Member, CancellationToken)

        /// <summary>
        /// The token of the session with the server - signed in for, where
        /// there is none, or it is about to run out - or the answer of the
        /// server that refused the sign-in.
        /// </summary>
        private async Task<(String? Token, HttpResponseMessage? Refused)> TokenOfAsync(Member             Member,
                                                                                         CancellationToken  CancellationToken)
        {

            await Member.SigningIn.WaitAsync(CancellationToken).ConfigureAwait(false);

            try
            {

                lock (padlock)
                    if (Member.Token is String known && Member.TokenUntil > clock.GetUtcNow() + TimeSpan.FromMinutes(1))
                        return (known, null);

                var challengeResponse = await SignInStepAsync(Member, "api/v1/session/challenge", new JsonObject(), CancellationToken).ConfigureAwait(false);

                if (!challengeResponse.IsSuccessStatusCode)
                    return (null, challengeResponse);

                String challenge;

                using (challengeResponse)
                {
                    using var json = JsonDocument.Parse(await challengeResponse.Content.ReadAsByteArrayAsync(CancellationToken).ConfigureAwait(false));
                    challenge = json.RootElement.GetProperty("challenge").GetString()!;
                }

                var signature = await key!.SignAsync(SyncKey.SignInData(Login, challenge), CancellationToken).ConfigureAwait(false);

                var signInResponse = await SignInStepAsync(Member,
                                                           "api/v1/session/key",
                                                           new JsonObject {
                                                               ["login"]      = Login,
                                                               ["challenge"]  = challenge,
                                                               ["publicKey"]  = key.PublicKey,
                                                               ["signature"]  = Convert.ToBase64String(signature)
                                                           },
                                                           CancellationToken).ConfigureAwait(false);

                if (!signInResponse.IsSuccessStatusCode)
                    return (null, signInResponse);

                using (signInResponse)
                {

                    using var json = JsonDocument.Parse(await signInResponse.Content.ReadAsByteArrayAsync(CancellationToken).ConfigureAwait(false));

                    var token   = json.RootElement.GetProperty("token").GetString()!;
                    var expires = json.RootElement.TryGetProperty("expires", out var until) && until.TryGetDateTimeOffset(out var parsed)
                                      ? parsed
                                      : clock.GetUtcNow() + TimeSpan.FromHours(1);

                    lock (padlock)
                    {
                        Member.Token       = token;
                        Member.TokenUntil  = expires;
                    }

                    return (token, null);

                }

            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                throw new MimirApiException(HttpStatusCode.BadGateway, null, $"{Member.Server} signed in in a way this client does not know: {e.Message}");
            }
            finally
            {
                Member.SigningIn.Release();
            }

        }

        /// <summary>
        /// One request of the sign-in - down where the server cannot be reached.
        /// </summary>
        private async Task<HttpResponseMessage> SignInStepAsync(Member             Member,
                                                                String             Path,
                                                                JsonObject         Body,
                                                                CancellationToken  CancellationToken)
        {

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
            timeout.CancelAfter(RequestTimeout);

            try
            {
                return await ClientOf(Member).PostAsJsonAsync(Path, Body, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is HttpRequestException or IOException ||
                                      (e is OperationCanceledException && !CancellationToken.IsCancellationRequested))
            {

                var why = e is OperationCanceledException
                              ? "no answer in time"
                              : e.InnerException?.Message ?? e.Message;

                Down(Member, why);

                throw new ServerFailedException(Member.Server, why, e);

            }

        }

        #endregion

        #region (private) Up(Member) / Down(Member, Error)

        private void Up(Member Member)
        {

            SyncServer? before;
            Boolean     switched;

            lock (padlock)
            {
                Member.Failures   = 0;
                Member.DownUntil  = DateTimeOffset.MinValue;
                Member.LastError  = null;
                before            = current;
                switched          = current != Member.Server;
                current           = Member.Server;
            }

            if (switched)
                Switched?.Invoke(before, Member.Server);

        }

        private void Down(Member  Member,
                          String  Error)
        {
            lock (padlock)
            {
                Member.Failures++;
                Member.LastError  = Error;
                Member.DownUntil  = clock.GetUtcNow() + TimeSpan.FromTicks(Math.Min(RetryMax.Ticks,
                                                                                    RetryMin.Ticks * (1L << Math.Min(Member.Failures - 1, 20))));
            }
        }

        #endregion


        #region Dispose()

        public void Dispose()
        {
            lock (padlock)
                foreach (var member in members)
                {
                    member.Client?.Dispose();
                    member.SigningIn.Dispose();
                    if (member.Connection is SyncConnection connection)
                        _ = connection.DisposeAsync().AsTask();
                }
        }

        #endregion

    }

}
