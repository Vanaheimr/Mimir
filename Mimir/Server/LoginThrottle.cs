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

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// A brake on guessing passwords: a few wrong ones from an address are
    /// free, after that the address waits - a second, two, four, up to a
    /// quarter of an hour - before it may try again.
    /// </summary>
    /// <remarks>
    /// <para>
    /// By address and not by login: a brake by login would let anybody lock
    /// anybody out by guessing wrong on purpose. An attacker with many
    /// addresses gets past it; what is in its way then is the PBKDF2 hash
    /// behind every guess, and the length of the passwords the server makes up.
    /// </para>
    /// <para>
    /// An IPv6 address counts with its /64: a network is handed out whole to
    /// one customer, and every address of it to a single machine, so that the
    /// 2^64 addresses of one attacker would otherwise be 2^64 fresh starts. An
    /// IPv4 address written as IPv6 (::ffff:192.0.2.7) counts as itself.
    /// </para>
    /// <para>
    /// Only a quarter of an hour without a wrong one forgets the count - a
    /// right password does not: otherwise anybody with a login of their own
    /// could clear it between two guesses at somebody else's.
    /// </para>
    /// <para>
    /// One brake for everything that takes a secret - HTTP and SSH alike, where
    /// both are given the same: guesses over one count over the other.
    /// </para>
    /// </remarks>
    /// <param name="Clock">What time it is - the system's, but for tests.</param>
    public sealed class LoginThrottle(TimeProvider? Clock = null)
    {

        #region Data

        /// <summary>
        /// How many wrong passwords in a row cost nothing.
        /// </summary>
        public const Int32 FreeAttempts = 5;

        /// <summary>
        /// The longest wait, and how long a quiet address is remembered.
        /// </summary>
        public static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(15);

        private readonly ConcurrentDictionary<String, (Int32 Failures, DateTimeOffset Last)>  failures  = new (StringComparer.Ordinal);
        private readonly TimeProvider                                                        clock     = Clock ?? TimeProvider.System;

        #endregion


        #region IsBlocked(Address, out RetryAfter)

        /// <summary>
        /// Whether the address has to wait before it may try a password again,
        /// and for how long.
        /// </summary>
        public Boolean IsBlocked(String Address, out TimeSpan RetryAfter)
        {

            RetryAfter = TimeSpan.Zero;

            var key = KeyOf(Address);

            if (!failures.TryGetValue(key, out var entry))
                return false;

            var now = clock.GetUtcNow();

            if (now - entry.Last >= MaxDelay)
            {
                failures.TryRemove(key, out _);
                return false;
            }

            var until = entry.Last + Delay(entry.Failures);

            if (now >= until)
                return false;

            RetryAfter = until - now;
            return true;

        }

        #endregion

        #region Failed(Address)

        /// <summary>
        /// The address gave a wrong password.
        /// </summary>
        public void Failed(String Address)
        {

            var now = clock.GetUtcNow();

            failures.AddOrUpdate(KeyOf(Address),
                                 _        => (1, now),
                                 (_, old) => (now - old.Last >= MaxDelay ? 1 : old.Failures + 1, now));

            // Addresses that went quiet, so that the table does not grow
            // with every address that ever got a password wrong.
            if (failures.Count > 10_000)
                foreach (var (address, entry) in failures)
                    if (now - entry.Last >= MaxDelay)
                        failures.TryRemove(address, out _);

        }


        #endregion

        #region (static) KeyOf(Address)

        /// <summary>
        /// What an address counts as: an IPv6 address as its /64, an IPv4
        /// address - also one written as IPv6 - as itself, and what is no
        /// address as it is written.
        /// </summary>
        public static String KeyOf(String Address)
        {

            // Hermod writes "::1" as "[::1]", and every other IPv6 address
            // with all its zeros, an interface perhaps after a '%'.
            if (!System.Net.IPAddress.TryParse(Address.Trim().TrimStart('[').TrimEnd(']'), out var address))
                return Address;

            if (address.IsIPv4MappedToIPv6)
                return address.MapToIPv4().ToString();

            if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
                return address.ToString();

            var bytes = address.GetAddressBytes();

            Array.Clear(bytes, 8, 8);

            return $"{new System.Net.IPAddress(bytes)}/64";

        }

        #endregion

        #region (private static) Delay(Failures)

        private static TimeSpan Delay(Int32 Failures)
        {

            if (Failures < FreeAttempts)
                return TimeSpan.Zero;

            var seconds = Math.Pow(2, Math.Min(Failures - FreeAttempts, 20));

            return seconds >= MaxDelay.TotalSeconds
                       ? MaxDelay
                       : TimeSpan.FromSeconds(seconds);

        }

        #endregion

    }

}
