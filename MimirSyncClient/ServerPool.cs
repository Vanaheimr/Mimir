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
using System.Security.Cryptography;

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
    /// A server counts as down where it cannot be reached, does not answer in
    /// time, or a gateway in front of it answers 502 or 504. Every other
    /// answer - an error of Mimir's included - is its answer.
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
        }

        #endregion

        #region Data

        private readonly Lock                   padlock  = new();
        private readonly List<Member>           members  = [];
        private readonly AuthenticationHeaderValue authorization;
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
        /// The request, sent to the first server that is up - made anew for
        /// every server it is tried with - and the answer, with the server that
        /// gave it.
        /// </summary>
        /// <param name="Request">Makes the request for a server.</param>
        /// <param name="Completion">Whether the answer is read whole, or its headers only.</param>
        /// <param name="Wait">How long the server is asked to wait, beyond <see cref="RequestTimeout"/>.</param>
        /// <param name="CancellationToken">Stops it all.</param>
        public async Task<(SyncServer Server, HttpResponseMessage Response)> SendAsync(Func<SyncServer, HttpRequestMessage>  Request,
                                                                                       HttpCompletionOption                  Completion         = HttpCompletionOption.ResponseContentRead,
                                                                                       TimeSpan                              Wait               = default,
                                                                                       CancellationToken                     CancellationToken  = default)
        {

            var errors = new List<String>();

            foreach (var member in Candidates())
            {

                try
                {
                    return (member.Server, await SendAsync(member, Request(member.Server), Completion, Wait, CancellationToken).ConfigureAwait(false));
                }
                catch (ServerFailedException e)
                {
                    errors.Add($"{member.Server}: {e.Message}");
                }

            }

            throw new ServersUnavailableException("No server could be reached - " + String.Join("; ", errors));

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

            Member? member;

            lock (padlock)
                member = members.FirstOrDefault(member => member.Server == Server);

            if (member is null)
                throw new ArgumentException($"{Server} is none of the pool's servers.", nameof(Server));

            return await SendAsync(member, Request, Completion, Wait, CancellationToken).ConfigureAwait(false);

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

        private async Task<HttpResponseMessage> SendAsync(Member                Member,
                                                          HttpRequestMessage    Request,
                                                          HttpCompletionOption  Completion,
                                                          TimeSpan              Wait,
                                                          CancellationToken     CancellationToken)
        {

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

            return response;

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
                    member.Client?.Dispose();
        }

        #endregion

    }

}
