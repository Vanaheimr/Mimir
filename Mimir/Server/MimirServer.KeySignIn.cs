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

using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Hermod.SSH;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// Signing in to the API with an SSH key the login has - the keys it signs
    /// in over SFTP with - so that a client keeps no password.
    /// </summary>
    /// <remarks>
    /// <para>
    /// POST /api/v1/session/challenge gives 32 random bytes, good for one
    /// sign-in within <see cref="ChallengeLifetime"/>. The client signs them
    /// as OpenSSH's SSHSIG does (ssh-keygen -Y sign), in the namespace
    /// <see cref="KeySignInNamespace"/>, the message being the login, a line
    /// feed and the challenge - and POST /api/v1/session/key with the login,
    /// the challenge, the public key and the signature gives a session: its
    /// token, sent as a Bearer token from then on.
    /// </para>
    /// <para>
    /// The namespace keeps a signature made for this from counting anywhere
    /// else, and one made elsewhere - an SSH sign-in, a signed git commit -
    /// from counting here. The challenge keeps one from counting twice.
    /// </para>
    /// <para>
    /// The key counts as it would over SSH: a line of the login's
    /// authorized_keys that has expired, or whose from= the address is not
    /// in, lets nobody in; nor does a key bound to one command, which is to
    /// run that and nothing else. The session ends with the key: it counts
    /// only while the login has it.
    /// </para>
    /// </remarks>
    public sealed partial class MimirServer
    {

        #region Data

        /// <summary>
        /// What a signature for a sign-in is made for: the SSHSIG namespace.
        /// </summary>
        public const String KeySignInNamespace = "mimir-sign-in@graphdefined.com";

        /// <summary>
        /// How long a challenge is good for.
        /// </summary>
        public static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(2);

        private const Int32 MaxChallenges = 10_000;

        /// <summary>
        /// How many challenges one address may have that are not used yet - an
        /// IPv6 address with its /64. Without it, one address asking for 10 000
        /// within <see cref="ChallengeLifetime"/> took all there are, and nobody
        /// signed in with a key until they had expired.
        /// </summary>
        public const Int32 MaxChallengesPerAddress = 10;

        /// <summary>
        /// The challenges given and not used yet: until when, and to whom.
        /// </summary>
        private readonly ConcurrentDictionary<String, (DateTimeOffset Until, String Address)> challenges = new (StringComparer.Ordinal);

        #endregion


        #region (static) KeySignInData(Login, Challenge)

        /// <summary>
        /// What the client signs to sign in as the given login with the given
        /// challenge: the SSHSIG blob of OpenSSH's PROTOCOL.sshsig, with the
        /// namespace <see cref="KeySignInNamespace"/> and SHA-512.
        /// </summary>
        public static Byte[] KeySignInData(String  Login,
                                           String  Challenge)
        {

            var hash = SHA512.HashData(Encoding.UTF8.GetBytes($"{Login}\n{Challenge}"));

            using var data = new MemoryStream();

            data.Write("SSHSIG"u8);
            WriteString(data, Encoding.UTF8.GetBytes(KeySignInNamespace));
            WriteString(data, []);
            WriteString(data, "sha512"u8);
            WriteString(data, hash);

            return data.ToArray();

            static void WriteString(Stream Stream, ReadOnlySpan<Byte> Value)
            {
                Span<Byte> length = stackalloc Byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(length, (UInt32) Value.Length);
                Stream.Write(length);
                Stream.Write(Value);
            }

        }

        #endregion


        #region (private) Challenge(Request)

        private Task<HTTPResponse> Challenge(HTTPRequest Request)
        {

            if (IsCrossSite(Request))
                return Task.FromResult(CrossSite(Request));

            var address = RemoteAddress(Request);

            if (throttle.IsBlocked(address, out var retryAfter))
                return Task.FromResult(TooManyAttempts(Request, retryAfter));

            if (KeysForSignIn is null)
                return Task.FromResult(Error(Request, HTTPStatusCode.NotFound, "NoKeys", "This server keeps no SSH keys: sign in with the password."));

            var now      = Now;
            var counted  = LoginThrottle.KeyOf(address);

            lock (challenges)
            {

                if (challenges.Count >= MaxChallenges)
                    foreach (var (old, given) in challenges)
                        if (given.Until <= now)
                            challenges.TryRemove(old, out _);

                if (challenges.Count >= MaxChallenges)
                    return Task.FromResult(Error(Request, HTTPStatusCode.ServiceUnavailable, "TooManyChallenges", "Too many sign-ins at once: try again in a minute."));

                if (challenges.Values.Count(given => given.Address == counted && given.Until > now) >= MaxChallengesPerAddress)
                    return Task.FromResult(Error(Request,
                                                 HTTPStatusCode.TooManyRequests,
                                                 "TooManyChallenges",
                                                 $"{MaxChallengesPerAddress} challenges from this address are not used yet: use one, or wait until they expire.",
                                                 response => response.Set("Retry-After", ((Int64) ChallengeLifetime.TotalSeconds).ToString())));

            }

            var challenge = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
            var expires   = now + ChallengeLifetime;

            challenges[challenge] = (expires, counted);

            return Task.FromResult(JSONResponse(Request,
                                                HTTPStatusCode.OK,
                                                new JObject(
                                                    new JProperty("challenge",  challenge),
                                                    new JProperty("namespace",  KeySignInNamespace),
                                                    new JProperty("expires",    expires.ToString("o"))
                                                )));

        }

        #endregion

        #region (private) SignInWithKey(Request)

        private async Task<HTTPResponse> SignInWithKey(HTTPRequest Request)
        {

            if (IsCrossSite(Request))
                return CrossSite(Request);

            var address = RemoteAddress(Request);

            if (throttle.IsBlocked(address, out var retryAfter))
                return TooManyAttempts(Request, retryAfter);

            if (KeysForSignIn is not SshKeys keys)
                return Error(Request, HTTPStatusCode.NotFound, "NoKeys", "This server keeps no SSH keys: sign in with the password.");

            var json       = await ReadJSON(Request).ConfigureAwait(false);
            var login      = (json?["login"]     as JValue)?.Value as String;
            var challenge  = (json?["challenge"] as JValue)?.Value as String;
            var publicKey  = (json?["publicKey"] as JValue)?.Value as String;
            var signature  = (json?["signature"] as JValue)?.Value as String;

            if (login is null || challenge is null || publicKey is null || signature is null)
                return Error(Request, HTTPStatusCode.BadRequest, "BadRequest",
                             "Sign in with {\"login\": \"...\", \"challenge\": \"...\", \"publicKey\": \"ssh-ed25519 AAAA...\", \"signature\": \"<base64>\"}.");

            // Used up, whatever comes of it.
            if (!challenges.TryRemove(challenge, out var given) || given.Until <= Now)
                return Unauthorized(Request, "The challenge is unknown or expired: ask for another one.");

            Byte[] blob;
            Byte[] signatureBlob;

            try
            {
                blob           = SshPublicKey.Parse(publicKey.Contains(' ') ? publicKey : $"unknown {publicKey}").Blob;
                signatureBlob  = Convert.FromBase64String(signature);
            }
            catch
            {
                return Error(Request, HTTPStatusCode.BadRequest, "BadRequest", "The public key is to be as an authorized_keys line has it, the signature an SSH signature blob in base64.");
            }

            var refused = FileSystem.Accounts.Find(login) is not Account account
                              ? "no such login"
                              : WhyNot(keys, account, blob, signatureBlob, KeySignInData(login, challenge), Request);

            if (refused is not null)
            {

                throttle.Failed(address);
                Options.Logger.Log(LogLevel.Warning, $"Sign-in with an SSH key as '{Printable(login)}' from {address} failed: {refused}.");

                return Unauthorized(Request, "Wrong login, key or signature.");

            }

            var signedIn  = FileSystem.Accounts.Find(login)!;
            var session   = Sessions.Create(signedIn, address, blob);

            Options.Logger.Log(LogLevel.Info, $"'{signedIn.Login}' signed in with the SSH key {SshFingerprint.Sha256(blob)} from {address}.");

            var answer = await SessionJSON(signedIn, session, Request.CancellationToken).ConfigureAwait(false);

            answer["token"] = session.Token;

            return JSONResponse(Request, HTTPStatusCode.OK, answer);

        }

        #endregion


        #region (private) KeysForSignIn

        private SshKeys? KeysForSignIn
            => Options.SshKeys ?? Options.Replication?.Keys;

        private TotpSecrets? TotpForSignIn
            => Options.Totp ?? Options.Replication?.Totp;

        #endregion

        #region (private) WhyNot(Keys, Account, Blob, SignatureBlob, Data, Request)

        /// <summary>
        /// Why the signature does not sign the login in - null where it does.
        /// </summary>
        private static String? WhyNot(SshKeys      Keys,
                                      Account      Account,
                                      Byte[]       Blob,
                                      Byte[]       SignatureBlob,
                                      Byte[]       Data,
                                      HTTPRequest  Request)
        {

            if (Keys.Find(Account.Login, Blob) is not AuthorizedKey entry)
                return $"the key {SshFingerprint.Sha256(Blob)} is none of the login's";

            if (KeyRestriction(entry, Request) is String restricted)
                return restricted;

            if (!SshSignature.Verify(Blob, Data, SignatureBlob))
                return "the signature is wrong";

            return null;

        }

        #endregion

        #region (private) KeyStillCounts(Request, Session)

        /// <summary>
        /// Why a session that was signed in with a key does not count any
        /// more - the key was taken from the login, or does not let the
        /// address in - or null.
        /// </summary>
        private String? KeyStillCounts(HTTPRequest  Request,
                                       Session      Session)
        {

            if (Session.KeyBlob is not Byte[] blob)
                return null;

            if (KeysForSignIn?.Find(Session.Login, blob) is not AuthorizedKey entry)
                return $"the login does not have the key {SshFingerprint.Sha256(blob)} any more";

            return KeyRestriction(entry, Request);

        }

        #endregion

        #region (private static) KeyRestriction(Entry, Request)

        private static String? KeyRestriction(AuthorizedKey  Entry,
                                              HTTPRequest    Request)
        {

            if (Entry.ForcedCommand is not null || Entry.Restrictions.ForcedCommand is not null || Entry.Restrictions.PermittedSubsystems is not null)
                return "the key is bound to one command or subsystem";

            if (!Entry.Restrictions.AllowsSource(Request.RemoteSocket.IPAddress is { } ip && IPAddress.TryParse(ip.ToString(), out var address) ? address : null))
                return $"the key does not let {RemoteAddress(Request)} in (from=)";

            return null;

        }

        #endregion

    }

}
