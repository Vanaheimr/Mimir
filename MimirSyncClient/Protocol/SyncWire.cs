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

using System.Formats.Cbor;
using System.Globalization;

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
        {

            var writer = new CborWriter(CborConformanceMode.Lax, convertIndefiniteLengthEncodings: false, allowMultipleRootLevelValues: false);

            WriteMap(writer, Map);

            return writer.Encode();

        }

        private static void WriteMap(CborWriter                                 Writer,
                                     IEnumerable<KeyValuePair<String, Object?>> Map)
        {

            var present = Map.Where(pair => pair.Value is not null).ToArray();

            Writer.WriteStartMap(present.Length);

            foreach (var (key, value) in present)
            {
                Writer.WriteTextString(key);
                WriteValue(Writer, value);
            }

            Writer.WriteEndMap();

        }

        private static void WriteValue(CborWriter  Writer,
                                       Object?     Value)
        {

            switch (Value)
            {

                case null:                 Writer.WriteNull();                     break;
                case Boolean b:            Writer.WriteBoolean(b);                 break;
                case String s:             Writer.WriteTextString(s);              break;
                case Byte[] bytes:         Writer.WriteByteString(bytes);          break;
                case ReadOnlyMemory<Byte> memory: Writer.WriteByteString(memory.Span); break;
                case Memory<Byte> memory:  Writer.WriteByteString(memory.Span);      break;
                case Int32 i:              Writer.WriteInt64(i);                   break;
                case Int64 l:              Writer.WriteInt64(l);                   break;
                case UInt32 u:             Writer.WriteUInt64(u);                  break;
                case UInt64 ul:            Writer.WriteUInt64(ul);                 break;

                case DateTimeOffset time:
                    Writer.WriteTag(CborTag.DateTimeString);
                    Writer.WriteTextString(time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture));
                    break;

                case IEnumerable<KeyValuePair<String, Object?>> map:
                    WriteMap(Writer, map);
                    break;

                case IEnumerable<KeyValuePair<String, UInt64>> counters:
                    WriteMap(Writer, counters.Select(pair => new KeyValuePair<String, Object?>(pair.Key, pair.Value)));
                    break;

                case System.Collections.IEnumerable list:
                    var items = list.Cast<Object?>().ToArray();
                    Writer.WriteStartArray(items.Length);
                    foreach (var item in items)
                        WriteValue(Writer, item);
                    Writer.WriteEndArray();
                    break;

                default:
                    throw new ArgumentException($"{Value.GetType().Name} has no CBOR form here.", nameof(Value));

            }

        }

        #endregion

        #region Decode(Bytes)

        /// <summary>
        /// A message: a map with text keys - its values strings, numbers
        /// (Int64, or UInt64 above that), booleans, byte strings, times, maps
        /// and lists. A <see cref="FormatException"/> for anything else.
        /// </summary>
        public static Dictionary<String, Object?> Decode(ReadOnlyMemory<Byte> Bytes)
        {

            try
            {

                var reader = new CborReader(Bytes, CborConformanceMode.Lax, allowMultipleRootLevelValues: false);

                if (reader.PeekState() != CborReaderState.StartMap)
                    throw new FormatException("A message is a CBOR map.");

                var map = ReadMap(reader, 0);

                if (reader.BytesRemaining > 0)
                    throw new FormatException("Something follows the map of the message.");

                return map;

            }
            catch (Exception e) when (e is CborContentException or InvalidOperationException or OverflowException)
            {
                throw new FormatException($"The message is no CBOR of this protocol: {e.Message}", e);
            }

        }

        private static Dictionary<String, Object?> ReadMap(CborReader  Reader,
                                                           Int32       Depth)
        {

            if (Depth > 16)
                throw new FormatException("The message is nested too deep.");

            var map = new Dictionary<String, Object?>(StringComparer.Ordinal);

            Reader.ReadStartMap();

            while (Reader.PeekState() != CborReaderState.EndMap)
            {

                if (Reader.PeekState() != CborReaderState.TextString)
                    throw new FormatException("The keys of a map are text.");

                var key = Reader.ReadTextString();

                if (!map.TryAdd(key, ReadValue(Reader, Depth)))
                    throw new FormatException($"The key '{key}' is in a map twice.");

            }

            Reader.ReadEndMap();

            return map;

        }

        private static Object? ReadValue(CborReader  Reader,
                                         Int32       Depth)
        {

            switch (Reader.PeekState())
            {

                case CborReaderState.Null:
                    Reader.ReadNull();
                    return null;

                case CborReaderState.Boolean:          return Reader.ReadBoolean();
                case CborReaderState.TextString:       return Reader.ReadTextString();
                case CborReaderState.ByteString:       return Reader.ReadByteString();

                case CborReaderState.UnsignedInteger:
                    var unsigned = Reader.ReadUInt64();
                    return unsigned <= Int64.MaxValue ? (Object) (Int64) unsigned : unsigned;

                case CborReaderState.NegativeInteger:  return Reader.ReadInt64();

                case CborReaderState.Tag:
                    var tag = Reader.PeekTag();
                    if (tag == CborTag.DateTimeString)
                        return Reader.ReadDateTimeOffset();
                    if (tag == CborTag.UnixTimeSeconds)
                        return Reader.ReadUnixTimeSeconds();
                    Reader.ReadTag();
                    return ReadValue(Reader, Depth);

                case CborReaderState.StartMap:
                    return ReadMap(Reader, Depth + 1);

                case CborReaderState.StartArray:

                    if (Depth > 16)
                        throw new FormatException("The message is nested too deep.");

                    var list = new List<Object?>();

                    Reader.ReadStartArray();

                    while (Reader.PeekState() != CborReaderState.EndArray)
                        list.Add(ReadValue(Reader, Depth + 1));

                    Reader.ReadEndArray();

                    return list;

                default:
                    throw new FormatException($"A {Reader.PeekState()} has no place in this protocol.");

            }

        }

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
