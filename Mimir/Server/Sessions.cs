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
using System.Security.Cryptography;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// One sign-in of the browser: the login it is for, and since when and
    /// until when it counts.
    /// </summary>
    public sealed class Session
    {

        #region Properties

        /// <summary>
        /// What the browser's cookie carries: 256 random bits, base64url.
        /// </summary>
        public String          Token            { get; }

        /// <summary>
        /// The login it is for.
        /// </summary>
        public String          Login            { get; }

        /// <summary>
        /// Where the sign-in came from.
        /// </summary>
        public String          RemoteAddress    { get; }

        /// <summary>
        /// When it began.
        /// </summary>
        public DateTimeOffset  Created          { get; }

        /// <summary>
        /// When it was last used.
        /// </summary>
        public DateTimeOffset  LastSeen         { get; internal set; }

        /// <summary>
        /// When whoever sits there last showed that it is the login: at the
        /// sign-in, or when the password was asked for once more.
        /// </summary>
        public DateTimeOffset  Confirmed        { get; internal set; }

        /// <summary>
        /// The password hash of the login at the sign-in: a new password ends
        /// every session that began with the old one.
        /// </summary>
        internal String        PasswordStamp    { get; }

        /// <summary>
        /// The SSH public key the session was signed in with, as its wire blob;
        /// null for a sign-in with the password. The session counts only while
        /// the login has the key.
        /// </summary>
        public Byte[]?         KeyBlob          { get; }

        /// <summary>
        /// The id of the passkey the session was signed in with; null for any
        /// other sign-in. The session ends with the passkey.
        /// </summary>
        public String?         Passkey          { get; }

        #endregion

        #region Constructor(s)

        internal Session(String          Token,
                         String          Login,
                         String          RemoteAddress,
                         DateTimeOffset  Created,
                         String          PasswordStamp,
                         Byte[]?         KeyBlob  = null,
                         String?         Passkey  = null)
        {

            this.Token          = Token;
            this.Login          = Login;
            this.RemoteAddress  = RemoteAddress;
            this.Created        = Created;
            this.LastSeen       = Created;
            this.Confirmed      = Created;
            this.PasswordStamp  = PasswordStamp;
            this.KeyBlob        = KeyBlob;
            this.Passkey        = Passkey;

        }

        #endregion

    }


    /// <summary>
    /// The sessions of the browsers that signed in, in memory: a restart signs
    /// everybody out.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A session ends when it was not used for <see cref="IdleTimeout"/>, when
    /// it is older than <see cref="MaxAge"/> however much it was used, when its
    /// login is removed, and when its login gets a new password. None of that
    /// needs telling: every look-up checks the login as it is now.
    /// </para>
    /// <para>
    /// The token is the session: whoever has it is signed in. A browser's
    /// lives in an HttpOnly cookie that scripts cannot read; a client that
    /// signed in with an SSH key holds its own and sends it as a Bearer token.
    /// </para>
    /// </remarks>
    /// <param name="IdleTimeout">How long a session that is not used lasts.</param>
    /// <param name="MaxAge">How long a session lasts at most.</param>
    /// <param name="Clock">What time it is - the system's, but for tests.</param>
    public sealed class SessionStore(TimeSpan       IdleTimeout,
                                     TimeSpan       MaxAge,
                                     TimeProvider?  Clock   = null)
    {

        #region Data

        private readonly ConcurrentDictionary<String, Session>  sessions  = new (StringComparer.Ordinal);
        private readonly TimeProvider                           clock     = Clock ?? TimeProvider.System;

        #endregion

        #region Properties

        /// <summary>
        /// How long a session that is not used lasts.
        /// </summary>
        public TimeSpan  IdleTimeout    { get; } = IdleTimeout;

        /// <summary>
        /// How long a session lasts at most.
        /// </summary>
        public TimeSpan  MaxAge         { get; } = MaxAge;

        /// <summary>
        /// The sessions that still count, oldest first.
        /// </summary>
        public IReadOnlyList<Session> All
        {
            get
            {
                var now = clock.GetUtcNow();
                return [ .. sessions.Values.Where(session => !Expired(session, now)).OrderBy(session => session.Created) ];
            }
        }

        #endregion


        #region Create(Account, RemoteAddress, KeyBlob = null, Passkey = null)

        /// <summary>
        /// A new session for the given login - signed in with the given SSH
        /// key or passkey, where there is one.
        /// </summary>
        public Session Create(Account  Account,
                              String   RemoteAddress,
                              Byte[]?  KeyBlob = null,
                              String?  Passkey = null)
        {

            Purge();

            var session = new Session(Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32)),
                                      Account.Login,
                                      RemoteAddress,
                                      clock.GetUtcNow(),
                                      StampOf(Account),
                                      KeyBlob,
                                      Passkey);

            sessions[session.Token] = session;

            return session;

        }

        #endregion

        #region Find(Token, Accounts)

        /// <summary>
        /// The session of the given token and its login as it is now - or null
        /// where the token names none, or one that no longer counts.
        /// </summary>
        public (Session Session, Account Account)? Find(String    Token,
                                                         Accounts  Accounts)
        {

            if (!sessions.TryGetValue(Token, out var session))
                return null;

            var now = clock.GetUtcNow();

            if (Expired(session, now) ||
                Accounts.Find(session.Login) is not Account account ||
                StampOf(account) != session.PasswordStamp)
            {
                sessions.TryRemove(Token, out _);
                return null;
            }

            session.LastSeen = now;

            return (session, account);

        }

        #endregion

        #region Expires(Session)

        /// <summary>
        /// When the session ends unless it is used before.
        /// </summary>
        public DateTimeOffset Expires(Session Session)
        {

            var idle  = Session.LastSeen + IdleTimeout;
            var max   = Session.Created  + MaxAge;

            return idle < max ? idle : max;

        }

        #endregion

        #region Remove(Token) / RemoveAll(Login)

        /// <summary>
        /// The session of the given token ended. Whether there was one.
        /// </summary>
        public Boolean Remove(String Token)

            => sessions.TryRemove(Token, out _);

        /// <summary>
        /// Every session of the given login ended. How many there were.
        /// </summary>
        public Int32 RemoveAll(String Login)
        {

            var removed = 0;

            foreach (var session in sessions.Values.Where(session => session.Login == Login))
                if (sessions.TryRemove(session.Token, out _))
                    removed++;

            return removed;

        }

        #endregion


        #region RemoveWithoutPasskey(Login, Passkeys)

        /// <summary>
        /// The sessions of the login ended that were signed in with a passkey
        /// it does not have any more.
        /// </summary>
        public Int32 RemoveWithoutPasskey(String                       Login,
                                          IReadOnlyCollection<String>  Passkeys)
        {

            var removed = 0;

            foreach (var session in sessions.Values.Where(session => session.Login == Login && session.Passkey is String id && !Passkeys.Contains(id)))
                if (sessions.TryRemove(session.Token, out _))
                    removed++;

            return removed;

        }

        #endregion


        #region (private) Expired(Session, Now) / Purge() / StampOf(Account)

        private Boolean Expired(Session Session, DateTimeOffset Now)

            => Now >= Expires(Session);

        private void Purge()
        {

            var now = clock.GetUtcNow();

            foreach (var session in sessions.Values.Where(session => Expired(session, now)))
                sessions.TryRemove(session.Token, out _);

        }

        private static String StampOf(Account Account)

            => Account.Password?.ToString() ?? "";

        #endregion

    }

}
