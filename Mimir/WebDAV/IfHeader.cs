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

namespace org.GraphDefined.Vanaheimr.Mimir.WebDAV
{

    /// <summary>
    /// One condition of an If header: a lock token, or an entity tag in
    /// brackets - either of them with "Not".
    /// </summary>
    /// <param name="Not">Whether it is negated.</param>
    /// <param name="Token">The state token - a lock token, or "DAV:no-lock" - without its angle brackets; null for an entity tag.</param>
    /// <param name="ETag">The entity tag, with its quotes; null for a state token.</param>
    public sealed record IfCondition(Boolean  Not,
                                     String?  Token,
                                     String?  ETag);


    /// <summary>
    /// One list of an If header: conditions that all have to hold, for the
    /// resource it is tagged with, or for the request's own where it is not.
    /// </summary>
    /// <param name="Resource">The resource tag, without its angle brackets; null for none.</param>
    /// <param name="Conditions">The conditions, all of which have to hold.</param>
    public sealed record IfList(String?                     Resource,
                                IReadOnlyList<IfCondition>  Conditions);


    /// <summary>
    /// The If header of WebDAV (RFC 4918, Section 10.4): the lock tokens a
    /// client holds, and the states it expects resources to be in.
    /// </summary>
    /// <remarks>
    /// <code>
    /// If = ( 1*No-tag-list | 1*Tagged-list )
    /// No-tag-list = List
    /// Tagged-list = Resource-Tag 1*List
    /// List = "(" 1*Condition ")"
    /// Condition = ["Not"] (State-token | "[" entity-tag "]")
    /// </code>
    /// </remarks>
    public sealed class IfHeader
    {

        #region Properties

        /// <summary>
        /// The lists, in the order they came.
        /// </summary>
        public IReadOnlyList<IfList>  Lists   { get; }

        /// <summary>
        /// The lock tokens the client says it holds: every state token not
        /// negated, but "DAV:no-lock".
        /// </summary>
        public IReadOnlyList<String>  Tokens
            => [ .. Lists.SelectMany(list => list.Conditions).
                          Where (condition => !condition.Not && condition.Token is String token && token != NoLock).
                          Select(condition => condition.Token!).
                          Distinct(StringComparer.Ordinal) ];

        /// <summary>
        /// The state token that no lock ever has.
        /// </summary>
        public const String NoLock = "DAV:no-lock";

        #endregion

        #region Constructor(s)

        private IfHeader(IReadOnlyList<IfList> Lists)
        {
            this.Lists = Lists;
        }

        #endregion


        #region (static) Parse(Text)

        /// <summary>
        /// The If header; FormatException where it is none.
        /// </summary>
        public static IfHeader Parse(String Text)
        {

            var lists     = new List<IfList>();
            var position  = 0;
            String? tag   = null;
            var tagged    = (Boolean?) null;

            while (true)
            {

                SkipSpace(Text, ref position);

                if (position >= Text.Length)
                    break;

                if (Text[position] == '<')
                {

                    if (tagged == false)
                        throw new FormatException("An If header has tagged lists or untagged ones, not both.");

                    tagged  = true;
                    tag     = Bracketed(Text, ref position, '<', '>');

                    SkipSpace(Text, ref position);

                    if (position >= Text.Length || Text[position] != '(')
                        throw new FormatException("A resource tag of an If header is followed by a list.");

                    continue;

                }

                if (Text[position] != '(')
                    throw new FormatException($"An If header has '(' where it has '{Text[position]}'.");

                if (tagged is null)
                    tagged = false;

                position++;

                var conditions = new List<IfCondition>();

                while (true)
                {

                    SkipSpace(Text, ref position);

                    if (position >= Text.Length)
                        throw new FormatException("A list of an If header does not end.");

                    if (Text[position] == ')')
                    {
                        position++;
                        break;
                    }

                    var not = false;

                    if (String.Compare(Text, position, "Not", 0, 3, StringComparison.OrdinalIgnoreCase) == 0)
                    {
                        not       = true;
                        position += 3;
                        SkipSpace(Text, ref position);
                    }

                    if (position >= Text.Length)
                        throw new FormatException("A condition of an If header is missing.");

                    conditions.Add(Text[position] switch {
                                       '<' => new IfCondition(not, Bracketed(Text, ref position, '<', '>'), null),
                                       '[' => new IfCondition(not, null, Bracketed(Text, ref position, '[', ']')),
                                       _   => throw new FormatException($"A condition of an If header begins with '<' or '[', not '{Text[position]}'.")
                                   });

                }

                if (conditions.Count == 0)
                    throw new FormatException("A list of an If header has a condition at least.");

                lists.Add(new IfList(tag, conditions));

            }

            if (lists.Count == 0)
                throw new FormatException("An If header has a list at least.");

            return new IfHeader(lists);

        }

        #endregion

        #region (static) TryParse(Text, out IfHeader)

        /// <summary>
        /// Whether the text is an If header.
        /// </summary>
        public static Boolean TryParse(String?        Text,
                                       out IfHeader?  IfHeader)
        {

            IfHeader = null;

            if (String.IsNullOrWhiteSpace(Text))
                return false;

            try
            {
                IfHeader = Parse(Text);
                return true;
            }
            catch (FormatException)
            {
                return false;
            }

        }

        #endregion


        #region (private static) SkipSpace(...) / Bracketed(...)

        private static void SkipSpace(String       Text,
                                      ref Int32    Position)
        {
            while (Position < Text.Length && Text[Position] is ' ' or '\t')
                Position++;
        }

        private static String Bracketed(String     Text,
                                        ref Int32  Position,
                                        Char       Open,
                                        Char       Close)
        {

            var end = Text.IndexOf(Close, Position + 1);

            if (end < 0)
                throw new FormatException($"A '{Open}' of the If header is not closed.");

            var inner = Text[(Position + 1)..end];

            Position = end + 1;

            return Open == '['
                       ? inner.Trim()
                       : inner;

        }

        #endregion

    }

}
