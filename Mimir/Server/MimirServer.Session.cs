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
using System.Security.Cryptography;
using System.Text;

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Hermod.HTTP;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// Signing in: a session cookie for the browser, HTTP Basic or an SSH key
    /// for every other client - and what all of them have to get past.
    /// </summary>
    /// <remarks>
    /// <para>
    /// POST /api/v1/session with {"login", "password"} signs a browser in, GET
    /// says who is signed in, DELETE signs out, and POST session/password with
    /// {"current", "new"} gives the login another password. The cookie is HttpOnly, Secure
    /// over TLS (and then named with the __Host- prefix, which pins it to this
    /// host and path) and SameSite=Strict.
    /// </para>
    /// <para>
    /// Clients that are no browser - curl, a sync client, later the WebDAV
    /// mounts of the operating systems - send their login with every request,
    /// as HTTP Basic - or a time-based one-time password of the login's TOTP
    /// secret, as "Authorization: TOTP" (Hermod's scheme), made anew for every
    /// request - or sign in once with an SSH key the login has, and send the
    /// session's token as a Bearer token: see MimirServer.KeySignIn.cs.
    /// Only they are challenged for Basic: a browser that receives
    /// a Basic challenge asks with a dialog of its own, and then sends what was
    /// typed there to this server from every page that links to it. A browser
    /// is challenged for a scheme of Mimir's own, MimirSession, for which no
    /// browser has a dialog - RFC 9110 wants a challenge in every 401.
    /// </para>
    /// <para>
    /// Against requests a foreign page makes the browser send - a form posted
    /// to this server, a script's fetch - every request that changes something
    /// has to come from this server's own pages: Sec-Fetch-Site, which every
    /// current browser sends, must not say cross-site or same-site, and an
    /// Origin, where there is one, must be this server. Clients that are no
    /// browser send neither.
    /// </para>
    /// </remarks>
    public sealed partial class MimirServer
    {

        #region Data

        /// <summary>
        /// Who a request is from: the login, and the session where it came with one.
        /// </summary>
        private sealed record Authenticated(Account   Account,
                                            Session?  Session,
                                            String    Via      = "basic");

        /// <summary>
        /// Basic credentials checked lately: PBKDF2 at 600 000 iterations is a
        /// third of a second, and a client that sends its login with every
        /// request would pay it for every request. Keyed by a hash of login and
        /// password, so the passwords are not kept; the password hash of the
        /// login is kept beside it, so a new password ends it.
        /// </summary>
        private readonly ConcurrentDictionary<String, (String Stamp, DateTimeOffset Until)> basicCache = new (StringComparer.Ordinal);

        private static readonly TimeSpan BasicCacheTime = TimeSpan.FromMinutes(5);

        #endregion

        #region Properties

        /// <summary>
        /// The name of the session cookie: with the __Host- prefix over TLS,
        /// which a browser accepts only from a secure origin and only for this
        /// host.
        /// </summary>
        public String CookieName
            => UsesTLS ? "__Host-mimir-session" : "mimir-session";

        #endregion


        #region (private) MapSession(API)

        private void MapSession(HTTPAPI API)
        {

            API.AddHandler(HTTPPath.Root + "v1/session",  SignIn,                                    HTTPMethod.POST);
            API.AddHandler(HTTPPath.Root + "v1/session",  Protected(GetSession, Changes: false),     HTTPMethod.GET);
            API.AddHandler(HTTPPath.Root + "v1/session",  SignOut,                                   HTTPMethod.DELETE);

            API.AddHandler(HTTPPath.Root + "v1/session/password",   Protected(ChangePassword, Changes: true),  HTTPMethod.POST);
            API.AddHandler(HTTPPath.Root + "v1/session/challenge",  Challenge,                       HTTPMethod.POST);
            API.AddHandler(HTTPPath.Root + "v1/session/key",        SignInWithKey,                   HTTPMethod.POST);

        }

        #endregion

        #region (private) SignIn(Request)

        private async Task<HTTPResponse> SignIn(HTTPRequest Request)
        {

            if (IsCrossSite(Request))
                return CrossSite(Request);

            var address = RemoteAddress(Request);

            if (throttle.IsBlocked(address, out var retryAfter))
                return TooManyAttempts(Request, retryAfter);

            var json      = await ReadJSON(Request).ConfigureAwait(false);
            var login     = (json?["login"]    as JValue)?.Value as String;
            var password  = (json?["password"] as JValue)?.Value as String;

            if (login is null || password is null)
                return Error(Request, HTTPStatusCode.BadRequest, "BadRequest", "Sign in with {\"login\": \"...\", \"password\": \"...\"}.");

            if (FileSystem.Accounts.Authenticate(login, password) is not Account account)
            {

                throttle.Failed(address);
                Options.Logger.Log(LogLevel.Warning, $"Sign-in as '{Printable(login)}' from {address} failed: wrong login or password.");

                return Unauthorized(Request, "Wrong login or password.");

            }

            var session = Sessions.Create(account, address);

            Options.Logger.Log(LogLevel.Info, $"'{account.Login}' signed in from {address}.");

            return JSONResponse(Request,
                                HTTPStatusCode.OK,
                                await SessionJSON(account, session, Request.CancellationToken).ConfigureAwait(false),
                                response => response.SetCookie = HTTPCookies.Create(SessionCookie(session.Token, Options.SessionMaxAge)));

        }

        #endregion

        #region (private) GetSession(Request, Who)

        private async Task<HTTPResponse> GetSession(HTTPRequest    Request,
                                                    Authenticated  Who)
        {

            return JSONResponse(Request,
                                HTTPStatusCode.OK,
                                await SessionJSON(Who.Account, Who.Session, Request.CancellationToken, Who.Via).ConfigureAwait(false));

        }

        #endregion

        #region (private) SignOut(Request)

        /// <summary>
        /// The session ended and its cookie taken back - also for a cookie that
        /// names no session any more, so that signing out always works.
        /// </summary>
        private Task<HTTPResponse> SignOut(HTTPRequest Request)
        {

            if (IsCrossSite(Request))
                return Task.FromResult(CrossSite(Request));

            if (CookieToken(Request) is String token &&
                Sessions.Find(token, FileSystem.Accounts) is (Session session, _))
            {
                Sessions.Remove(token);
                Options.Logger.Log(LogLevel.Info, $"'{session.Login}' signed out.");
            }

            return Task.FromResult(NoContent(Request, response => response.SetCookie = HTTPCookies.Create(SessionCookie("", TimeSpan.Zero))));

        }

        #endregion


        #region (private) ChangePassword(Request, Who)

        /// <summary>
        /// Another password for the login signed in, for who knows the one it
        /// has. It ends every other session of the login - whoever changes a
        /// password because somebody else has it wants just that - and this
        /// browser goes on with a new one.
        /// </summary>
        private async Task<HTTPResponse> ChangePassword(HTTPRequest    Request,
                                                        Authenticated  Who)
        {

            var json      = await ReadJSON(Request).ConfigureAwait(false);
            var current   = (json?["current"] as JValue)?.Value as String;
            var password  = (json?["new"]     as JValue)?.Value as String;

            if (password is null)
                return Error(Request, HTTPStatusCode.BadRequest, "BadRequest", "Change it with {\"current\": \"...\", \"new\": \"...\"}.");

            if (Who.Account.Password is null)
                return Error(Request, HTTPStatusCode.Conflict, "NoPassword", "This login has no password to change: who administers the server can give it one.");

            if (ConfirmPassword(Request, Who, current) is HTTPResponse wrong)
                return wrong;

            if (!Accounts.IsPassword(password, out var tooShort))
                return Error(Request, HTTPStatusCode.BadRequest, "BadPassword", tooShort);

            var account  = FileSystem.Accounts.SetPassword(Who.Account.Login, password);
            var address  = RemoteAddress(Request);
            var ended    = Sessions.RemoveAll(account.Login);

            Options.Logger.Log(LogLevel.Info, $"'{account.Login}' changed its password from {address}.");

            if (Who.Session is not Session before || CookieToken(Request) is null)
                return NoContent(Request);

            var session  = Sessions.Create(account, address, before.KeyBlob, before.Passkey);
            var answer   = await SessionJSON(account, session, Request.CancellationToken).ConfigureAwait(false);

            answer["ended"] = Math.Max(0, ended - 1);

            return JSONResponse(Request,
                                HTTPStatusCode.OK,
                                answer,
                                response => response.SetCookie = HTTPCookies.Create(SessionCookie(session.Token, Options.SessionMaxAge)));

        }

        #endregion

        #region (private) ConfirmPassword(Request, Who, Password)

        /// <summary>
        /// Null where the password is the one of the login signed in - or where
        /// it has none - and the answer to send instead otherwise. A wrong one
        /// counts as at the sign-in: a browser left open is no place to guess at.
        /// </summary>
        private HTTPResponse? ConfirmPassword(HTTPRequest    Request,
                                              Authenticated  Who,
                                              String?        Password)
        {

            if (Who.Account.Password is null)
                return null;

            var address = RemoteAddress(Request);

            if (throttle.IsBlocked(address, out var retryAfter))
                return TooManyAttempts(Request, retryAfter);

            if (Password is not null && FileSystem.Accounts.Authenticate(Who.Account.Login, Password) is not null)
                return null;

            if (!String.IsNullOrEmpty(Password))
            {
                throttle.Failed(address);
                Options.Logger.Log(LogLevel.Warning, $"Wrong password of '{Who.Account.Login}', signed in from {address}, where it was asked for once more.");
            }

            return Error(Request, HTTPStatusCode.Forbidden, "WrongPassword", "That is not the password you have now.");

        }

        #endregion


        #region (private) Protected(Handler, Changes)

        /// <summary>
        /// A handler that is only for somebody signed in; and, where it changes
        /// something, only for requests from this server's own pages. A
        /// VirtualFileSystemException it throws is answered with its status code.
        /// </summary>
        private HTTPDelegate Protected(Func<HTTPRequest, Authenticated, Task<HTTPResponse>>  Handler,
                                       Boolean                                              Changes)

            => async request => {

                   if (Changes && IsCrossSite(request))
                       return CrossSite(request);

                   if (Authenticate(request, out var who) is HTTPResponse refused)
                       return refused;

                   try
                   {
                       return await Handler(request, who!).ConfigureAwait(false);
                   }
                   catch (VirtualFileSystemException e)
                   {
                       return FileSystemError(request, e);
                   }

               };

        #endregion

        #region (private) Authenticate(Request, out Who)

        /// <summary>
        /// Who sent the request: by its session cookie, a session's token as
        /// a Bearer token, or HTTP Basic. Null with Who set, or the answer to
        /// send instead.
        /// </summary>
        private HTTPResponse? Authenticate(HTTPRequest         Request,
                                           out Authenticated?  Who)
        {

            Who = null;

            if (CookieToken(Request) is String token &&
                Sessions.Find(token, FileSystem.Accounts) is (Session session, Account sessionAccount))
            {
                Who = new Authenticated(sessionAccount, session);
                return null;
            }

            if (Request.Authorization is HTTPBearerAuthentication bearer)
            {

                if (Sessions.Find(bearer.Token, FileSystem.Accounts) is not (Session bearerSession, Account bearerAccount))
                    return Unauthorized(Request, "The session ended: sign in again.");

                if (KeyStillCounts(Request, bearerSession) is String ended)
                {
                    Sessions.Remove(bearer.Token);
                    Options.Logger.Log(LogLevel.Info, $"Ended the session of '{bearerSession.Login}': {ended}.");
                    return Unauthorized(Request, $"The session ended: {ended}.");
                }

                Who = new Authenticated(bearerAccount, bearerSession);
                return null;

            }

            if (Request.Authorization is HTTPTOTPAuthentication totp)
            {

                var address = RemoteAddress(Request);

                if (throttle.IsBlocked(address, out var retryAfter))
                    return TooManyAttempts(Request, retryAfter);

                if (FileSystem.Accounts.Find(totp.Login) is not Account totpAccount ||
                    TotpForSignIn?.Verify(totp.Login, totp.TOTP) != true)
                {

                    throttle.Failed(address);
                    Options.Logger.Log(LogLevel.Warning, $"A one-time password as '{Printable(totp.Login)}' from {address} failed: wrong login or one-time password.");

                    return Unauthorized(Request, "Wrong login or one-time password.");

                }

                Who = new Authenticated(totpAccount, null, "totp");
                return null;

            }

            if (Request.Authorization is HTTPBasicAuthentication basic)
            {

                if (SignInBasic(Request, basic, Unauthorized, out var account) is HTTPResponse refused)
                    return refused;

                Who = new Authenticated(account!, null);
                return null;

            }

            return Unauthorized(Request, "Sign in first: POST /api/v1/session, or HTTP Basic.");

        }

        #endregion

        #region (private) SignInBasic(Request, Basic, Refused, out Account)

        /// <summary>
        /// The login of HTTP Basic credentials - null with the Account set, or
        /// the answer to send instead: wrong passwords count against the
        /// address, as at every sign-in.
        /// </summary>
        /// <param name="Request">The request.</param>
        /// <param name="Basic">Its credentials.</param>
        /// <param name="Refused">The answer to a wrong login or password, with the message.</param>
        /// <param name="Account">The login.</param>
        private HTTPResponse? SignInBasic(HTTPRequest                              Request,
                                          HTTPBasicAuthentication                  Basic,
                                          Func<HTTPRequest, String, HTTPResponse>  Refused,
                                          out Account?                             Account)
        {

            Account = null;

            var address = RemoteAddress(Request);

            if (throttle.IsBlocked(address, out var retryAfter))
                return TooManyAttempts(Request, retryAfter);

            if (CheckBasic(Basic.Username, Basic.Password) is not Account account)
            {

                throttle.Failed(address);
                Options.Logger.Log(LogLevel.Warning, $"HTTP Basic as '{Printable(Basic.Username)}' from {address} failed: wrong login or password.");

                return Refused(Request, "Wrong login or password.");

            }

            Account = account;
            return null;

        }

        #endregion

        #region (private) CheckBasic(Login, Password)

        private Account? CheckBasic(String Login,
                                    String Password)
        {

            var key  = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{Login}\0{Password}")));
            var now  = (Options.Clock ?? TimeProvider.System).GetUtcNow();

            if (basicCache.TryGetValue(key, out var cached) &&
                cached.Until > now &&
                FileSystem.Accounts.Find(Login) is Account known &&
                (known.Password?.ToString() ?? "") == cached.Stamp)
            {
                return known;
            }

            basicCache.TryRemove(key, out _);

            if (FileSystem.Accounts.Authenticate(Login, Password) is not Account account)
                return null;

            if (basicCache.Count > 1_000)
                foreach (var (oldKey, old) in basicCache)
                    if (old.Until <= now)
                        basicCache.TryRemove(oldKey, out _);

            basicCache[key] = (account.Password?.ToString() ?? "", now + BasicCacheTime);

            return account;

        }

        #endregion

        #region (private) IsCrossSite(Request)

        /// <summary>
        /// Whether a browser sent the request for a page of another site.
        /// </summary>
        private static Boolean IsCrossSite(HTTPRequest Request)
        {

            var site = Request.GetHeaderField("Sec-Fetch-Site")?.Trim().ToLowerInvariant();

            if (site is "cross-site" or "same-site")
                return true;

            if (Request.Origin is not String origin)
                return false;

            if (!Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var uri))
                return true;

            var host = Request.GetHeaderField("Host")?.Trim();

            return host is null ||
                   !String.Equals(uri.Authority, host, StringComparison.OrdinalIgnoreCase);

        }

        #endregion


        #region (private) CookieToken(Request) / SessionCookie(Token, MaxAge)

        private String? CookieToken(HTTPRequest Request)
        {

            var value = Request.Cookies.Get(HTTPCookieName.Parse(CookieName))?.Value;

            return String.IsNullOrEmpty(value) ? null : value;

        }

        private HTTPCookie SessionCookie(String    Token,
                                         TimeSpan  MaxAge)

            => HTTPCookie.Create(HTTPCookieName.Parse(CookieName),
                                 Token,
                                 MaxAge:    (Int64) MaxAge.TotalSeconds,
                                 Path:      "/",
                                 Secure:    UsesTLS,
                                 HTTPOnly:  true,
                                 SameSite:  "Strict");

        #endregion

        #region (private) SessionJSON(Account, Session)

        /// <summary>
        /// Who is signed in - as the sign-in answers it, and GET /api/v1/session.
        /// </summary>
        private async Task<JObject> SessionJSON(Account            Account,
                                                Session?           Session,
                                                CancellationToken  CancellationToken,
                                                String             Via                = "basic")
        {

            var json = new JObject(
                           new JProperty("login",   Account.Login),
                           new JProperty("groups",  new JArray(Account.Groups)),
                           new JProperty("via",     Session is null           ? Via
                                                  : Session.KeyBlob is not null ? "key"
                                                  : Session.Passkey is not null ? "passkey"
                                                  :                               "session"),
                           new JProperty("password",  Account.Password is not null),
                           new JProperty("passkeys",  PasskeysForSignIn is not null),
                           new JProperty("keepDays",  FileSystem.Versions.KeepFor.TotalDays),
                           new JProperty("admin",     IsAdministrator(Account))
                       );

            if (Session is not null)
                json["expires"] = Sessions.Expires(Session).ToString("o");

            // What the login may keep in /home, and keeps - for the frontend's
            // bar, and for a sync client that wants to know before it uploads.
            var (quota, used) = await FileSystem.For(Account).QuotaAsync(CancellationToken).ConfigureAwait(false);

            json["quota"] = new JObject(
                                new JProperty("limit",  quota is Int64 limit ? limit : null),
                                new JProperty("used",   used)
                            );

            return json;

        }

        #endregion

        #region (private) Unauthorized / TooManyAttempts / CrossSite / FileSystemError

        /// <summary>
        /// 401 - challenging for HTTP Basic only clients that are no browser,
        /// which are told by the Sec-Fetch-Site every current browser sends.
        /// A browser gets a challenge too, as RFC 9110, Section 15.5.2 wants -
        /// of the scheme MimirSession, the sign-in of POST session, for which
        /// it shows no dialog of its own.
        /// </summary>
        private HTTPResponse Unauthorized(HTTPRequest  Request,
                                          String       Message)
        {

            var realm = Options.ServerName.Replace("\\", "").Replace("\"", "");

            return Error(Request,
                         HTTPStatusCode.Unauthorized,
                         "Unauthorized",
                         Message,
                         response => response.Set("WWW-Authenticate",
                                                  Request.GetHeaderField("Sec-Fetch-Site") is null
                                                      ? $"Basic realm=\"{realm}\", charset=\"UTF-8\""
                                                      : $"MimirSession realm=\"{realm}\""));

        }

        private static HTTPResponse TooManyAttempts(HTTPRequest  Request,
                                                    TimeSpan     RetryAfter)
        {

            var seconds = (Int64) Math.Ceiling(RetryAfter.TotalSeconds);

            return Error(Request,
                         HTTPStatusCode.TooManyRequests,
                         "TooManyAttempts",
                         $"Too many wrong passwords from this address: try again in {seconds} seconds.",
                         response => response.Set("Retry-After", seconds.ToString()));

        }

        private static HTTPResponse CrossSite(HTTPRequest Request)

            => Error(Request,
                     HTTPStatusCode.Forbidden,
                     "CrossSite",
                     "A request that changes something has to come from this server's own pages.");

        /// <summary>
        /// What the virtual file system refused, with its HTTP status code.
        /// </summary>
        private static HTTPResponse FileSystemError(HTTPRequest                    Request,
                                                    VirtualFileSystemException     Exception,
                                                    Action<HTTPResponse.Builder>?  Decorate   = null)

            => Error(Request,
                     StatusOf(Exception.Error),
                     Exception.Error.ToString(),
                     Exception.Message,
                     Decorate);

        /// <summary>
        /// The status code of what the virtual file system refused - over HTTP,
        /// and as the sync subsystem of SSH tells it.
        /// </summary>
        internal static HTTPStatusCode StatusOf(VirtualFileSystemError Error)

            => Error switch {
                   VirtualFileSystemError.NotFound            => HTTPStatusCode.NotFound,
                   VirtualFileSystemError.AccessDenied        => HTTPStatusCode.Forbidden,
                   VirtualFileSystemError.InvalidPath         => HTTPStatusCode.BadRequest,
                   VirtualFileSystemError.Unavailable         => HTTPStatusCode.ServiceUnavailable,
                   VirtualFileSystemError.Locked              => HTTPStatusCode.Locked,
                   VirtualFileSystemError.PreconditionFailed  => HTTPStatusCode.PreconditionFailed,
                   VirtualFileSystemError.QuotaExceeded       => HTTPStatusCode.InsufficientStorage,
                   VirtualFileSystemError.DigestMismatch      => HTTPStatusCode.BadRequest,
                   _                                          => HTTPStatusCode.Conflict
               };

        #endregion

        #region (private static) RemoteAddress(Request) / (internal static) Printable(Text)

        private static String RemoteAddress(HTTPRequest Request)

            => Request.RemoteSocket.IPAddress.ToString();

        /// <summary>
        /// Something a client sent, fit for a log line: no line breaks or other
        /// control characters, and not longer than a login can be - or than
        /// the given number of characters.
        /// </summary>
        internal static String Printable(String  Text,
                                         Int32   MaxLength   = 40)
        {

            var printable = new String([ .. Text.Where(c => !Char.IsControl(c)) ]);

            return printable.Length > MaxLength
                       ? printable[..MaxLength] + "..."
                       : printable;

        }

        #endregion

    }

}
