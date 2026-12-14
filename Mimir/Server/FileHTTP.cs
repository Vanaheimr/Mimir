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

using org.GraphDefined.Vanaheimr.Hermod.HTTP;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// What serving a file over HTTP needs and Hermod leaves to the handler
    /// for content it does not hold in memory: the media type of a name,
    /// ranges (RFC 9110, Section 14) and preconditions (Section 13).
    /// </summary>
    /// <remarks>
    /// Hermod's own resource layer answers ranges only for content in hand, up
    /// to 16 MiB. A file server's files are as large as they are, so the range
    /// is read from the file itself, and only it.
    /// </remarks>
    internal static class FileHTTP
    {

        #region Media types

        /// <summary>
        /// The media type a name's extension stands for, and whether the browser
        /// may show it rather than save it.
        /// </summary>
        /// <remarks>
        /// Shown are pictures, sound, video and plain text: what a browser
        /// renders without running anything. Everything else - HTML, SVG, PDF,
        /// scripts - is a download, whatever it is: a file somebody put on the
        /// server is somebody else's content on this server's origin.
        /// </remarks>
        private static readonly Dictionary<String, (String Type, Boolean Inline)> mediaTypes = new (StringComparer.OrdinalIgnoreCase) {

            [".txt"]   = ("text/plain; charset=utf-8",  true),
            [".text"]  = ("text/plain; charset=utf-8",  true),
            [".log"]   = ("text/plain; charset=utf-8",  true),
            [".md"]    = ("text/plain; charset=utf-8",  true),
            [".csv"]   = ("text/plain; charset=utf-8",  true),

            [".png"]   = ("image/png",                  true),
            [".jpg"]   = ("image/jpeg",                 true),
            [".jpeg"]  = ("image/jpeg",                 true),
            [".gif"]   = ("image/gif",                  true),
            [".webp"]  = ("image/webp",                 true),
            [".avif"]  = ("image/avif",                 true),
            [".bmp"]   = ("image/bmp",                  true),
            [".ico"]   = ("image/x-icon",               true),

            [".mp3"]   = ("audio/mpeg",                 true),
            [".ogg"]   = ("audio/ogg",                  true),
            [".opus"]  = ("audio/ogg",                  true),
            [".wav"]   = ("audio/wav",                  true),
            [".flac"]  = ("audio/flac",                 true),
            [".m4a"]   = ("audio/mp4",                  true),

            [".mp4"]   = ("video/mp4",                  true),
            [".m4v"]   = ("video/mp4",                  true),
            [".webm"]  = ("video/webm",                 true),
            [".mov"]   = ("video/quicktime",            true),

            [".pdf"]   = ("application/pdf",            false),
            [".json"]  = ("application/json",           false),
            [".xml"]   = ("application/xml",            false),
            [".html"]  = ("text/html; charset=utf-8",   false),
            [".htm"]   = ("text/html; charset=utf-8",   false),
            [".svg"]   = ("image/svg+xml",              false),
            [".js"]    = ("text/javascript",            false),
            [".css"]   = ("text/css",                   false),
            [".zip"]   = ("application/zip",            false),
            [".gz"]    = ("application/gzip",           false),
            [".tar"]   = ("application/x-tar",          false),
            [".7z"]    = ("application/x-7z-compressed", false)

        };

        /// <summary>
        /// The media type of a file by its name, and whether it may be shown.
        /// </summary>
        public static (HTTPContentType Type, Boolean Inline) MediaTypeOf(String Name)
        {

            if (mediaTypes.TryGetValue(Path.GetExtension(Name), out var known) &&
                HTTPContentType.TryParse(known.Type, out var type))
                return (type, known.Inline);

            return (HTTPContentType.Application.OCTETSTREAM, false);

        }

        #endregion

        #region TryParseRange(Range, Length, out Start, out Count, out Unsatisfiable)

        /// <summary>
        /// The one byte range a Range header asks for, within a representation
        /// of the given length.
        /// </summary>
        /// <returns>
        /// True for a range to answer with 206. False otherwise, and then
        /// Unsatisfiable says whether that is a 416 or the whole file - for a
        /// header that is no range, an unknown unit or several ranges, which
        /// Section 14.2 lets a server ignore.
        /// </returns>
        public static Boolean TryParseRange(String?    Range,
                                            Int64      Length,
                                            out Int64  Start,
                                            out Int64  Count,
                                            out Boolean Unsatisfiable)
        {

            Start          = 0;
            Count          = Length;
            Unsatisfiable  = false;

            if (Range is null)
                return false;

            var text = Range.Trim();

            if (!text.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                return false;

            var spec = text[6..].Trim();

            // Several ranges would be a multipart/byteranges answer; the
            // whole file is an answer too, and what clients that resume ask
            // for is one range.
            if (spec.Contains(','))
                return false;

            var dash = spec.IndexOf('-');

            if (dash < 0)
                return false;

            var first  = spec[..dash].Trim();
            var last   = spec[(dash + 1)..].Trim();

            if (first.Length == 0)
            {

                // "-n": the last n bytes.
                if (!Digits(last, out var suffix))
                    return false;

                if (suffix == 0 || Length == 0)
                {
                    Unsatisfiable = true;
                    return false;
                }

                Count  = Math.Min(suffix, Length);
                Start  = Length - Count;
                return true;

            }

            if (!Digits(first, out var from))
                return false;

            var to = Length - 1;

            if (last.Length > 0)
            {

                if (!Digits(last, out to))
                    return false;

                if (to < from)
                    return false;

            }

            if (from >= Length)
            {
                Unsatisfiable = true;
                return false;
            }

            to     = Math.Min(to, Length - 1);
            Start  = from;
            Count  = to - from + 1;

            return true;

        }

        private static Boolean Digits(String Text, out Int64 Value)
        {

            Value = 0;

            return Text.Length is > 0 and <= 18 &&
                   Text.All(Char.IsAsciiDigit) &&
                   Int64.TryParse(Text, NumberStyles.None, CultureInfo.InvariantCulture, out Value);

        }

        #endregion

        #region Matches(Header, ETag, Weak)

        /// <summary>
        /// Whether an If-Match or If-None-Match header names the given entity
        /// tag, or says "*". If-None-Match compares weakly - a W/ tag matches
        /// its strong twin - and If-Match strongly, where a W/ tag never does
        /// (Section 8.8.3.2).
        /// </summary>
        public static Boolean Matches(String   Header,
                                      String   ETag,
                                      Boolean  Weak)
        {

            foreach (var item in Header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {

                if (item == "*")
                    return true;

                var isWeak  = item.StartsWith("W/", StringComparison.Ordinal);
                var tag     = isWeak ? item[2..] : item;

                if (isWeak && !Weak)
                    continue;

                if (tag == ETag)
                    return true;

            }

            return false;

        }

        #endregion

        #region ReprDigest(Sha256) / TryParseReprDigest(Header, out Sha256) / WantsSha256(Header)

        /// <summary>
        /// The Repr-Digest field of RFC 9530 for a SHA-256 given as hex digits:
        /// "sha-256=:base64:".
        /// </summary>
        public static String ReprDigest(String Sha256)

            => $"sha-256=:{Convert.ToBase64String(Convert.FromHexString(Sha256))}:";

        /// <summary>
        /// The SHA-256 a Repr-Digest field names, as 64 lower-case hex digits;
        /// null where it names none - only other algorithms, which this server
        /// does not compute and so does not check. False for a field that is
        /// no Repr-Digest at all, or a SHA-256 that is not 32 bytes.
        /// </summary>
        public static Boolean TryParseReprDigest(String?      Header,
                                                 out String?  Sha256)
        {

            Sha256 = null;

            if (Header is null)
                return true;

            foreach (var member in Header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {

                var equals = member.IndexOf('=');

                if (equals <= 0)
                    return false;

                if (!member[..equals].Trim().Equals("sha-256", StringComparison.OrdinalIgnoreCase))
                    continue;

                var value = member[(equals + 1)..].Trim();

                if (value.Length < 2 || value[0] != ':' || value[^1] != ':')
                    return false;

                try
                {

                    var bytes = Convert.FromBase64String(value[1..^1]);

                    if (bytes.Length != 32)
                        return false;

                    Sha256 = Convert.ToHexStringLower(bytes);

                }
                catch (FormatException)
                {
                    return false;
                }

            }

            return true;

        }

        /// <summary>
        /// Whether a Want-Repr-Digest field asks for SHA-256: "sha-256=" with a
        /// preference above 0 (RFC 9530, Section 4).
        /// </summary>
        public static Boolean WantsSha256(String? Header)
        {

            foreach (var member in (Header ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {

                var equals = member.IndexOf('=');
                var name   = (equals < 0 ? member : member[..equals]).Trim();

                if (name.Equals("sha-256", StringComparison.OrdinalIgnoreCase))
                    return equals < 0 || !Int32.TryParse(member[(equals + 1)..].Trim(), out var preference) || preference > 0;

            }

            return false;

        }

        #endregion

        #region ParseDate(Text) / Seconds(Timestamp)

        /// <summary>
        /// An HTTP date (IMF-fixdate), or null for anything else - which
        /// Section 13.1.3 says to ignore.
        /// </summary>
        public static DateTimeOffset? ParseDate(String? Text)

            => Text is not null &&
               DateTimeOffset.TryParseExact(Text.Trim(), "r", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
                   ? date
                   : null;

        /// <summary>
        /// A time as an HTTP date carries it: in whole seconds.
        /// </summary>
        public static DateTimeOffset Seconds(DateTimeOffset Timestamp)

            => new (Timestamp.UtcTicks - Timestamp.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero);

        #endregion

    }


    /// <summary>
    /// A part of a stream: the given number of bytes from where the stream
    /// stands, and then its end - closing the stream below as soon as it is
    /// read to there.
    /// </summary>
    /// <remarks>
    /// Hermod copies a response's stream to the connection until it ends, and
    /// disposes it only once the response is sent - a moment after the client
    /// has the last byte, and not at all in Hermod before that was fixed. A
    /// file still open then is a file a client cannot replace or remove on
    /// Windows, though its download is complete. So this one closes the file
    /// the moment its last byte was read, before that byte is even sent, and
    /// Dispose does it for an answer that was cut off.
    /// </remarks>
    internal sealed class SliceStream(Stream  Inner,
                                      Int64   Length) : Stream
    {

        #region Data

        private Int64    remaining  = Length;
        private Boolean  closed;

        #endregion

        #region Properties

        public override Boolean  CanRead    => true;
        public override Boolean  CanSeek    => false;
        public override Boolean  CanWrite   => false;
        public override Int64    Length     { get; } = Length;
        public override Int64    Position
        {
            get => Length - remaining;
            set => throw new NotSupportedException();
        }

        #endregion


        #region Read(...) / ReadAsync(...)

        public override Int32 Read(Byte[] Buffer, Int32 Offset, Int32 Count)

            => Read(Buffer.AsSpan(Offset, Count));

        public override Int32 Read(Span<Byte> Buffer)
        {

            if (remaining <= 0 || closed)
                return Close(0);

            var read = Inner.Read(Buffer[..(Int32) Math.Min(Buffer.Length, remaining)]);

            return Advance(read);

        }

        public override Task<Int32> ReadAsync(Byte[] Buffer, Int32 Offset, Int32 Count, CancellationToken CancellationToken)

            => ReadAsync(Buffer.AsMemory(Offset, Count), CancellationToken).AsTask();

        public override async ValueTask<Int32> ReadAsync(Memory<Byte> Buffer, CancellationToken CancellationToken = default)
        {

            if (remaining <= 0 || closed)
                return Close(0);

            var read = await Inner.ReadAsync(Buffer[..(Int32) Math.Min(Buffer.Length, remaining)], CancellationToken).ConfigureAwait(false);

            return Advance(read);

        }

        private Int32 Advance(Int32 Read)
        {

            // A file that became shorter while it was read: what there is.
            if (Read == 0)
                return Close(0);

            remaining -= Read;

            if (remaining <= 0)
                Close(0);

            return Read;

        }

        private Int32 Close(Int32 Result)
        {

            if (!closed)
            {
                closed = true;
                Inner.Dispose();
            }

            return Result;

        }

        #endregion

        #region (static) Open(Stream, Start, Count, CancellationToken)

        /// <summary>
        /// The given bytes of a stream: seeked to where seeking works, read
        /// past where it does not.
        /// </summary>
        public static async Task<SliceStream> Open(Stream             Stream,
                                                   Int64              Start,
                                                   Int64              Count,
                                                   CancellationToken  CancellationToken)
        {

            try
            {

                if (Start > 0)
                {

                    if (Stream.CanSeek)
                        Stream.Seek(Start, SeekOrigin.Begin);

                    else
                    {

                        var buffer  = new Byte[81920];
                        var skip    = Start;

                        while (skip > 0)
                        {

                            var read = await Stream.ReadAsync(buffer.AsMemory(0, (Int32) Math.Min(buffer.Length, skip)), CancellationToken).ConfigureAwait(false);

                            if (read == 0)
                                break;

                            skip -= read;

                        }

                    }

                }

                return new SliceStream(Stream, Count);

            }
            catch
            {
                await Stream.DisposeAsync().ConfigureAwait(false);
                throw;
            }

        }

        #endregion


        #region Unsupported

        public override void   Flush() { }
        public override Int64  Seek(Int64 Offset, SeekOrigin Origin)          => throw new NotSupportedException();
        public override void   SetLength(Int64 Value)                         => throw new NotSupportedException();
        public override void   Write(Byte[] Buffer, Int32 Offset, Int32 Count) => throw new NotSupportedException();

        #endregion

        #region Dispose(Disposing)

        protected override void Dispose(Boolean Disposing)
        {

            if (Disposing)
                Close(0);

            base.Dispose(Disposing);

        }

        #endregion

    }

}
