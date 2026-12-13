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

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// A write lock on a file or directory, as WebDAV takes them (RFC 4918,
    /// Section 6): whoever does not give its token along may not change what
    /// it covers.
    /// </summary>
    /// <param name="Token">Its token: "urn:uuid:...".</param>
    /// <param name="Login">The login that took it; the token counts for this login alone.</param>
    /// <param name="Root">Where it was taken, as that login sees it.</param>
    /// <param name="Exclusive">Whether it is exclusive; shared otherwise.</param>
    /// <param name="Infinite">Whether it covers everything below as well (Depth: infinity); only the file or directory itself otherwise.</param>
    /// <param name="Owner">What the client said about who took it - XML, given back as it came.</param>
    /// <param name="Timeout">How long it lasts after it was taken or last refreshed.</param>
    /// <param name="Expires">When it ends, unless refreshed.</param>
    public sealed record ResourceLock(String          Token,
                                      String          Login,
                                      VirtualPath     Root,
                                      Boolean         Exclusive,
                                      Boolean         Infinite,
                                      String?         Owner,
                                      TimeSpan        Timeout,
                                      DateTimeOffset  Expires)
    {

        /// <summary>
        /// The storage it is in, and where in it: a path of a view is not
        /// enough - "/home/a.txt" is another file for every login.
        /// </summary>
        internal IStorage     Storage  { get; init; } = null!;

        /// <summary>
        /// Where it was taken, within its storage.
        /// </summary>
        internal VirtualPath  Inside   { get; init; }

    }


    /// <summary>
    /// The locks that are held - in memory only: a restart ends them, as it
    /// ends the sessions.
    /// </summary>
    /// <remarks>
    /// The rules are WebDAV's, and they hold for every protocol: the virtual
    /// file system checks them before anything is changed, whether the
    /// change comes over WebDAV, the JSON API or SFTP. Only WebDAV can give a
    /// token along; everybody else finds what is locked locked.
    /// </remarks>
    public sealed class LockTable
    {

        #region Data

        /// <summary>
        /// The longest a lock lasts without being refreshed.
        /// </summary>
        public static readonly TimeSpan  MaxTimeout      = TimeSpan.FromHours(1);

        /// <summary>
        /// How long a lock lasts where the client does not say.
        /// </summary>
        public static readonly TimeSpan  DefaultTimeout  = TimeSpan.FromMinutes(10);

        private readonly Lock                            padlock  = new();
        private readonly Dictionary<String, ResourceLock>  locks  = new (StringComparer.Ordinal);
        private readonly TimeProvider                    clock;

        #endregion

        #region Constructor(s)

        /// <summary>
        /// No locks.
        /// </summary>
        /// <param name="Clock">What time it is - the system's, but for tests.</param>
        public LockTable(TimeProvider? Clock = null)
        {
            this.clock = Clock ?? TimeProvider.System;
        }

        #endregion


        #region All / Count

        /// <summary>
        /// The locks that are held, the oldest first.
        /// </summary>
        public IReadOnlyList<ResourceLock> All
        {
            get
            {
                lock (padlock)
                {
                    Purge();
                    return [ .. locks.Values.OrderBy(held => held.Expires - held.Timeout) ];
                }
            }
        }

        /// <summary>
        /// How many locks are held.
        /// </summary>
        public Int32 Count
            => All.Count;

        #endregion

        #region Get(Token) / Remove(Token) / RemoveAll(Login)

        /// <summary>
        /// The lock with the token, while it is held.
        /// </summary>
        public ResourceLock? Get(String Token)
        {
            lock (padlock)
            {
                Purge();
                return locks.GetValueOrDefault(Token);
            }
        }

        /// <summary>
        /// The lock with the token ended; whether there was one.
        /// </summary>
        public Boolean Remove(String Token)
        {
            lock (padlock)
            {
                return locks.Remove(Token);
            }
        }

        /// <summary>
        /// Every lock of the login ended - when it is removed. How many there were.
        /// </summary>
        public Int32 RemoveAll(String Login)
        {
            lock (padlock)
            {

                var tokens = locks.Values.Where(held => held.Login == Login).Select(held => held.Token).ToArray();

                foreach (var token in tokens)
                    locks.Remove(token);

                return tokens.Length;

            }
        }

        #endregion


        #region (internal) Acquire(Storage, Inside, Root, Login, Exclusive, Infinite, Owner, Timeout)

        /// <summary>
        /// A new lock - or Locked, where another one is in its way: an
        /// exclusive lock wants nothing else on what it covers, a shared one
        /// nothing exclusive.
        /// </summary>
        internal ResourceLock Acquire(IStorage     Storage,
                                      VirtualPath  Inside,
                                      VirtualPath  Root,
                                      String       Login,
                                      Boolean      Exclusive,
                                      Boolean      Infinite,
                                      String?      Owner,
                                      TimeSpan     Timeout)
        {

            lock (padlock)
            {

                Purge();

                var inTheWay = Covering(Storage, Inside).
                                   Concat(Infinite ? Below(Storage, Inside) : []).
                                   FirstOrDefault(held => Exclusive || held.Exclusive);

                if (inTheWay is not null)
                    throw VirtualFileSystemException.About(VirtualFileSystemError.Locked,
                                                           "'{0}' is locked already, by a lock on '{1}'.",
                                                           Root, inTheWay.Root);

                var timeout  = Limited(Timeout);
                var taken    = new ResourceLock($"urn:uuid:{Guid.NewGuid()}",
                                                Login,
                                                Root,
                                                Exclusive,
                                                Infinite,
                                                Owner,
                                                timeout,
                                                clock.GetUtcNow() + timeout) {
                                   Storage  = Storage,
                                   Inside   = Inside
                               };

                locks[taken.Token] = taken;

                return taken;

            }

        }

        #endregion

        #region (internal) Refresh(Token, Login, Timeout)

        /// <summary>
        /// The lock, lasting anew from now - or null where the login holds no
        /// lock with the token.
        /// </summary>
        internal ResourceLock? Refresh(String    Token,
                                       String    Login,
                                       TimeSpan  Timeout)
        {

            lock (padlock)
            {

                Purge();

                if (!locks.TryGetValue(Token, out var held) || held.Login != Login)
                    return null;

                var timeout   = Limited(Timeout);
                var refreshed = held with { Timeout = timeout, Expires = clock.GetUtcNow() + timeout };

                locks[Token] = refreshed;

                return refreshed;

            }

        }

        #endregion

        #region (internal) Covering(Storage, Inside) / Below(Storage, Inside) / OnParentOf(Storage, Inside)

        /// <summary>
        /// The locks that cover the path: on it, or on a directory above it
        /// with Depth: infinity.
        /// </summary>
        internal IReadOnlyList<ResourceLock> Covering(IStorage     Storage,
                                                      VirtualPath  Inside)
        {
            lock (padlock)
            {
                Purge();
                return [ .. locks.Values.Where(held => ReferenceEquals(held.Storage, Storage) &&
                                                       (held.Inside == Inside || (held.Infinite && Inside.StartsWith(held.Inside)))) ];
            }
        }

        /// <summary>
        /// The locks on something below the path - not on the path itself.
        /// </summary>
        internal IReadOnlyList<ResourceLock> Below(IStorage     Storage,
                                                   VirtualPath  Inside)
        {
            lock (padlock)
            {
                Purge();
                return [ .. locks.Values.Where(held => ReferenceEquals(held.Storage, Storage) &&
                                                       held.Inside != Inside &&
                                                       held.Inside.StartsWith(Inside)) ];
            }
        }

        /// <summary>
        /// The locks on the directory the path is in, which keep what is in it
        /// as it is: nothing may be added to it or taken from it without their
        /// token (RFC 4918, Section 7.5). Those of Depth: infinity are among
        /// <see cref="Covering"/> already.
        /// </summary>
        internal IReadOnlyList<ResourceLock> OnParentOf(IStorage     Storage,
                                                        VirtualPath  Inside)
        {

            if (Inside.IsRoot)
                return [];

            lock (padlock)
            {
                Purge();
                return [ .. locks.Values.Where(held => ReferenceEquals(held.Storage, Storage) &&
                                                       !held.Infinite &&
                                                       held.Inside == Inside.Parent) ];
            }

        }

        #endregion

        #region (internal) Release(Storage, Inside)

        /// <summary>
        /// The locks on the path and below ended - it was removed, or moved
        /// away; a lock does not go along with what it was on.
        /// </summary>
        internal void Release(IStorage     Storage,
                              VirtualPath  Inside)
        {
            lock (padlock)
            {

                var gone = locks.Values.Where(held => ReferenceEquals(held.Storage, Storage) && held.Inside.StartsWith(Inside)).
                                        Select(held => held.Token).
                                        ToArray();

                foreach (var token in gone)
                    locks.Remove(token);

            }
        }

        #endregion


        #region (private) Purge() / Limited(Timeout)

        /// <summary>
        /// The locks that ran out gone; within the padlock.
        /// </summary>
        private void Purge()
        {

            var now = clock.GetUtcNow();

            foreach (var expired in locks.Values.Where(held => held.Expires <= now).Select(held => held.Token).ToArray())
                locks.Remove(expired);

        }

        private static TimeSpan Limited(TimeSpan Timeout)

            => Timeout <= TimeSpan.Zero
                   ? DefaultTimeout
                   : Timeout > MaxTimeout
                         ? MaxTimeout
                         : Timeout;

        #endregion

    }

}
