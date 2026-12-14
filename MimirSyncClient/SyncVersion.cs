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

using System.Text.Json;
using System.Collections.Immutable;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir.SyncClient
{

    /// <summary>
    /// How two versions of a file stand to each other.
    /// </summary>
    public enum SyncOrder
    {

        /// <summary>The same version.</summary>
        Equal,

        /// <summary>An older one: the other knows everything it knows, and more.</summary>
        Before,

        /// <summary>A newer one: it knows everything the other knows, and more.</summary>
        After,

        /// <summary>Changed on two sides, neither knowing the other's change.</summary>
        Concurrent

    }


    /// <summary>
    /// The version of a file as the servers give it: for every server that
    /// changed it, the number of its last change there.
    /// </summary>
    public sealed class SyncVersion : IEquatable<SyncVersion>
    {

        #region Data

        private readonly ImmutableSortedDictionary<String, Int64> counters;

        #endregion

        #region Properties

        /// <summary>
        /// No change anywhere.
        /// </summary>
        public static SyncVersion Empty { get; } = new (ImmutableSortedDictionary.Create<String, Int64>(StringComparer.Ordinal));

        /// <summary>
        /// The number of the last change, by server.
        /// </summary>
        public IReadOnlyDictionary<String, Int64> Counters
            => counters;

        #endregion

        #region Constructor(s)

        private SyncVersion(ImmutableSortedDictionary<String, Int64> Counters)
        {
            this.counters = Counters;
        }

        /// <summary>
        /// The version of these counters; those of zero or less are left out.
        /// </summary>
        public static SyncVersion Of(IEnumerable<KeyValuePair<String, Int64>> Counters)

            => new (ImmutableSortedDictionary.CreateRange(StringComparer.Ordinal, Counters.Where(counter => counter.Value > 0)));

        #endregion


        #region Compare(Other)

        /// <summary>
        /// How this version stands to the other.
        /// </summary>
        public SyncOrder Compare(SyncVersion Other)
        {

            var less     = false;
            var greater  = false;

            foreach (var node in counters.Keys.Union(Other.counters.Keys))
            {

                var mine    = counters.GetValueOrDefault(node);
                var theirs  = Other.counters.GetValueOrDefault(node);

                if (mine < theirs) less    = true;
                if (mine > theirs) greater = true;

            }

            return (less, greater) switch {
                       (false, false) => SyncOrder.Equal,
                       (true,  false) => SyncOrder.Before,
                       (false, true)  => SyncOrder.After,
                       _              => SyncOrder.Concurrent
                   };

        }

        #endregion

        #region Parse(JSON) / Write(Writer)

        /// <summary>
        /// The version a JSON object gives: {"server": number, ...}.
        /// </summary>
        public static SyncVersion Parse(JsonElement JSON)

            => JSON.ValueKind == JsonValueKind.Object
                   ? Of(JSON.EnumerateObject().
                             Where (property => property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt64(out _)).
                             Select(property => KeyValuePair.Create(property.Name, property.Value.GetInt64())))
                   : Empty;

        #endregion

        #region Equals / GetHashCode / ToString

        public Boolean Equals(SyncVersion? Other)
            => Other is not null && Compare(Other) == SyncOrder.Equal;

        public override Boolean Equals(Object? Other)
            => Other is SyncVersion version && Equals(version);

        public override Int32 GetHashCode()
        {
            var hash = new HashCode();
            foreach (var counter in counters)
            {
                hash.Add(counter.Key);
                hash.Add(counter.Value);
            }
            return hash.ToHashCode();
        }

        public override String ToString()
            => "{" + String.Join(", ", counters.Select(counter => $"{counter.Key}:{counter.Value}")) + "}";

        #endregion

    }

}
