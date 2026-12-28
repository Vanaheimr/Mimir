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

using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Hermod.Passkeys;
using org.GraphDefined.Vanaheimr.Illias;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// Passkeys: signing in to the frontend with a finger, a face or a security
    /// key instead of the password.
    /// </summary>
    /// <remarks>
    /// <list type="table">
    ///   <item><term>POST /api/v1/session/passkey/options</term><description>what navigator.credentials.get() is to be asked for, good for one sign-in within two minutes</description></item>
    ///   <item><term>POST /api/v1/session/passkey</term><description>{"ceremony", "credential"}: signs the browser in, as the password does</description></item>
    ///   <item><term>GET /api/v1/passkeys</term><description>the passkeys of the login signed in</description></item>
    ///   <item><term>POST /api/v1/passkeys/options</term><description>{"password"}: what navigator.credentials.create() is to be asked for</description></item>
    ///   <item><term>POST /api/v1/passkeys</term><description>{"ceremony", "name", "credential"}: the new passkey kept</description></item>
    ///   <item><term>DELETE /api/v1/passkeys/{id}</term><description>one of them gone, and the sessions it began with it</description></item>
    /// </list>
    /// <para>
    /// A passkey stands for the password and a second factor in one, so the
    /// authenticator has to check who holds it - a PIN, a finger, a face -
    /// every time: a security key found in the street signs nobody in.
    /// </para>
    /// <para>
    /// A new one asks for the login's password once more: a browser left
    /// signed in is no way to one that outlives the session.
    /// </para>
    /// <para>
    /// Every passkey is for one domain - the host name the browser was at, or
    /// <see cref="MimirServerOptions.PasskeyDomain"/> - and the authenticator
    /// signs for no other: a page that looks like this server's gets nothing
    /// it could use here. The domain comes from the request's Host, which a
    /// page elsewhere could choose; what it could not choose is the origin the
    /// browser puts under the signature, and that has to be the same.
    /// </para>
    /// </remarks>
    public sealed partial class MimirServer
    {

        #region Data

        /// <summary>
        /// What was asked of an authenticator and not answered yet.
        /// </summary>
        private sealed record PasskeyCeremony(Ceremony  Ceremony,
                                              String    Domain,
                                              String?   Login,
                                              String    Address);

        private readonly ConcurrentDictionary<String, PasskeyCeremony> passkeyCeremonies = new (StringComparer.Ordinal);

        #endregion


        #region (private) MapPasskeys(API)

        private void MapPasskeys(HTTPAPI API)
        {

            API.AddHandler(HTTPPath.Root + "v1/session/passkey/options",  PasskeySignInOptions,                        HTTPMethod.POST);
            API.AddHandler(HTTPPath.Root + "v1/session/passkey",          SignInWithPasskey,                           HTTPMethod.POST);

            API.AddHandler(HTTPPath.Root + "v1/passkeys",                 Protected(ListPasskeys,    Changes: false),  HTTPMethod.GET);
            API.AddHandler(HTTPPath.Root + "v1/passkeys",                 Protected(AddPasskey,      Changes: true),   HTTPMethod.POST);
            API.AddHandler(HTTPPath.Root + "v1/passkeys/options",         Protected(PasskeyOptions,  Changes: true),   HTTPMethod.POST);
            API.AddHandler(HTTPPath.Root + "v1/passkeys/{id}",            Protected(RemovePasskey,   Changes: true),   HTTPMethod.DELETE);

        }

        #endregion


        #region (private) PasskeySignInOptions(Request)

        private Task<HTTPResponse> PasskeySignInOptions(HTTPRequest Request)
        {

            if (IsCrossSite(Request))
                return Task.FromResult(CrossSite(Request));

            var address = RemoteAddress(Request);

            if (throttle.IsBlocked(address, out var retryAfter))
                return Task.FromResult(TooManyAttempts(Request, retryAfter));

            if (PasskeysForSignIn is null)
                return Task.FromResult(NoPasskeys(Request));

            if (Settings(Request) is not WebAuthnSettings settings)
                return Task.FromResult(NoPasskeyDomain(Request));

            if (Begin(Request, CeremonyType.Authentication, settings, null, out var refused) is not Ceremony ceremony)
                return Task.FromResult(refused!);

            return Task.FromResult(JSONResponse(Request,
                                                HTTPStatusCode.OK,
                                                new JObject(
                                                    new JProperty("ceremony",  ceremony.Id),
                                                    new JProperty("options",   WebAuthn.RequestOptions(settings, ceremony).ToJSON())
                                                )));

        }

        #endregion

        #region (private) SignInWithPasskey(Request)

        private async Task<HTTPResponse> SignInWithPasskey(HTTPRequest Request)
        {

            if (IsCrossSite(Request))
                return CrossSite(Request);

            var address = RemoteAddress(Request);

            if (throttle.IsBlocked(address, out var retryAfter))
                return TooManyAttempts(Request, retryAfter);

            if (PasskeysForSignIn is not Passkeys passkeys)
                return NoPasskeys(Request);

            var json        = await ReadJSON(Request).ConfigureAwait(false);
            var id          = (json?["ceremony"] as JValue)?.Value as String;
            var credential  = json?["credential"] as JObject;

            if (id is null || credential is null)
                return Error(Request, HTTPStatusCode.BadRequest, "BadRequest", "Sign in with {\"ceremony\": \"...\", \"credential\": {...}}, as navigator.credentials.get() gave it.");

            if (Take(id, CeremonyType.Authentication) is not PasskeyCeremony begun ||
                Settings(Request) is not WebAuthnSettings settings ||
                settings.RpId != begun.Domain)
                return Unauthorized(Request, "That took too long: try again.");

            // A passkey says whose it is; the signature then has to be one of
            // a passkey that login has, for this domain.
            var login    = LoginOf(credential);
            var account  = login is not null ? FileSystem.Accounts.Find(login) : null;
            var passkey  = account is not null
                               ? passkeys.Find(account.Login, (credential["id"] as JValue)?.Value as String ?? "")
                               : null;

            AssertionResult? result = null;

            var why      = account is null                                  ? "no such login"
                         : passkey is null                                  ? "the login does not have it"
                         : passkey.Domain != begun.Domain                   ? $"it is for {passkey.Domain}, not for {begun.Domain}"
                         : WebAuthn.TryVerifyAuthentication(settings, begun.Ceremony, credential, passkey.Passkey, User_Id.Parse(account.Login), out result, out var problem)
                                                                            ? null
                         :                                                    problem;

            if (why is not null)
            {

                throttle.Failed(address);
                Options.Logger.Log(LogLevel.Warning, $"Sign-in with a passkey as '{Printable(login ?? "?")}' from {address} failed: {why}.");

                return Unauthorized(Request, "This passkey does not sign in here.");

            }

            // The session first: what is written next is looked at by whoever
            // ends the sessions of passkeys that are gone.
            var session = Sessions.Create(account!, address, Passkey: passkey!.Passkey.Id);

            passkeys.Used(account!.Login, passkey.Passkey.Id, result!.SignCount, result.BackedUp, Now);

            Options.Logger.Log(LogLevel.Info, $"'{account.Login}' signed in with the passkey '{Printable(passkey.Passkey.Name)}' from {address}.");

            return JSONResponse(Request,
                                HTTPStatusCode.OK,
                                await SessionJSON(account, session, Request.CancellationToken).ConfigureAwait(false),
                                response => response.SetCookie = HTTPCookies.Create(SessionCookie(session.Token, Options.SessionMaxAge)));

        }

        #endregion


        #region (private) ListPasskeys(Request, Who)

        private Task<HTTPResponse> ListPasskeys(HTTPRequest    Request,
                                                Authenticated  Who)

            => Task.FromResult(PasskeysForSignIn is Passkeys passkeys
                                   ? JSONResponse(Request,
                                                  HTTPStatusCode.OK,
                                                  new JObject(
                                                      new JProperty("domain",    Settings(Request)?.RpId),
                                                      new JProperty("passkeys",  new JArray(passkeys.Of(Who.Account.Login).Select(PasskeyJSON)))
                                                  ))
                                   : NoPasskeys(Request));

        #endregion

        #region (private) PasskeyOptions(Request, Who)

        private async Task<HTTPResponse> PasskeyOptions(HTTPRequest    Request,
                                                        Authenticated  Who)
        {

            if (PasskeysForSignIn is not Passkeys passkeys)
                return NoPasskeys(Request);

            if (Settings(Request) is not WebAuthnSettings settings)
                return NoPasskeyDomain(Request);

            var json = await ReadJSON(Request).ConfigureAwait(false);

            if (ConfirmPassword(Request, Who, (json?["password"] as JValue)?.Value as String) is HTTPResponse wrong)
                return wrong;

            if (Begin(Request, CeremonyType.Registration, settings, Who.Account.Login, out var refused) is not Ceremony ceremony)
                return refused!;

            return JSONResponse(Request,
                                HTTPStatusCode.OK,
                                new JObject(
                                    new JProperty("ceremony",  ceremony.Id),
                                    new JProperty("options",   WebAuthn.CreationOptions(settings,
                                                                                        ceremony,
                                                                                        User_Id.Parse(Who.Account.Login),
                                                                                        Who.Account.Login,
                                                                                        ExistingPasskeys: passkeys.Of(Who.Account.Login).
                                                                                                                   Where (passkey => passkey.Domain == settings.RpId).
                                                                                                                   Select(passkey => passkey.Passkey)).ToJSON())
                                ));

        }

        #endregion

        #region (private) AddPasskey(Request, Who)

        private async Task<HTTPResponse> AddPasskey(HTTPRequest    Request,
                                                    Authenticated  Who)
        {

            if (PasskeysForSignIn is not Passkeys passkeys)
                return NoPasskeys(Request);

            var json        = await ReadJSON(Request).ConfigureAwait(false);
            var id          = (json?["ceremony"] as JValue)?.Value as String;
            var name        = ((json?["name"]    as JValue)?.Value as String)?.Trim();
            var credential  = json?["credential"] as JObject;

            if (id is null || credential is null || name?.Length > Passkey.MaxNameLength || name?.Any(Char.IsControl) == true)
                return Error(Request, HTTPStatusCode.BadRequest, "BadRequest",
                             $"Add a passkey with {{\"ceremony\": \"...\", \"name\": \"{Passkey.MaxNameLength} characters at most\", \"credential\": {{...}}}}, as navigator.credentials.create() gave it.");

            if (Take(id, CeremonyType.Registration) is not PasskeyCeremony begun ||
                begun.Login != Who.Account.Login ||
                Settings(Request) is not WebAuthnSettings settings ||
                settings.RpId != begun.Domain)
                return Error(Request, HTTPStatusCode.Conflict, "PasskeyExpired", "That took too long: try again.");

            if (!WebAuthn.TryVerifyRegistration(settings, begun.Ceremony, credential, String.IsNullOrEmpty(name) ? "Passkey" : name, out var passkey, out var problem))
                return Error(Request, HTTPStatusCode.BadRequest, "BadPasskey", problem);

            var added = new LoginPasskey(passkey with { CreatedAt = Now }, begun.Domain);

            try
            {
                passkeys.Add(Who.Account.Login, added);
            }
            catch (ArgumentException e)
            {
                return Error(Request, HTTPStatusCode.Conflict, "BadPasskey", e.Message);
            }

            Options.Logger.Log(LogLevel.Info, $"'{Who.Account.Login}' added the passkey '{Printable(passkey.Name)}' for {begun.Domain} from {RemoteAddress(Request)}.");

            return JSONResponse(Request, HTTPStatusCode.Created, PasskeyJSON(added));

        }

        #endregion

        #region (private) RemovePasskey(Request, Who)

        private Task<HTTPResponse> RemovePasskey(HTTPRequest    Request,
                                                 Authenticated  Who)
        {

            var id = Uri.UnescapeDataString(Segments(Request, "v1/passkeys").FirstOrDefault() ?? "");

            if (PasskeysForSignIn?.Remove(Who.Account.Login, id) != true)
                return Task.FromResult(Error(Request, HTTPStatusCode.NotFound, "NotFound", "There is no such passkey of yours."));

            Options.Logger.Log(LogLevel.Info, $"'{Who.Account.Login}' removed a passkey from {RemoteAddress(Request)}.");

            return Task.FromResult(NoContent(Request));

        }

        #endregion


        #region (private) PasskeysForSignIn / PasskeysChanged(Login)

        private Passkeys? PasskeysForSignIn

            => (Options.Passkeys ?? Options.Replication?.Passkeys) is { Directory: not null } passkeys
                   ? passkeys
                   : null;

        private void PasskeysChanged(String Login)
        {
            if (PasskeysForSignIn is Passkeys passkeys)
                Sessions.RemoveWithoutPasskey(Login, [ .. passkeys.Of(Login).Select(passkey => passkey.Passkey.Id) ]);
        }

        #endregion

        #region (private) Settings(Request)

        /// <summary>
        /// The domain and the origin of the request, as WebAuthn wants them -
        /// or null where the server is at an address and not at a name, for
        /// which there are no passkeys.
        /// </summary>
        private WebAuthnSettings? Settings(HTTPRequest Request)
        {

            var host = Request.GetHeaderField("Host")?.Trim().ToLowerInvariant();

            if (String.IsNullOrEmpty(host) || host.Contains('[') || !Uri.TryCreate($"https://{host}/", UriKind.Absolute, out var uri))
                return null;

            var name = uri.Host;

            if (IPAddress.TryParse(name, out _))
                return null;

            var domain = Options.PasskeyDomain?.Trim('.').ToLowerInvariant() is String given &&
                         (name == given || name.EndsWith($".{given}", StringComparison.Ordinal))
                             ? given
                             : name;

            // Without TLS here, a proxy speaks it for this server - or it is
            // localhost, the one place a browser does without.
            return new WebAuthnSettings(domain,
                                        Options.ServerName,
                                        UsesTLS ? [ $"https://{host}" ] : [ $"https://{host}", $"http://{host}" ],
                                        RequireUserVerification: true);

        }

        #endregion

        #region (private) Begin(...) / Take(Id, Type)

        /// <summary>
        /// A challenge - as many as with SSH keys, and no more: whoever asks
        /// for them without ever answering takes them from nobody else.
        /// </summary>
        private Ceremony? Begin(HTTPRequest        Request,
                                CeremonyType       Type,
                                WebAuthnSettings   Settings,
                                String?            Login,
                                out HTTPResponse?  Refused)
        {

            var now      = Now;
            var counted  = LoginThrottle.KeyOf(RemoteAddress(Request));

            lock (passkeyCeremonies)
            {

                foreach (var (old, begun) in passkeyCeremonies)
                    if (begun.Ceremony.ExpiresAt <= now)
                        passkeyCeremonies.TryRemove(old, out _);

                // The newest counts: a visitor who went to another page and
                // came back is not to wait for the ones never answered.
                var given = passkeyCeremonies.Values.Where(begun => begun.Address == counted).OrderBy(begun => begun.Ceremony.ExpiresAt).ToArray();

                foreach (var begun in given.Take(given.Length - MaxChallengesPerAddress + 1))
                    passkeyCeremonies.TryRemove(begun.Ceremony.Id, out _);

                if (passkeyCeremonies.Count >= MaxChallenges)
                {
                    Refused = Error(Request, HTTPStatusCode.ServiceUnavailable, "TooManyChallenges", "Too many sign-ins at once: try again in a minute.");
                    return null;
                }

                var ceremony = new Ceremony(Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16)),
                                            Type,
                                            RandomNumberGenerator.GetBytes(32),
                                            Login is not null ? User_Id.Parse(Login) : null,
                                            now + ChallengeLifetime);

                passkeyCeremonies[ceremony.Id] = new PasskeyCeremony(ceremony, Settings.RpId, Login, counted);

                Refused = null;
                return ceremony;

            }

        }

        /// <summary>
        /// The challenge, used up - whatever comes of it - where it is still good.
        /// </summary>
        private PasskeyCeremony? Take(String        Id,
                                      CeremonyType  Type)

            => passkeyCeremonies.TryRemove(Id, out var begun) && begun.Ceremony.Type == Type && begun.Ceremony.ExpiresAt > Now
                   ? begun
                   : null;

        #endregion

        #region (private static) LoginOf(Credential) / PasskeyJSON(Passkey) / NoPasskeys(Request) / NoPasskeyDomain(Request)

        /// <summary>
        /// The login a passkey says it is for: the user handle it was made with.
        /// </summary>
        private static String? LoginOf(JObject Credential)
        {

            if (((Credential["response"] as JObject)?["userHandle"] as JValue)?.Value is not String handle || handle.Length > 128)
                return null;

            try
            {
                return Encoding.UTF8.GetString(Base64Url.DecodeFromChars(handle));
            }
            catch (FormatException)
            {
                return null;
            }

        }

        private static JObject PasskeyJSON(LoginPasskey Passkey)

            => new (
                   new JProperty("id",        Passkey.Passkey.Id),
                   new JProperty("name",      Passkey.Passkey.Name),
                   new JProperty("domain",    Passkey.Domain),
                   new JProperty("created",   Passkey.Passkey.CreatedAt.ToUniversalTime().ToString("o")),
                   new JProperty("lastUsed",  Passkey.Passkey.LastUsedAt?.ToUniversalTime().ToString("o")),
                   new JProperty("synced",    Passkey.Passkey.BackedUp)
               );

        private static HTTPResponse NoPasskeys(HTTPRequest Request)

            => Error(Request, HTTPStatusCode.NotFound, "NoPasskeys", "This server keeps no passkeys: sign in with the password.");

        private static HTTPResponse NoPasskeyDomain(HTTPRequest Request)

            => Error(Request, HTTPStatusCode.Conflict, "NoPasskeys", "Passkeys need a host name: they are for a name, and not for an address such as this one.");

        #endregion

    }

}
