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

using System.Globalization;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.MetrologicalCBOR;

#endregion

// One source for both sides: the sync client's library, and - linked into
// it - the server's subsystem.
namespace org.GraphDefined.Vanaheimr.Mimir.SyncProtocol
{

    /// <summary>
    /// The messages of Mimir's sync subsystem over SSH: every one a CBOR map
    /// with text keys, carried as a BINARY message of Hermod's message
    /// protocol over the subsystem's channel.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A request is <c>{"id": n, "op": "...", ...}</c>, its id a number of
    /// the client's that no other request of the connection has at that time.
    /// An answer is <c>{"id": n, "result": {...}}</c> or
    /// <c>{"id": n, "error": {"status": 404, "code": "NotFound", "message": "..."}}</c>,
    /// the status that of the HTTP API for the same refusal. A file goes as
    /// <c>{"id": n, "data": h'...'}</c> pieces: down before the result of a
    /// <c>get</c>, up after the request of a <c>put</c>.
    /// </para>
    /// <para>
    /// Sizes and counters are unsigned integers, SHA-256s byte strings of 32
    /// bytes, times text in tag 0 (RFC 3339, to the 100 ns).
    /// </para>
    /// </remarks>
    internal static class SyncWire
    {

        #region Names

        /// <summary>
        /// The subsystem, as the client asks for it.
        /// </summary>
        public const String Subsystem    = "mimir-sync@graphdefined.com";

        /// <summary>
        /// The one subprotocol of it, so far.
        /// </summary>
        public const String Subprotocol  = "mimir-sync.1";

        /// <summary>
        /// How big a piece of a file is, at most.
        /// </summary>
        public const Int32  PieceSize    = 256 * 1024;

        #endregion


        #region Encode(Map)

        /// <summary>
        /// A map, as CBOR - its keys in the order given.
        /// </summary>
        /// <param name="Map">Null values are left out.</param>
        public static Byte[] Encode(IEnumerable<KeyValuePair<String, Object?>> Map)

            => MapOf(Map).ToByteArray();

        private static CBORValue MapOf(IEnumerable<KeyValuePair<String, Object?>> Map)

            => CBORValue.FromMap(Map.Where (pair => pair.Value is not null).
                                     Select(pair => new KeyValuePair<CBORValue, CBORValue>(CBORValue.FromText(pair.Key), ValueOf(pair.Value))).
                                     ToArray());

        private static CBORValue ValueOf(Object? Value)

            => Value switch {

                   null                                             => CBORValue.Null,
                   Boolean b                                        => CBORValue.FromBoolean(b),
                   String s                                         => CBORValue.FromText(s),
                   Byte[] bytes                                     => CBORValue.FromBytes(bytes),
                   ReadOnlyMemory<Byte> memory                      => CBORValue.FromBytes(memory.ToArray()),
                   Memory<Byte> memory                              => CBORValue.FromBytes(memory.ToArray()),
                   Int32 i                                          => CBORValue.FromInt64(i),
                   Int64 l                                          => CBORValue.FromInt64(l),
                   UInt32 u                                         => CBORValue.FromUInt64(u),
                   UInt64 ul                                        => CBORValue.FromUInt64(ul),

                   DateTimeOffset time                              => CBORValue.Tagged(CBORTag.DateTimeString,
                                                                                        CBORValue.FromText(time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture))),

                   IEnumerable<KeyValuePair<String, Object?>> map   => MapOf(map),
                   IEnumerable<KeyValuePair<String, UInt64>> counts => MapOf(counts.Select(pair => new KeyValuePair<String, Object?>(pair.Key, pair.Value))),
                   System.Collections.IEnumerable list              => CBORValue.FromArray(list.Cast<Object?>().Select(ValueOf).ToArray()),

                   _ => throw new ArgumentException($"{Value.GetType().Name} has no CBOR form here.", nameof(Value))

               };

        #endregion

        #region Decode(Bytes)

        /// <summary>
        /// How messages are read: what comes from the other side, so no deeper
        /// than this protocol ever goes, and no key twice.
        /// </summary>
        private static readonly CBORReaderOptions readerOptions = new () {
                                                                      MaxDepth            = 16,
                                                                      DuplicateKeyPolicy  = CBORDuplicateKeyPolicy.Error,
                                                                      UTF8Validation      = CBORUTF8Validation.Strict
                                                                  };

        /// <summary>
        /// A message: a map with text keys - its values strings, numbers
        /// (Int64, or UInt64 above that), booleans, byte strings, times, maps
        /// and lists. A <see cref="FormatException"/> for anything else.
        /// </summary>
        public static Dictionary<String, Object?> Decode(ReadOnlyMemory<Byte> Bytes)
        {

            CBORValue message;

            try
            {
                message = CBORValue.Parse(Bytes.Span, readerOptions);
            }
            catch (Exception e) when (e is CBORException or OverflowException or InvalidOperationException or ArgumentException)
            {
                throw new FormatException($"The message is no CBOR of this protocol: {e.Message}", e);
            }

            if (message.Kind != CBORValueKind.Map)
                throw new FormatException("A message is a CBOR map.");

            return MapFrom(message);

        }

        private static Dictionary<String, Object?> MapFrom(CBORValue Map)
        {

            var map = new Dictionary<String, Object?>(StringComparer.Ordinal);

            foreach (var (key, value) in Map.AsMap())
            {

                if (key.Kind != CBORValueKind.TextString)
                    throw new FormatException("The keys of a map are text.");

                if (!map.TryAdd(key.AsText(), ValueFrom(value)))
                    throw new FormatException($"The key '{key.AsText()}' is in a map twice.");

            }

            return map;

        }

        private static Object? ValueFrom(CBORValue Value)

            => Value.Kind switch {

                   CBORValueKind.Null             => null,
                   CBORValueKind.Boolean          => Value.AsBoolean(),
                   CBORValueKind.TextString       => Value.AsText(),
                   CBORValueKind.ByteString       => Value.AsBytes(),

                   CBORValueKind.UnsignedInteger  => Value.AsUInt64() is var unsigned && unsigned <= Int64.MaxValue
                                                         ? (Object) (Int64) unsigned
                                                         : unsigned,

                   CBORValueKind.NegativeInteger  => Value.TryGetInt64(out var negative)
                                                         ? negative
                                                         : throw new FormatException("A number is below what this protocol knows."),

                   CBORValueKind.Tagged when Value.HasTag(CBORTag.DateTimeString)
                                                  => Value.UntaggedValue.TryGetText(out var text) &&
                                                     DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
                                                         ? time
                                                         : throw new FormatException("A time of tag 0 is text, as RFC 3339 has it."),

                   CBORValueKind.Tagged when Value.HasTag(CBORTag.EpochDateTime)
                                                  => Value.UntaggedValue.TryGetInt64(out var seconds) && seconds >= -62135596800 && seconds <= 253402300799
                                                         ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                                                         : throw new FormatException("A time of tag 1 is whole seconds since 1970."),

                   CBORValueKind.Tagged           => ValueFrom(Value.UntaggedValue),
                   CBORValueKind.Map              => MapFrom(Value),
                   CBORValueKind.Array            => Value.AsArray().Select(ValueFrom).ToList(),

                   _ => throw new FormatException($"A {Value.Kind} has no place in this protocol.")

               };

        #endregion


        #region Text(...) / Number(...) / Flag(...) / Bytes(...) / Time(...) / Map(...) / List(...)

        /// <summary>
        /// The text under the key; null where there is none.
        /// </summary>
        public static String? Text(IReadOnlyDictionary<String, Object?> Map, String Key)

            => Map.TryGetValue(Key, out var value)
                   ? value as String ?? (value is null ? null : throw new FormatException($"'{Key}' is text."))
                   : null;

        /// <summary>
        /// The number under the key, as a whole number that is not below zero;
        /// null where there is none.
        /// </summary>
        public static Int64? Number(IReadOnlyDictionary<String, Object?> Map, String Key)

            => Map.TryGetValue(Key, out var value)
                   ? value switch {
                         null                => null,
                         Int64 n when n >= 0 => n,
                         _                   => throw new FormatException($"'{Key}' is a whole number, not below zero.")
                     }
                   : null;

        /// <summary>
        /// The boolean under the key; false where there is none.
        /// </summary>
        public static Boolean Flag(IReadOnlyDictionary<String, Object?> Map, String Key)

            => Map.TryGetValue(Key, out var value) && (value is Boolean flag ? flag : value is null ? false : throw new FormatException($"'{Key}' is true or false."));

        /// <summary>
        /// The bytes under the key; null where there are none.
        /// </summary>
        public static Byte[]? Bytes(IReadOnlyDictionary<String, Object?> Map, String Key)

            => Map.TryGetValue(Key, out var value)
                   ? value as Byte[] ?? (value is null ? null : throw new FormatException($"'{Key}' is a byte string."))
                   : null;

        /// <summary>
        /// The time under the key; null where there is none.
        /// </summary>
        public static DateTimeOffset? Time(IReadOnlyDictionary<String, Object?> Map, String Key)

            => Map.TryGetValue(Key, out var value)
                   ? value switch {
                         null                 => null,
                         DateTimeOffset time  => time.ToUniversalTime(),
                         _                    => throw new FormatException($"'{Key}' is a time, in tag 0.")
                     }
                   : null;

        /// <summary>
        /// The map under the key; null where there is none.
        /// </summary>
        public static Dictionary<String, Object?>? Map(IReadOnlyDictionary<String, Object?> Map, String Key)

            => Map.TryGetValue(Key, out var value)
                   ? value as Dictionary<String, Object?> ?? (value is null ? null : throw new FormatException($"'{Key}' is a map."))
                   : null;

        /// <summary>
        /// The list under the key; empty where there is none.
        /// </summary>
        public static IReadOnlyList<Object?> List(IReadOnlyDictionary<String, Object?> Map, String Key)

            => Map.TryGetValue(Key, out var value)
                   ? value as List<Object?> ?? (value is null ? [] : throw new FormatException($"'{Key}' is a list."))
                   : [];

        #endregion

        #region Pairs(...)

        /// <summary>
        /// Key and value, for a map to encode.
        /// </summary>
        public static KeyValuePair<String, Object?> Pair(String Key, Object? Value)
            => new (Key, Value);

        #endregion

    }

}
