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
    /// A right password clears the address's count; a quarter of an hour
    /// without a wrong one forgets it.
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

            if (!failures.TryGetValue(Address, out var entry))
                return false;

            var now = clock.GetUtcNow();

            if (now - entry.Last >= MaxDelay)
            {
                failures.TryRemove(Address, out _);
                return false;
            }

            var until = entry.Last + Delay(entry.Failures);

            if (now >= until)
                return false;

            RetryAfter = until - now;
            return true;

        }

        #endregion

        #region Failed(Address) / Succeeded(Address)

        /// <summary>
        /// The address gave a wrong password.
        /// </summary>
        public void Failed(String Address)
        {

            var now = clock.GetUtcNow();

            failures.AddOrUpdate(Address,
                                 _        => (1, now),
                                 (_, old) => (now - old.Last >= MaxDelay ? 1 : old.Failures + 1, now));

            // Addresses that went quiet, so that the table does not grow
            // with every address that ever got a password wrong.
            if (failures.Count > 10_000)
                foreach (var (address, entry) in failures)
                    if (now - entry.Last >= MaxDelay)
                        failures.TryRemove(address, out _);

        }

        /// <summary>
        /// The address gave the right password.
        /// </summary>
        public void Succeeded(String Address)

            => failures.TryRemove(Address, out _);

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
