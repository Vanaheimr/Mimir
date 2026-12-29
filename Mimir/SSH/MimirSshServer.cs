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

using System.Collections.Concurrent;

using org.GraphDefined.Vanaheimr.Illias;

using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.SSH;
using org.GraphDefined.Vanaheimr.Hermod.SSH.Server;
using org.GraphDefined.Vanaheimr.Hermod.SSH.SFTP;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// What a login signed in over SSH gets on a shell channel: a conversation
    /// on its terminal, for as long as this runs. The token fires when the
    /// client goes, the server stops, or the session is ended - by
    /// <see cref="MimirSshServer.End(String, String)"/>, or because the login
    /// lost what let it in.
    /// </summary>
    /// <returns>The exit status the client is told.</returns>
    public delegate ValueTask<Int32> MimirShellHandler(MimirSshSession    Session,
                                                       SshShellContext    Context,
                                                       CancellationToken  CancellationToken);


    /// <summary>
    /// What a Mimir SSH server is started with.
    /// </summary>
    public sealed class MimirSshServerOptions
    {

        /// <summary>
        /// The virtual file system: its logins are who may sign in.
        /// </summary>
        public required VirtualFileSystem  FileSystem           { get; init; }

        /// <summary>
        /// The logins' keys.
        /// </summary>
        public required SshKeys            Keys                 { get; init; }

        /// <summary>
        /// The logins' one-time password secrets: a login with one signs in
        /// with keyboard-interactive, or with totp@open.charging.cloud, which
        /// binds the token to the connection. Null for none.
        /// </summary>
        public TotpSecrets?                Totp                 { get; init; }

        /// <summary>
        /// The key this server is known by.
        /// </summary>
        public required ISshHostKey        HostKey              { get; init; }

        /// <summary>
        /// The address the SSH port is bound on: the loopback by default, as the
        /// command line is for the machine's own administrators.
        /// </summary>
        public IPAddress                   ListenAddress        { get; init; } = IPv4Address.Localhost;

        /// <summary>
        /// The SSH port; 0 for one the operating system picks - in the tests.
        /// </summary>
        public UInt16                      Port                 { get; init; } = MimirSshServer.DefaultPort;

        /// <summary>
        /// What a login of the <see cref="ShellGroup"/> gets on a shell channel;
        /// null for no shell, to anybody.
        /// </summary>
        public MimirShellHandler?          ShellHandler         { get; init; }

        /// <summary>
        /// The group whose logins get the <see cref="ShellHandler"/>, without
        /// the '@'. Nobody else does - not now, and not when the login leaves
        /// the group while signed in.
        /// </summary>
        public String                      ShellGroup           { get; init; } = MimirSshServer.DefaultShellGroup;

        /// <summary>
        /// Whether every login with a key gets the virtual file system over
        /// SFTP - the default. Without, only the logins of the
        /// <see cref="ShellGroup"/> may sign in at all.
        /// </summary>
        public Boolean                     Sftp                 { get; init; } = true;

        /// <summary>
        /// The replication, whose journal the sync subsystem serves as its
        /// feed; null where this server keeps none.
        /// </summary>
        public Replicator?                 Replication          { get; init; }

        /// <summary>
        /// The brake on guessing one-time passwords: one of its own unless
        /// given - the same as the HTTP server's, so that guesses over one
        /// count over the other. A wrong one-time password counts against the
        /// address; an address that has to wait gets no connection until then.
        /// A key that is not taken counts for nothing: a client tries every
        /// key it has.
        /// </summary>
        public LoginThrottle?              Throttle             { get; init; }

        /// <summary>
        /// Whether every login with a key or one-time passwords gets the sync
        /// subsystem, <c>mimir-sync@graphdefined.com</c> - the default.
        /// </summary>
        public Boolean                     Sync                 { get; init; } = true;

        /// <summary>
        /// Where it says what it does.
        /// </summary>
        public ILogger                     Logger               { get; init; } = NullLogger.Instance;

        /// <summary>
        /// How long a client has to sign in, how many sessions a connection may
        /// have, and when a silent client counts as gone.
        /// </summary>
        public SshServerLimits             Limits               { get; init; } = new () {
                                                                                     LoginGraceTime       = TimeSpan.FromSeconds(30),
                                                                                     MaxSessions          = 4,
                                                                                     ClientAliveInterval  = TimeSpan.FromSeconds(60),
                                                                                     ClientAliveCountMax  = 3
                                                                                 };

        /// <summary>
        /// How long the sessions have to say goodbye when the server stops.
        /// </summary>
        public TimeSpan                    ShutdownGracePeriod  { get; init; } = TimeSpan.FromSeconds(3);

    }


    /// <summary>
    /// One session over SSH: who, from where, how they signed in, since when.
    /// </summary>
    public sealed class MimirSshSession
    {

        #region Data

        private readonly CancellationTokenSource ending = new();

        #endregion

        #region Properties

        /// <summary>
        /// Its number, counted from 1 since the server started.
        /// </summary>
        public Int32           Id             { get; }

        /// <summary>
        /// The id of its connection, in the SSH server's audit events.
        /// </summary>
        public String          ConnectionId   { get; }

        /// <summary>
        /// The login.
        /// </summary>
        public String          Login          { get; }

        /// <summary>
        /// Where the client is.
        /// </summary>
        public String          From           { get; }

        /// <summary>
        /// How it signed in: "publickey", "password", ...
        /// </summary>
        public String          Method         { get; }

        /// <summary>
        /// The SHA-256 fingerprint of the key it signed in with, where it did.
        /// </summary>
        public String?         Key            { get; }

        /// <summary>
        /// What it is: "shell" for the command line, "sftp" for the files,
        /// "sync" for a sync client.
        /// </summary>
        public String          Kind           { get; }

        /// <summary>
        /// Since when.
        /// </summary>
        public DateTimeOffset  Since          { get; }

        /// <summary>
        /// Why it was ended, once it was; null while it runs, and for one the
        /// client left on its own.
        /// </summary>
        public String?         EndedBecause   { get; private set; }

        /// <summary>
        /// Fires when it is ended.
        /// </summary>
        public CancellationToken  Ending
            => ending.Token;

        internal Byte[]?       PublicKeyBlob  { get; }

        #endregion

        #region Constructor(s)

        internal MimirSshSession(Int32           Id,
                                 SshSessionInfo  Session,
                                 String          Kind)
        {

            this.Id             = Id;
            this.ConnectionId   = Session.ConnectionId;
            this.Login          = Session.Username.ToString();
            this.From           = Session.Peer?.ToString() ?? "somewhere";
            this.Method         = Session.Method;
            this.Key            = Session.PublicKeyFingerprint;
            this.PublicKeyBlob  = Session.PublicKeyBlob;
            this.Kind           = Kind;
            this.Since          = DateTimeOffset.UtcNow;

        }

        #endregion

        #region (internal) End(Because)

        /// <summary>
        /// End it; whether it was running.
        /// </summary>
        internal Boolean End(String Because)
        {

            lock (ending)
            {

                if (EndedBecause is not null)
                    return false;

                EndedBecause = Because;

            }

            try
            {
                ending.Cancel();
            }
            catch (AggregateException)
            {
                // A callback of the token failed; the session ends regardless.
            }

            return true;

        }

        #endregion

    }


    /// <summary>
    /// A running Mimir SSH server: the logins of the virtual file system, with
    /// their keys, and what they get once signed in - the virtual file system
    /// over SFTP, and the server's command line for the administrators.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Hermod's SSH server, public keys only. There is never a shell of the
    /// machine, never a command of the client's choosing (exec), never a
    /// tunnel. Every login with a key gets its view of the virtual file
    /// system over SFTP (<see cref="MimirSftpFileSystem"/>); only the logins of
    /// the <see cref="MimirSshServerOptions.ShellGroup"/> get the shell.
    /// </para>
    /// <para>
    /// What let a login in is asked again whenever the login or its keys change
    /// through <see cref="Accounts"/> or <see cref="SshKeys"/>: a removed
    /// login, a key taken away - and for the shell, a login taken out of the
    /// group - end the sessions it has open at once; and every new session
    /// asks again before it begins.
    /// </para>
    /// </remarks>
    public sealed class MimirSshServer : IAsyncDisposable
    {

        #region Data

        /// <summary>
        /// The SSH port, unless told otherwise.
        /// </summary>
        public const UInt16  DefaultPort        = 8022;

        /// <summary>
        /// The group whose logins get the command line, unless told otherwise.
        /// </summary>
        public const String  DefaultShellGroup  = "admins";

        private readonly ConcurrentDictionary<Int32, MimirSshSession>  sessions = new();
        private          Int32                                         lastId;
        private          SshServer?                                    sshServer;
        private readonly MimirSyncSubsystem?                           sync;
        private readonly LoginThrottle                                 throttle;

        #endregion

        #region Properties

        /// <summary>
        /// What the server was started with.
        /// </summary>
        public MimirSshServerOptions  Options          { get; }

        /// <summary>
        /// The port it listens on - the one the operating system picked, where
        /// it was asked for port 0.
        /// </summary>
        public UInt16                 Port             { get; private set; }

        /// <summary>
        /// The public key of the host key - for a known_hosts line.
        /// </summary>
        public SshPublicKey           HostPublicKey    { get; }

        /// <summary>
        /// The host key's type and SHA-256 fingerprint, as PuTTY and ssh show
        /// them the first time: "ssh-ed25519 SHA256:...".
        /// </summary>
        public String                 HostKey
            => $"{HostPublicKey.Algorithm} {HostPublicKey.Sha256Fingerprint}";

        /// <summary>
        /// The sessions open now, the oldest first.
        /// </summary>
        public IReadOnlyList<MimirSshSession> Sessions
            => [ .. sessions.Values.OrderBy(session => session.Id) ];

        /// <summary>
        /// The sync subsystem, where it is served.
        /// </summary>
        public MimirSyncSubsystem?    SyncSubsystem
            => sync;

        #endregion

        #region Constructor(s)

        private MimirSshServer(MimirSshServerOptions Options)
        {

            this.Options        = Options;
            this.HostPublicKey  = SshPublicKey.FromHostKey(Options.HostKey);
            this.throttle       = Options.Throttle ?? new LoginThrottle();
            this.sync           = Options.Sync
                                      ? new MimirSyncSubsystem(Options.FileSystem, Options.Replication, Options.Logger)
                                      : null;

        }

        #endregion


        #region (static) Start(Options)

        /// <summary>
        /// A server, started with the given options. A port that cannot be had
        /// is thrown as the SocketException the operating system said.
        /// </summary>
        public static async Task<MimirSshServer> Start(MimirSshServerOptions Options)
        {

            var server     = new MimirSshServer(Options);

            var sshServer  = new SshServer(new SshServerOptions {
                                 HostKeys             = [ Options.HostKey ],
                                 Authenticator        = new Authenticator(Options),
                                 AuthorizeConnection  = server.AuthorizeConnection,
                                 AuthorizeSession     = server.AuthorizeSession,
                                 ShellHandler         = Options.ShellHandler is not null ? server.ServeShellAsync : null,
                                 SftpSessions         = Options.Sftp ? server.OpenSftpAsync : null,
                                 Subsystems           = Options.Sync ? server.OpenSubsystemAsync : null,
                                 AuditSink            = new DelegateAuditSink(server.Audited),
                                 ShutdownGracePeriod  = Options.ShutdownGracePeriod,
                                 Limits               = Options.Limits
                             });

            try
            {
                await sshServer.StartAsync(new IPSocket(Options.ListenAddress, IPPort.Parse(Options.Port))).ConfigureAwait(false);
            }
            catch
            {
                await sshServer.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            server.sshServer  = sshServer;
            server.Port       = sshServer.LocalEndPoint.Port.ToUInt16();

            Options.FileSystem.Accounts.Changed += server.LoginChanged;
            Options.Keys.Changed                += server.LoginChanged;

            var withKeys  = Options.Keys.LoginsWithKeys().
                                         Where (login => Options.FileSystem.Accounts.Find(login) is not null).
                                         ToArray();

            var admins    = withKeys.Where(login => Options.FileSystem.Accounts.Find(login)?.IsIn(Options.ShellGroup) == true).
                                     ToArray();

            Options.Logger.Log(LogLevel.Info,
                               $"SSH on port {server.Port}, host key {server.HostKey}; " +
                               (Options.Sftp
                                    ? withKeys.Length == 0
                                          ? "no login has a key yet, so nobody can sign in."
                                          : $"{withKeys.Length} login(s) can sign in with a key, for SFTP: {String.Join(", ", withKeys)}; " +
                                            (admins.Length == 0
                                                 ? $"none of them is in @{Options.ShellGroup}, for the command line."
                                                 : $"{admins.Length} of them in @{Options.ShellGroup}, for the command line: {String.Join(", ", admins)}.")
                                    : admins.Length == 0
                                          ? $"no login of @{Options.ShellGroup} has a key yet, so nobody can sign in."
                                          : $"{admins.Length} login(s) of @{Options.ShellGroup} can sign in with a key: {String.Join(", ", admins)}."));

            return server;

        }

        #endregion

        #region KnownHostsLine(Host)

        /// <summary>
        /// The line a client's known_hosts file needs to know this server under
        /// the given name or address: "[host]:port type key" - without the
        /// brackets on port 22.
        /// </summary>
        public String KnownHostsLine(String Host)

            => $"{(Port == 22 ? Host : $"[{Host}]:{Port}")} {HostPublicKey.Algorithm} {Convert.ToBase64String(HostPublicKey.Blob)}";

        #endregion

        #region End(Login, Because)

        /// <summary>
        /// End every session of the given login; how many there were.
        /// </summary>
        public Int32 End(String  Login,
                         String  Because)

            => sessions.Values.Where(session => session.Login == Login).
                               Count  (session => session.End(Because));

        #endregion

        #region End(Id, Because)

        /// <summary>
        /// End the session of the given number; whether there was one.
        /// </summary>
        public Boolean End(Int32   Id,
                           String  Because)

            => sessions.TryGetValue(Id, out var session) && session.End(Because);

        #endregion


        #region (private) AuthorizeSession(Session, CancellationToken)

        /// <summary>
        /// Right after the sign-in: a login that is one still, and gets
        /// something here - the files over SFTP, or the command line.
        /// </summary>
        private ValueTask<String?> AuthorizeSession(SshSessionInfo     Session,
                                                    CancellationToken  CancellationToken)

            => ValueTask.FromResult(Options.Sftp || Options.Sync
                                        ? WhyNotSignedIn(Session.Username.ToString(), Session.Method, Session.PublicKeyBlob)
                                        : WhyNotShell   (Session.Username.ToString(), Session.Method, Session.PublicKeyBlob));

        #endregion

        #region (private) WhyNotSignedIn(Login, Method, PublicKeyBlob) / WhyNotShell(...) / WhyNot(Session)

        /// <summary>
        /// Why the login may not be signed in now - null where it may: it is a
        /// login still, and the key it signed in with one of its keys.
        /// </summary>
        private String? WhyNotSignedIn(String   Login,
                                       String   Method,
                                       Byte[]?  PublicKeyBlob)
        {

            if (Options.FileSystem.Accounts.Find(Login) is null)
                return $"there is no login '{Login}'";

            if (Method == "publickey" && (PublicKeyBlob is null || Options.Keys.Find(Login, PublicKeyBlob) is null))
                return $"the key '{Login}' signed in with is no key of its any more";

            if (Method is UserAuthentication.KeyboardInteractiveMethod or SshSessionBoundTotp.MethodName && Options.Totp?.Of(Login) is null)
                return $"'{Login}' has no one-time password secret any more";

            return null;

        }

        /// <summary>
        /// Why the login may not have a shell now - null where it may.
        /// </summary>
        private String? WhyNotShell(String   Login,
                                    String   Method,
                                    Byte[]?  PublicKeyBlob)
        {

            if (WhyNotSignedIn(Login, Method, PublicKeyBlob) is String reason)
                return reason;

            if (Options.ShellHandler is null || Options.FileSystem.Accounts.Find(Login)?.IsIn(Options.ShellGroup) != true)
                return $"'{Login}' is not in @{Options.ShellGroup}, whose logins alone get the command line";

            return null;

        }

        /// <summary>
        /// Why the session may not go on - null where it may.
        /// </summary>
        private String? WhyNot(MimirSshSession Session)

            => Session.Kind == "shell"
                   ? WhyNotShell   (Session.Login, Session.Method, Session.PublicKeyBlob)
                   : WhyNotSignedIn(Session.Login, Session.Method, Session.PublicKeyBlob);

        #endregion

        #region (private) LoginChanged(Login)

        /// <summary>
        /// A login or its keys changed: its sessions ask again whether they may
        /// go on, and those that may not are ended.
        /// </summary>
        private void LoginChanged(String Login)
        {

            foreach (var session in sessions.Values.Where(session => session.Login == Login))
            {
                if (WhyNot(session) is String reason &&
                    session.End(reason))
                {
                    Options.Logger.Log(LogLevel.Info, $"Ended the SSH session {session.Id} of '{session.Login}' from {session.From}: {reason}.");
                }
            }

        }

        #endregion

        #region (private) ServeShellAsync(Context, CancellationToken)

        private async ValueTask<Int32> ServeShellAsync(SshShellContext    Context,
                                                       CancellationToken  CancellationToken)
        {

            var info = Context.Session;

            if (WhyNotShell(info.Username.ToString(), info.Method, info.PublicKeyBlob) is String reason)
            {
                await Context.WriteAsync($"Not permitted: {reason}.\r\n", CancellationToken).ConfigureAwait(false);
                return 1;
            }

            var session = new MimirSshSession(Interlocked.Increment(ref lastId), info, "shell");

            sessions[session.Id] = session;

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken, session.Ending);

            try
            {
                return await Options.ShellHandler!(session, Context, linked.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (!linked.IsCancellationRequested)
            {
                // The client is told exit status 255 and no more. A session that
                // was ended, or whose client went, is no failure of the shell.
                Options.Logger.Log(LogLevel.Warning, $"The command line over SSH of '{session.Login}' failed: {e.GetType().Name}: {MimirServer.Printable(e.Message, 200)}");
                throw;
            }
            finally
            {
                sessions.TryRemove(session.Id, out _);
            }

        }

        #endregion

        #region (private) OpenSubsystemAsync(Info, Name, CancellationToken)

        /// <summary>
        /// The sync subsystem, <c>mimir-sync@graphdefined.com</c>: a session of
        /// its own - listed, and ended, as the shells and SFTP are.
        /// </summary>
        private ValueTask<SshSubsystemHandler?> OpenSubsystemAsync(SshSessionInfo     Info,
                                                                   String             Name,
                                                                   CancellationToken  CancellationToken)
        {

            if (Name != SyncProtocol.SyncWire.Subsystem || sync is null)
                return ValueTask.FromResult<SshSubsystemHandler?>(null);

            var login = Info.Username.ToString();

            if (WhyNotSignedIn(login, Info.Method, Info.PublicKeyBlob) is String reason)
            {
                Options.Logger.Log(LogLevel.Info, $"Refused the sync subsystem to '{login}': {reason}.");
                return ValueTask.FromResult<SshSubsystemHandler?>(null);
            }

            return ValueTask.FromResult<SshSubsystemHandler?>(async (context, token) => {

                var session = new MimirSshSession(Interlocked.Increment(ref lastId), Info, "sync");

                sessions[session.Id] = session;

                using var linked  = CancellationTokenSource.CreateLinkedTokenSource(token, session.Ending);

                // The channel goes on until the client closes it: ended here,
                // it is closed from here - with why.
                using var ended   = session.Ending.Register(() => _ = sync.EndAsync(Info, session.EndedBecause ?? "The session was ended."));

                try
                {
                    await sync.Handler(context, linked.Token).ConfigureAwait(false);
                }
                finally
                {
                    sessions.TryRemove(session.Id, out _);
                }

            });

        }

        #endregion

        #region (private) OpenSftpAsync(Info, CancellationToken)

        /// <summary>
        /// The <c>sftp</c> subsystem: the login's view of the virtual file
        /// system, as a session of its own - listed, and ended, as the shells
        /// are.
        /// </summary>
        private ValueTask<SftpSessionOptions?> OpenSftpAsync(SshSessionInfo     Info,
                                                             CancellationToken  CancellationToken)
        {

            var login = Info.Username.ToString();

            if (WhyNotSignedIn(login, Info.Method, Info.PublicKeyBlob) is String reason)
            {
                Options.Logger.Log(LogLevel.Info, $"Refused SFTP to '{login}': {reason}.");
                return ValueTask.FromResult<SftpSessionOptions?>(null);
            }

            var session = new MimirSshSession(Interlocked.Increment(ref lastId), Info, "sftp");

            sessions[session.Id] = session;

            Options.Logger.Log(LogLevel.Debug, $"'{login}' opened SFTP session {session.Id} from {session.From}.");

            return ValueTask.FromResult<SftpSessionOptions?>(
                       new SftpSessionOptions(new MimirSftpFileSystem(Options.FileSystem,
                                                                      login,
                                                                      Options.Logger,
                                                                      () => sessions.TryRemove(session.Id, out _))) {
                           Ends = session.Ending
                       });

        }

        #endregion

        #region (private) AuthorizeConnection(Peer, Local)

        /// <summary>
        /// A connection from an address that guessed one-time passwords wrong
        /// too often - over SSH or HTTP - is closed until it has waited.
        /// </summary>
        private String? AuthorizeConnection(IPSocket?  Peer,
                                            IPSocket?  Local)

            => Peer is IPSocket peer &&
               throttle.IsBlocked(peer.IPAddress.ToString(), out var wait)
                   ? $"too many wrong passwords from there - {Math.Ceiling(wait.TotalSeconds):0} s to wait"
                   : null;

        #endregion

        #region (private static) AddressOf(Endpoint)

        /// <summary>
        /// The address of "address:port" as the SSH server writes it - an IPv6
        /// one in brackets - for the brake.
        /// </summary>
        private static String AddressOf(String Endpoint)
        {
            var colon = Endpoint.LastIndexOf(':');
            return colon > 0 ? Endpoint[..colon] : Endpoint;
        }

        #endregion

        #region (private) Audited(Event)

        /// <summary>
        /// What the SSH server says happened, in the server's log: who signed in
        /// and from where, who could not, which limit was reached, what was
        /// refused - and the rest for the debug log.
        /// </summary>
        private void Audited(SshAuditEvent Event)
        {

            var from = Event.PeerEndpoint is not null ? $" from {Event.PeerEndpoint}" : "";

            switch (Event)
            {

                case AuthenticationSucceededEvent signedIn:
                    Options.Logger.Log(LogLevel.Info, $"'{signedIn.Username}' signed in over SSH{from} with {String.Join(" and ", signedIn.Methods)}.");
                    break;

                // A secret that was guessed wrong - not a key that was not
                // taken, as a client tries every key it has, nor a
                // keyboard-interactive that asked nothing, which OpenSSH tries
                // by itself once its keys are not taken. Only this one is a
                // warning that says "failed:", as a wrong password over HTTP
                // is, so that fail2ban can tell it from the others.
                case AuthMethodFailedEvent failed when Event.PeerEndpoint is String peer &&
                                                       (failed.Method is SshSessionBoundTotp.MethodName or "password" ||
                                                        failed.Method == UserAuthentication.KeyboardInteractiveMethod &&
                                                        Options.FileSystem.Accounts.Find(failed.Username.ToString()) is not null &&
                                                        Options.Totp?.Of(failed.Username.ToString()) is TOTPConfig { TLSChannelBinding: not true }):
                    throttle.Failed(AddressOf(peer));
                    Options.Logger.Log(LogLevel.Warning, $"Sign-in over SSH as '{MimirServer.Printable(failed.Username.ToString())}' from {AddressOf(peer)} failed: " +
                                                         $"wrong {(failed.Method == "password" ? "password" : "one-time password")}.");
                    break;

                case AuthMethodFailedEvent failed:
                    Options.Logger.Log(LogLevel.Info, $"Somebody{from} could not sign in over SSH as '{MimirServer.Printable(failed.Username.ToString())}' with {failed.Method}.");
                    break;

                case AuthenticationFailedEvent gaveUp:
                    Options.Logger.Log(LogLevel.Warning, $"Somebody{from} failed to sign in over SSH as '{MimirServer.Printable(gaveUp.Username.ToString())}' {gaveUp.FailedAttempts} time(s), and was disconnected.");
                    break;

                case LimitExceededEvent limit:
                    Options.Logger.Log(LogLevel.Warning, $"The SSH server refused{from}: {limit.Limit} - {MimirServer.Printable(limit.Detail, 200)}.");
                    break;

                // The target is whatever the client asked for: a command, the
                // name of a subsystem or of a kind of channel.
                case PolicyDeniedEvent denied:
                    Options.Logger.Log(LogLevel.Info, $"Refused over SSH{from}: {denied.PolicyType}{(denied.Target.Length > 0 ? $" '{MimirServer.Printable(denied.Target, 200)}'" : "")} - {MimirServer.Printable(denied.Reason, 200)}.");
                    break;

                default:
                    Options.Logger.Log(LogLevel.Debug, $"SSH{from}: {Event.EventType}.");
                    break;

            }

        }

        #endregion


        #region DisposeAsync()

        /// <summary>
        /// Stop the SSH server: every session is told and given the grace period
        /// to say goodbye, then its connection ends.
        /// </summary>
        public async ValueTask DisposeAsync()
        {

            var server = Interlocked.Exchange(ref sshServer, null);

            if (server is null)
                return;

            Options.FileSystem.Accounts.Changed -= LoginChanged;
            Options.Keys.Changed                -= LoginChanged;

            await server.DisposeAsync().ConfigureAwait(false);

        }

        #endregion


        #region (private class) Authenticator

        /// <summary>
        /// A login of the file system, under its name, with one of its keys -
        /// asked again at every sign-in, nothing remembered between two.
        /// </summary>
        private sealed class Authenticator(MimirSshServerOptions Options) : ISshUserAuthenticator
        {

            public IReadOnlyList<String> OfferedMethods { get; } = Options.Totp is not null
                                                                       ? [ "publickey", SshSessionBoundTotp.MethodName, UserAuthentication.KeyboardInteractiveMethod ]
                                                                       : [ "publickey" ];

            /// <summary>
            /// The one-time password of the login's secret, asked for - where it
            /// has one that is not to be bound to the connection.
            /// </summary>
            public ISshKeyboardInteractiveFactor? GetKeyboardInteractive(User_Id Username)

                => Options.FileSystem.Accounts.Find(Username.ToString()) is not null &&
                   Options.Totp?.Of(Username.ToString()) is TOTPConfig config &&
                   config.TLSChannelBinding != true
                       ? new HermodTotpKeyboardInteractive(config)
                       : null;

            /// <summary>
            /// The one-time password of the login's secret, bound to this connection.
            /// </summary>
            public ValueTask<Boolean> AuthorizeSessionBoundTotpAsync(User_Id                Username,
                                                                     String                 Totp,
                                                                     ReadOnlyMemory<Byte>   Binding,
                                                                     System.Net.IPAddress?  Client,
                                                                     CancellationToken      CancellationToken = default)

                => ValueTask.FromResult(Options.FileSystem.Accounts.Find(Username.ToString()) is not null &&
                                        Options.Totp?.Of(Username.ToString()) is TOTPConfig config &&
                                        SshSessionBoundTotp.Verify(config, Totp, Binding.Span));

            public ValueTask<Boolean> AuthorizePublicKeyAsync(SshPublicKeyAuthRequest  Request,
                                                              CancellationToken        CancellationToken = default)

                => ValueTask.FromResult(Find(Request) is not null);

            public ValueTask<SshSessionRestrictions> GetRestrictionsAsync(SshPublicKeyAuthRequest  Request,
                                                                          CancellationToken        CancellationToken = default)

                => ValueTask.FromResult(Find(Request)?.Restrictions ?? SshSessionRestrictions.None);

            private AuthorizedKey? Find(SshPublicKeyAuthRequest Request)
            {

                var login = Request.Username.ToString();

                return Options.FileSystem.Accounts.Find(login) is not null
                           ? Options.Keys.Find(login, Request.PublicKeyBlob)
                           : null;

            }

        }

        #endregion

    }

}
