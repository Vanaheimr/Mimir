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

using System.Collections.Immutable;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// How two versions of the same thing are related.
    /// </summary>
    public enum VersionOrder
    {

        /// <summary>
        /// The same version.
        /// </summary>
        Equal,

        /// <summary>
        /// The first came before the second: the second knows every change of the first.
        /// </summary>
        Before,

        /// <summary>
        /// The first came after the second.
        /// </summary>
        After,

        /// <summary>
        /// Neither knows every change of the other: they were made at the same
        /// time, on different servers - a conflict.
        /// </summary>
        Concurrent

    }


    /// <summary>
    /// Which changes a version of a file has seen: for every server that
    /// changed it, the number of that server's last change in it.
    /// </summary>
    /// <remarks>
    /// Immutable. A server that changes a file sets its own entry to the
    /// number its journal gives the change - a number no other change of that
    /// server has, and a higher one than every one before.
    /// </remarks>
    public sealed class VersionVector : IEquatable<VersionVector>
    {

        #region Data

        private readonly ImmutableSortedDictionary<String, Int64> counters;

        /// <summary>
        /// The version nobody has changed yet.
        /// </summary>
        public static VersionVector Empty { get; } = new (ImmutableSortedDictionary.Create<String, Int64>(StringComparer.Ordinal));

        #endregion

        #region Properties

        /// <summary>
        /// The servers that changed it, with the number of their last change.
        /// </summary>
        public IReadOnlyDictionary<String, Int64> Counters
            => counters;

        #endregion

        #region Constructor(s)

        private VersionVector(ImmutableSortedDictionary<String, Int64> Counters)
        {
            this.counters = Counters;
        }

        /// <summary>
        /// The version with the given counters; counters of 0 and less are left out.
        /// </summary>
        public static VersionVector Of(IEnumerable<KeyValuePair<String, Int64>> Counters)

            => new (ImmutableSortedDictionary.CreateRange(StringComparer.Ordinal,
                                                          Counters.Where(counter => counter.Value > 0)));

        #endregion


        #region this[Node]

        /// <summary>
        /// The number of the given server's last change; 0 where it made none.
        /// </summary>
        public Int64 this[String Node]

            => counters.TryGetValue(Node, out var counter) ? counter : 0;

        #endregion

        #region With(Node, Counter)

        /// <summary>
        /// This version, changed once more by the given server.
        /// </summary>
        public VersionVector With(String  Node,
                                  Int64   Counter)
        {

            if (Counter <= this[Node])
                throw new ArgumentOutOfRangeException(nameof(Counter), $"{Node} counted {this[Node]} already, so its next change is more than {Counter}.");

            return new (counters.SetItem(Node, Counter));

        }

        #endregion

        #region Merge(Other)

        /// <summary>
        /// The version that knows every change both know.
        /// </summary>
        public VersionVector Merge(VersionVector Other)
        {

            var merged = counters.ToBuilder();

            foreach (var (node, counter) in Other.counters)
                if (counter > this[node])
                    merged[node] = counter;

            return new (merged.ToImmutable());

        }

        #endregion

        #region Compare(Other)

        /// <summary>
        /// How this version is related to the other.
        /// </summary>
        public VersionOrder Compare(VersionVector Other)
        {

            var less     = false;
            var greater  = false;

            foreach (var node in counters.Keys.Union(Other.counters.Keys))
            {

                var mine    = this[node];
                var theirs  = Other[node];

                if (mine < theirs)
                    less = true;

                if (mine > theirs)
                    greater = true;

            }

            return (less, greater) switch {
                       (false, false) => VersionOrder.Equal,
                       (true,  false) => VersionOrder.Before,
                       (false, true)  => VersionOrder.After,
                       _              => VersionOrder.Concurrent
                   };

        }

        #endregion


        #region Equals / GetHashCode / ToString

        public Boolean Equals(VersionVector? Other)

            => Other is not null && Compare(Other) == VersionOrder.Equal;

        public override Boolean Equals(Object? Other)

            => Equals(Other as VersionVector);

        public override Int32 GetHashCode()
        {

            var hash = new HashCode();

            foreach (var (node, counter) in counters)
            {
                hash.Add(node);
                hash.Add(counter);
            }

            return hash.ToHashCode();

        }

        /// <summary>
        /// "{a1b2:7, c3d4:12}".
        /// </summary>
        public override String ToString()

            => "{" + String.Join(", ", counters.Select(counter => $"{counter.Key}:{counter.Value}")) + "}";

        #endregion

    }

}
