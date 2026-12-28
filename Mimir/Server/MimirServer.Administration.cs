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

using System.Security.Cryptography;

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Hermod.HTTP;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// Who administers a server in the browser, and what they may do there.
    /// </summary>
    public sealed class Administration
    {

        /// <summary>
        /// The group whose logins may, without the '@'.
        /// </summary>
        public required String                Group         { get; init; }

        /// <summary>
        /// Why the given directory - a full path - cannot be mounted from the
        /// browser; null where it can. Whoever got hold of a browser that is
        /// signed in would otherwise read and write every file this process
        /// may: where to draw the line is for whoever starts the server.
        /// </summary>
        public Func<String, String?>          WhyNotMount   { get; init; } = _ => "Directories are mounted on the server's own command line.";

        /// <summary>
        /// Where the other servers find this one, for whoever adds it there;
        /// null for the address the browser is at.
        /// </summary>
        public Func<String>?                  Url           { get; init; }

        /// <summary>
        /// The SHA-256 of this server's certificate, where nobody vouches for
        /// it and the other servers have to be told it.
        /// </summary>
        public Func<String?>?                 Certificate   { get; init; }

    }


    /// <summary>
    /// The administration in the browser: the logins, the mounts and who may
    /// do what with them, and the other servers.
    /// </summary>
    /// <remarks>
    /// <list type="table">
    ///   <item><term>GET, POST /api/v1/admin/accounts</term><description>the logins; {"login", "password" or "generate": true, "groups", "quota"}: a new one</description></item>
    ///   <item><term>PATCH, DELETE /api/v1/admin/accounts/{login}</term><description>any of these changed; the login gone - its private directory stays</description></item>
    ///   <item><term>DELETE /api/v1/admin/accounts/{login}/sessions</term><description>signed out of every browser</description></item>
    ///   <item><term>GET, POST /api/v1/admin/mounts</term><description>the mounts; {"path", "directory", "create", "grants"}: a new one</description></item>
    ///   <item><term>PATCH, DELETE /api/v1/admin/mounts/{path}</term><description>{"grants"}: who may do what from now on; the mount gone - what is in it stays</description></item>
    ///   <item><term>GET, POST /api/v1/admin/peers</term><description>the other servers and how they are; {"name", "url", "secret", "certificate"}: another one</description></item>
    ///   <item><term>DELETE /api/v1/admin/peers/{name}</term><description>one of them no longer</description></item>
    ///   <item><term>POST /api/v1/admin/peers/sync</term><description>all of them asked now</description></item>
    ///   <item><term>POST /api/v1/admin/confirm</term><description>{"password"}: the password once more, good for a quarter of an hour</description></item>
    /// </list>
    /// <para>
    /// For the logins of <see cref="Administration.Group"/> alone; to everybody
    /// else every path of it is the same 403. A change is for a session that
    /// began, or was confirmed with the password, within
    /// <see cref="ConfirmationLifetime"/>: a browser somebody left signed in
    /// over lunch administers nothing.
    /// </para>
    /// <para>
    /// The last login of the group can neither be removed nor leave it: there
    /// would be nobody left to undo it but at the server itself.
    /// </para>
    /// </remarks>
    public sealed partial class MimirServer
    {

        #region Data

        /// <summary>
        /// How long the password counts for changes, once it was given.
        /// </summary>
        public static readonly TimeSpan ConfirmationLifetime = TimeSpan.FromMinutes(15);

        /// <summary>
        /// What a made-up password is made of: nothing that looks like something else.
        /// </summary>
        private const String PasswordCharacters = "abcdefghijkmnopqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";

        #endregion


        #region (private) MapAdministration(API)

        private void MapAdministration(HTTPAPI API)
        {

            if (Options.Administration is null)
                return;

            var root = HTTPPath.Root + "v1/admin";

            API.AddHandler(root + "/confirm",                    Protected(ConfirmAdministrator, Changes: true),    HTTPMethod.POST);

            API.AddHandler(root + "/accounts",                   Administrator(ListAccounts,    Changes: false),    HTTPMethod.GET);
            API.AddHandler(root + "/accounts",                   Administrator(AddAccount,      Changes: true),     HTTPMethod.POST);
            API.AddHandler(root + "/accounts/{login}",           Administrator(ChangeAccount,   Changes: true),     HTTPMethod.PATCH);
            API.AddHandler(root + "/accounts/{login}",           Administrator(RemoveAccount,   Changes: true),     HTTPMethod.DELETE);
            API.AddHandler(root + "/accounts/{login}/sessions",  Administrator(EndSessions,     Changes: true),     HTTPMethod.DELETE);

            API.AddHandler(root + "/mounts",                     Administrator(ListMounts,      Changes: false),    HTTPMethod.GET);
            API.AddHandler(root + "/mounts",                     Administrator(AddMount,        Changes: true),     HTTPMethod.POST);
            API.AddHandler(root + "/mounts/{path..}",            Administrator(ChangeMount,     Changes: true),     HTTPMethod.PATCH);
            API.AddHandler(root + "/mounts/{path..}",            Administrator(RemoveMount,     Changes: true),     HTTPMethod.DELETE);

            API.AddHandler(root + "/peers",                      Administrator(ListPeers,       Changes: false),    HTTPMethod.GET);
            API.AddHandler(root + "/peers",                      Administrator(AddPeer,         Changes: true),     HTTPMethod.POST);
            API.AddHandler(root + "/peers/sync",                 Administrator(SyncPeers,       Changes: true),     HTTPMethod.POST);
            API.AddHandler(root + "/peers/{name}",               Administrator(RemovePeer,      Changes: true),     HTTPMethod.DELETE);

        }

        #endregion

        #region (private) Administrator(Handler, Changes) / IsAdministrator(Account)

        /// <summary>
        /// A handler for those who administer the server - and, where it
        /// changes something, who showed a short while ago that it is them.
        /// What it says about arguments it does not take is answered with 400.
        /// </summary>
        private HTTPDelegate Administrator(Func<HTTPRequest, Authenticated, JObject, Task<HTTPResponse>>  Handler,
                                           Boolean                                                        Changes)

            => Protected(async (request, who) => {

                   if (!IsAdministrator(who.Account))
                       return NotAdministrator(request);

                   // Who sends the password, or something as good, with every request shows it with every request.
                   if (Changes && who.Session is Session session && session.Confirmed + ConfirmationLifetime <= Now)
                       return Error(request,
                                    HTTPStatusCode.Forbidden,
                                    "ConfirmPassword",
                                    who.Account.Password is null
                                        ? "Sign in again first: it has been a while."
                                        : "Give your password once more first: POST it to /api/v1/admin/confirm.");

                   try
                   {
                       return await Handler(request, who, Changes ? await ReadJSON(request).ConfigureAwait(false) ?? [] : []).ConfigureAwait(false);
                   }
                   catch (ArgumentException e)
                   {
                       return Error(request, HTTPStatusCode.BadRequest, "BadRequest", e.Message.Split(" (Parameter")[0]);
                   }

               }, Changes);

        private Boolean IsAdministrator(Account Account)

            => Options.Administration is Administration administration &&
               Account.IsIn(administration.Group);

        private static HTTPResponse NotAdministrator(HTTPRequest Request)

            => Error(Request, HTTPStatusCode.Forbidden, VirtualFileSystemError.AccessDenied.ToString(), "This is for those who administer the server.");

        #endregion

        #region (private) ConfirmAdministrator(Request, Who)

        private async Task<HTTPResponse> ConfirmAdministrator(HTTPRequest    Request,
                                                              Authenticated  Who)
        {

            if (!IsAdministrator(Who.Account))
                return NotAdministrator(Request);

            if (Who.Account.Password is null)
                return Error(Request, HTTPStatusCode.Conflict, "NoPassword", "This login has no password: sign in again instead.");

            var json = await ReadJSON(Request).ConfigureAwait(false);

            if (ConfirmPassword(Request, Who, (json?["password"] as JValue)?.Value as String) is HTTPResponse wrong)
                return wrong;

            if (Who.Session is Session session)
                session.Confirmed = Now;

            return NoContent(Request);

        }

        #endregion


        #region (private) ListAccounts / AddAccount / ChangeAccount / RemoveAccount / EndSessions

        private async Task<HTTPResponse> ListAccounts(HTTPRequest    Request,
                                                      Authenticated  Who,
                                                      JObject        JSON)
        {

            var accounts = new JArray();

            foreach (var account in FileSystem.Accounts.All)
                accounts.Add(await AccountJSON(account, Request.CancellationToken).ConfigureAwait(false));

            return JSONResponse(Request,
                                HTTPStatusCode.OK,
                                new JObject(
                                    new JProperty("group",              Options.Administration!.Group),
                                    new JProperty("minPasswordLength",  Accounts.MinPasswordLength),
                                    new JProperty("accounts",           accounts)
                                ));

        }

        private async Task<HTTPResponse> AddAccount(HTTPRequest    Request,
                                                    Authenticated  Who,
                                                    JObject        JSON)
        {

            var login     = Text(JSON, "login")?.Trim() ?? throw new ArgumentException("A login has a name.");
            var password  = PasswordOf(JSON, out var madeUp);
            var groups    = GroupsOf(JSON);
            var quota     = QuotaOf(JSON);

            if (FileSystem.Accounts.Find(login) is not null)
                return Error(Request, HTTPStatusCode.Conflict, VirtualFileSystemError.AlreadyExists.ToString(), $"There is a login '{login}' already.");

            var account   = FileSystem.Accounts.Add(login, password, groups);

            if (quota is not null)
                account   = FileSystem.Accounts.SetQuota(login, quota);

            Say(Request, Who, $"added the login '{login}'{(account.Groups.Count > 0 ? $" in {String.Join(", ", account.Groups.Select(group => $"@{group}"))}" : "")}");

            var json      = await AccountJSON(account, Request.CancellationToken).ConfigureAwait(false);

            if (madeUp)
                json["generated"] = password;

            return JSONResponse(Request, HTTPStatusCode.Created, json);

        }

        private async Task<HTTPResponse> ChangeAccount(HTTPRequest    Request,
                                                       Authenticated  Who,
                                                       JObject        JSON)
        {

            var login     = Uri.UnescapeDataString(Segments(Request, "v1/admin/accounts").FirstOrDefault() ?? "");

            if (FileSystem.Accounts.Find(login) is not Account account)
                return NoSuchLogin(Request, login);

            // All of it looked at before any of it is changed.
            var password  = PasswordOf(JSON, out var madeUp);
            var groups    = JSON.ContainsKey("groups") ? GroupsOf(JSON) : null;
            var quota     = QuotaOf(JSON);

            if (groups is not null && IsLastAdministrator(account) && !groups.Contains(Options.Administration!.Group))
                return LastAdministrator(Request, login);

            if (groups is not null)
            {
                account   = FileSystem.Accounts.SetGroups(login, groups);
                Say(Request, Who, $"put the login '{login}' into {(groups.Count > 0 ? String.Join(", ", groups.Select(group => $"@{group}")) : "no group")}");
            }

            if (JSON.ContainsKey("quota"))
            {
                account   = FileSystem.Accounts.SetQuota(login, quota);
                Say(Request, Who, quota is Int64 bytes ? $"gave the login '{login}' a quota of {Sizes.Format(bytes)}" : $"took the quota of the login '{login}' away");
            }

            if (password is not null)
            {

                account   = FileSystem.Accounts.SetPassword(login, password);
                Say(Request, Who, $"gave the login '{login}' a new password");

                // One's own: this browser stays signed in, unlike every other.
                if (Who.Session is Session own && login == Who.Account.Login && CookieToken(Request) is not null)
                {

                    Sessions.RemoveAll(login);

                    var session  = Sessions.Create(account, RemoteAddress(Request), own.KeyBlob, own.Passkey);
                    var changed  = await AccountJSON(account, Request.CancellationToken).ConfigureAwait(false);

                    if (madeUp)
                        changed["generated"] = password;

                    return JSONResponse(Request, HTTPStatusCode.OK, changed,
                                        response => response.SetCookie = HTTPCookies.Create(SessionCookie(session.Token, Options.SessionMaxAge)));

                }

            }

            var json      = await AccountJSON(account, Request.CancellationToken).ConfigureAwait(false);

            if (madeUp)
                json["generated"] = password;

            return JSONResponse(Request, HTTPStatusCode.OK, json);

        }

        private Task<HTTPResponse> RemoveAccount(HTTPRequest    Request,
                                                 Authenticated  Who,
                                                 JObject        JSON)
        {

            var login = Uri.UnescapeDataString(Segments(Request, "v1/admin/accounts").FirstOrDefault() ?? "");

            if (FileSystem.Accounts.Find(login) is not Account account)
                return Task.FromResult(NoSuchLogin(Request, login));

            if (login == Who.Account.Login)
                return Task.FromResult(Error(Request, HTTPStatusCode.Conflict, "OwnLogin", "This is the login you are signed in with: another one has to remove it."));

            if (IsLastAdministrator(account))
                return Task.FromResult(LastAdministrator(Request, login));

            FileSystem.Accounts.Remove(login);

            // What would be the next login's of that name.
            KeysForSignIn?.    RemoveAll(login);
            TotpForSignIn?.    Remove   (login);
            PasskeysForSignIn?.RemoveAll(login);
            Shares.            RemoveAll(login);
            FileSystem.Locks.  RemoveAll(login);
            Sessions.          RemoveAll(login);

            Say(Request, Who, $"removed the login '{login}'; its private directory stays on the disk");

            return Task.FromResult(NoContent(Request));

        }

        private Task<HTTPResponse> EndSessions(HTTPRequest    Request,
                                               Authenticated  Who,
                                               JObject        JSON)
        {

            var login = Uri.UnescapeDataString(Segments(Request, "v1/admin/accounts").FirstOrDefault() ?? "");

            if (FileSystem.Accounts.Find(login) is null)
                return Task.FromResult(NoSuchLogin(Request, login));

            Say(Request, Who, $"signed '{login}' out of {Sessions.RemoveAll(login)} browser(s)");

            return Task.FromResult(NoContent(Request));

        }

        #endregion

        #region (private) ListMounts / AddMount / ChangeMount / RemoveMount

        private Task<HTTPResponse> ListMounts(HTTPRequest    Request,
                                              Authenticated  Who,
                                              JObject        JSON)

            => Task.FromResult(JSONResponse(Request,
                                            HTTPStatusCode.OK,
                                            new JObject(
                                                new JProperty("dataDirectory",  FileSystem.DataDirectory),
                                                new JProperty("mounts",         new JArray(FileSystem.Mounts.All.Select(MountJSON)))
                                            )));

        private Task<HTTPResponse> AddMount(HTTPRequest    Request,
                                            Authenticated  Who,
                                            JObject        JSON)
        {

            var path       = VirtualPath.Parse(Text(JSON, "path") ?? "");
            var directory  = Text(JSON, "directory")?.Trim();
            var grants     = GrantsOf(JSON);

            if (String.IsNullOrEmpty(directory) || directory.Contains('\0'))
                throw new ArgumentException("A mount needs a directory.");

            var resolved   = FileSystem.ResolveDirectory(directory);

            if (Options.Administration!.WhyNotMount(resolved) is String why)
                return Task.FromResult(Error(Request, HTTPStatusCode.Forbidden, "MountOnTheServer", why));

            if ((JSON["create"] as JValue)?.Value is true && !Directory.Exists(resolved))
            {
                try
                {
                    Directory.CreateDirectory(resolved);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    throw new ArgumentException($"'{resolved}' could not be made: {e.Message}");
                }
            }

            var mount      = FileSystem.Mounts.Add(path, directory, resolved, []);

            // As the grants are checked where they are kept.
            mount          = FileSystem.Mounts.SetGrants(path, grants);

            Say(Request, Who, $"mounted {resolved} at {path} for {Describe(mount)}");

            return Task.FromResult(JSONResponse(Request, HTTPStatusCode.Created, MountJSON(mount)));

        }

        private Task<HTTPResponse> ChangeMount(HTTPRequest    Request,
                                               Authenticated  Who,
                                               JObject        JSON)
        {

            var path   = MountPath(Request);

            if (FileSystem.Mounts.Find(path) is null)
                return Task.FromResult(NoSuchMount(Request, path));

            var mount  = FileSystem.Mounts.SetGrants(path, GrantsOf(JSON));

            Say(Request, Who, $"granted {path} to {Describe(mount)}");

            return Task.FromResult(JSONResponse(Request, HTTPStatusCode.OK, MountJSON(mount)));

        }

        private Task<HTTPResponse> RemoveMount(HTTPRequest    Request,
                                               Authenticated  Who,
                                               JObject        JSON)
        {

            var path = MountPath(Request);

            if (!FileSystem.Mounts.Remove(path))
                return Task.FromResult(NoSuchMount(Request, path));

            Say(Request, Who, $"removed the mount {path}; what is in it stays on the disk");

            return Task.FromResult(NoContent(Request));

        }

        #endregion

        #region (private) ListPeers / AddPeer / RemovePeer / SyncPeers

        private Task<HTTPResponse> ListPeers(HTTPRequest    Request,
                                             Authenticated  Who,
                                             JObject        JSON)

            => Task.FromResult(JSONResponse(Request, HTTPStatusCode.OK, PeersJSON(Request)));

        private Task<HTTPResponse> AddPeer(HTTPRequest    Request,
                                           Authenticated  Who,
                                           JObject        JSON)
        {

            if (Options.Replication is not Replicator replication)
                return Task.FromResult(NoReplication(Request));

            var name         = Text(JSON, "name")?.Trim() ?? "";
            var urlText      = Text(JSON, "url")?. Trim() ?? "";
            var given        = Text(JSON, "secret")?.Trim();
            var certificate  = Text(JSON, "certificate")?.Replace(":", "").Trim();

            if (!Uri.TryCreate(urlText, UriKind.Absolute, out var url) || (url.Scheme != "https" && url.Scheme != "http"))
                throw new ArgumentException($"'{urlText}' is no http(s) URL.");

            if (replication.Peers.Find(name) is not null)
                return Task.FromResult(Error(Request, HTTPStatusCode.Conflict, VirtualFileSystemError.AlreadyExists.ToString(), $"There is a server '{name}' already: remove it first."));

            var madeUp       = String.IsNullOrEmpty(given);
            var secret       = madeUp ? Peers.NewSecret() : given!;
            var peer         = replication.Peers.Add(name, url, secret, String.IsNullOrEmpty(certificate) ? null : certificate);

            Say(Request, Who, $"added the peer {peer.Name} at {peer.Url}");

            var json         = PeersJSON(Request);

            // Shown this once, to be given to the other server.
            if (madeUp)
                json["secret"] = secret;

            return Task.FromResult(JSONResponse(Request, HTTPStatusCode.Created, json));

        }

        private Task<HTTPResponse> RemovePeer(HTTPRequest    Request,
                                              Authenticated  Who,
                                              JObject        JSON)
        {

            var name = Uri.UnescapeDataString(Segments(Request, "v1/admin/peers").FirstOrDefault() ?? "");

            if (Options.Replication is not Replicator replication)
                return Task.FromResult(NoReplication(Request));

            if (!replication.Peers.Remove(name))
                return Task.FromResult(Error(Request, HTTPStatusCode.NotFound, VirtualFileSystemError.NotFound.ToString(), $"There is no server '{Printable(name)}'."));

            Say(Request, Who, $"removed the peer {name}");

            return Task.FromResult(NoContent(Request));

        }

        private async Task<HTTPResponse> SyncPeers(HTTPRequest    Request,
                                                   Authenticated  Who,
                                                   JObject        JSON)
        {

            if (Options.Replication is not Replicator replication)
                return NoReplication(Request);

            var json = new JObject();

            try
            {
                json["applied"] = await replication.SyncAsync(Request.CancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is HttpRequestException or ReplicationRetryException or InvalidDataException or IOException)
            {
                json["problem"] = e.Message;
            }

            json.Merge(PeersJSON(Request));

            return JSONResponse(Request, HTTPStatusCode.OK, json);

        }

        #endregion


        #region (private) AccountJSON / MountJSON / PeersJSON

        private async Task<JObject> AccountJSON(Account            Account,
                                                CancellationToken  CancellationToken)

            => new (
                   new JProperty("login",     Account.Login),
                   new JProperty("groups",    new JArray(Account.Groups)),
                   new JProperty("created",   Account.Created.ToUniversalTime().ToString("o")),
                   new JProperty("password",  Account.Password is not null),
                   new JProperty("quota",     Account.Quota),
                   new JProperty("used",      await FileSystem.Quotas.UsedAsync(Account.Login, CancellationToken).ConfigureAwait(false)),
                   new JProperty("sshKeys",   KeysForSignIn?.Of(Account.Login).Count ?? 0),
                   new JProperty("totp",      TotpForSignIn?.Of(Account.Login) is not null),
                   new JProperty("passkeys",  PasskeysForSignIn?.Of(Account.Login).Count ?? 0),
                   new JProperty("sessions",  Sessions.All.Count(session => session.Login == Account.Login))
               );

        private JObject MountJSON(Mount Mount)
        {

            var directory = FileSystem.ResolveDirectory(Mount.Directory);

            return new JObject(
                       new JProperty("path",       Mount.Path.ToString()),
                       new JProperty("directory",  directory),
                       new JProperty("available",  Directory.Exists(directory)),
                       new JProperty("grants",     new JArray(Mount.Grants.Select(grant => new JObject(
                                                       new JProperty("principal",  grant.Principal),
                                                       new JProperty("access",     MountTable.AccessName(grant.Access))
                                                   ))))
                   );

        }

        private JObject PeersJSON(HTTPRequest Request)

            => new (
                   new JProperty("available",    Options.Replication is not null),
                   new JProperty("node",         Options.Replication?.NodeId),
                   new JProperty("url",          Options.Administration!.Url?.Invoke() ?? $"http{(UsesTLS ? "s" : "")}://{Request.GetHeaderField("Host")}/"),
                   new JProperty("certificate",  Options.Administration!.Certificate?.Invoke()),
                   new JProperty("peers",        new JArray((Options.Replication?.Status() ?? []).Select(peer => new JObject(
                                                     new JProperty("name",         peer.Name),
                                                     new JProperty("url",          peer.Url.ToString()),
                                                     new JProperty("node",         peer.NodeId),
                                                     new JProperty("behind",       peer.Behind),
                                                     new JProperty("lastContact",  peer.LastContact?.ToUniversalTime().ToString("o")),
                                                     new JProperty("lastError",    peer.LastError),
                                                     new JProperty("applied",      peer.Applied),
                                                     new JProperty("conflicts",    peer.Conflicts)
                                                 ))))
               );

        #endregion

        #region (private) IsLastAdministrator(Account) and what is refused

        private Boolean IsLastAdministrator(Account Account)

            => IsAdministrator(Account) &&
               !FileSystem.Accounts.All.Any(other => other.Login != Account.Login && IsAdministrator(other));

        private HTTPResponse LastAdministrator(HTTPRequest Request, String Login)

            => Error(Request, HTTPStatusCode.Conflict, "LastAdministrator", $"'{Login}' is the last login of @{Options.Administration!.Group}: put another one into it first.");

        private static HTTPResponse NoSuchLogin(HTTPRequest Request, String Login)

            => Error(Request, HTTPStatusCode.NotFound, VirtualFileSystemError.NotFound.ToString(), $"There is no login '{Printable(Login)}'.");

        private static HTTPResponse NoSuchMount(HTTPRequest Request, VirtualPath Path)

            => Error(Request, HTTPStatusCode.NotFound, VirtualFileSystemError.NotFound.ToString(), $"There is no mount at '{Path}'.");

        private static HTTPResponse NoReplication(HTTPRequest Request)

            => Error(Request, HTTPStatusCode.Conflict, "NoReplication", "This server does not replicate.");

        private void Say(HTTPRequest    Request,
                         Authenticated  Who,
                         String         What)

            => Options.Logger.Log(LogLevel.Info, $"'{Who.Account.Login}' in the browser from {RemoteAddress(Request)} {What}.");

        #endregion

        #region (private static) What the requests carry

        private static String? Text(JObject  JSON,
                                    String   Name)

            => (JSON[Name] as JValue)?.Value switch {
                   null         => null,
                   String text  => text,
                   _            => throw new ArgumentException($"\"{Name}\" is a text.")
               };

        /// <summary>
        /// The password given, or one made up; null for neither.
        /// </summary>
        private static String? PasswordOf(JObject      JSON,
                                          out Boolean  MadeUp)
        {

            MadeUp = (JSON["generate"] as JValue)?.Value is true;

            if (MadeUp)
                return RandomNumberGenerator.GetString(PasswordCharacters, 20);

            var password = Text(JSON, "password");

            if (password is not null && !Accounts.IsPassword(password, out var problem))
                throw new ArgumentException(problem);

            return password;

        }

        private static IReadOnlyList<String> GroupsOf(JObject JSON)
        {

            if (JSON["groups"] is not JArray groups)
                return JSON["groups"] is null or JValue { Value: null }
                           ? []
                           : throw new ArgumentException("\"groups\" is a list of names.");

            return [ .. groups.Select(group => (group as JValue)?.Value is String name && Accounts.IsName(name.TrimStart('@'), out _)
                                                   ? name.TrimStart('@')
                                                   : throw new ArgumentException($"'{group}' is no name of a group: lower-case letters, digits, '.', '-' and '_'.")).
                               Distinct(StringComparer.Ordinal) ];

        }

        private static Int64? QuotaOf(JObject JSON)

            => (JSON["quota"] as JValue)?.Value switch {
                   null                        => null,
                   Int64 bytes when bytes >= 0 => bytes,
                   _                           => throw new ArgumentException("\"quota\" is a number of bytes, or null for none.")
               };

        private static IReadOnlyList<MountGrant> GrantsOf(JObject JSON)
        {

            if (JSON["grants"] is not JArray grants)
                throw new ArgumentException("\"grants\" says who may do what: [{\"principal\": \"alice\", \"@group\" or \"*\", \"access\": \"r\" or \"rw\"}].");

            var parsed = new List<MountGrant>();

            foreach (var grant in grants)
            {

                var principal = ((grant as JObject)?["principal"] as JValue)?.Value as String;

                if (!MountGrant.IsPrincipal(principal, out var problem))
                    throw new ArgumentException(problem);

                if (!MountTable.TryParseAccess(((grant as JObject)?["access"] as JValue)?.Value as String, out var access))
                    throw new ArgumentException($"'{principal}' may either \"r\" or \"rw\".");

                parsed.Add(new MountGrant(principal!, access));

            }

            if (parsed.Select(grant => grant.Principal).Distinct(StringComparer.Ordinal).Count() != parsed.Count)
                throw new ArgumentException("Somebody is among them twice.");

            return parsed;

        }

        private static VirtualPath MountPath(HTTPRequest Request)
        {

            var path = VirtualPath.Root;

            foreach (var segment in Segments(Request, "v1/admin/mounts"))
                path = path.Combine(Uri.UnescapeDataString(segment));

            return path;

        }

        private static String Describe(Mount Mount)

            => Mount.Grants.Count > 0
                   ? String.Join(", ", Mount.Grants)
                   : "nobody yet";

        #endregion

    }

}
