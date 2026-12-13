/*
 * Copyright (c) 2010-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of Vanaheimr Mimir <https://www.github.com/Vanaheimr/Mimir>
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

#region Usings

using System.Buffers;
using System.Diagnostics.CodeAnalysis;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// A path in the virtual file system: "/", "/home/notes.txt",
    /// "/shared/photos/2026". Always absolute, never with "." or "..", and
    /// every name in it one that every file system the data may end up on can
    /// store - so that what a client on Linux uploads, a client on Windows can
    /// still download.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every protocol hands its paths in through <see cref="TryParse"/>, so
    /// that nothing below it ever sees a path that climbs out of where it
    /// belongs. ".." is refused rather than resolved: a browser resolves it
    /// before it asks, and a client that sends one anyway is confused or up to
    /// something, and neither is helped by guessing what it meant.
    /// </para>
    /// <para>
    /// Names are compared ordinally, so "Notes.txt" and "notes.txt" are two
    /// names - which on a case-insensitive disk are one file. The storage below
    /// has the last word on that.
    /// </para>
    /// </remarks>
    public readonly struct VirtualPath : IEquatable<VirtualPath>,
                                         IComparable<VirtualPath>
    {

        #region Data

        /// <summary>
        /// The longest name, in UTF-16 code units: what NTFS, ext4 and APFS all take.
        /// </summary>
        public const Int32 MaxNameLength = 255;

        /// <summary>
        /// Names beginning with this belong to Mimir itself - the files an upload
        /// is written to before it replaces the real one - and are neither shown
        /// nor accepted.
        /// </summary>
        public const String ReservedPrefix = ".mimir-";

        /// <summary>
        /// What Windows cannot have in a name, besides the control characters.
        /// '/' separates names everywhere, '\' does on Windows.
        /// </summary>
        private static readonly SearchValues<Char> forbiddenCharacters = SearchValues.Create("/\\:*?\"<>|");

        /// <summary>
        /// The device names of Windows, which it refuses as a name with or
        /// without an extension: "NUL" and "nul.txt" alike.
        /// </summary>
        private static readonly HashSet<String> windowsDeviceNames = new (
            [ "CON", "PRN", "AUX", "NUL",
              "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
              "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³" ],
            StringComparer.OrdinalIgnoreCase
        );

        private readonly String[]? segments;

        #endregion

        #region Properties

        /// <summary>
        /// The root, "/".
        /// </summary>
        public static VirtualPath   Root
            => default;

        /// <summary>
        /// The names along the path, from the root down; none for the root.
        /// </summary>
        public IReadOnlyList<String>  Segments
            => segments ?? [];

        /// <summary>
        /// The number of names along the path.
        /// </summary>
        public Int32                Depth
            => segments?.Length ?? 0;

        /// <summary>
        /// Whether this is the root.
        /// </summary>
        public Boolean              IsRoot
            => Depth == 0;

        /// <summary>
        /// The last name; empty for the root.
        /// </summary>
        public String               Name
            => segments is { Length: > 0 }
                   ? segments[^1]
                   : "";

        /// <summary>
        /// The directory this is in; the root for the root.
        /// </summary>
        public VirtualPath          Parent
            => Depth <= 1
                   ? Root
                   : new VirtualPath(segments![..^1]);

        #endregion

        #region Constructor(s)

        private VirtualPath(String[] Segments)
        {
            segments = Segments.Length > 0 ? Segments : null;
        }

        #endregion


        #region (static) Parse   (Text)

        /// <summary>
        /// The path the text names, or an exception saying why it names none.
        /// </summary>
        /// <param name="Text">A path with '/' between its names; the leading '/' may be left out.</param>
        public static VirtualPath Parse(String Text)
        {

            if (TryParse(Text, out var path, out var problem))
                return path;

            throw new VirtualFileSystemException(VirtualFileSystemError.InvalidPath, problem);

        }

        #endregion

        #region (static) TryParse(Text, out Path, out Problem)

        /// <summary>
        /// The path the text names. Repeated and trailing slashes are dropped,
        /// "." and ".." are refused, and so is every name <see cref="IsValidName"/>
        /// refuses.
        /// </summary>
        /// <param name="Text">A path with '/' between its names; the leading '/' may be left out.</param>
        /// <param name="Path">The path.</param>
        /// <param name="Problem">Why the text names no path.</param>
        public static Boolean TryParse(String?                               Text,
                                       out VirtualPath                       Path,
                                       [NotNullWhen(false)] out String?      Problem)
        {

            Path     = Root;
            Problem  = null;

            if (Text is null)
            {
                Problem = "There is no path.";
                return false;
            }

            var names = Text.Split('/', StringSplitOptions.RemoveEmptyEntries);

            foreach (var name in names)
            {
                if (!IsValidName(name, out Problem))
                    return false;
            }

            Path = new VirtualPath(names);
            return true;

        }

        #endregion

        #region (static) IsValidName(Name, out Problem)

        /// <summary>
        /// Whether a file or directory may have the given name: not empty, not
        /// "." or "..", at most <see cref="MaxNameLength"/> long, without control
        /// characters or any of / \ : * ? " &lt; &gt; |, not ending in a dot or a
        /// space, not one of the device names of Windows, and not beginning with
        /// <see cref="ReservedPrefix"/>.
        /// </summary>
        /// <param name="Name">The name.</param>
        /// <param name="Problem">Why it may not.</param>
        public static Boolean IsValidName(String?                           Name,
                                          [NotNullWhen(false)] out String?  Problem)
        {

            Problem = Name switch {

                null or ""
                    => "A name cannot be empty.",

                "." or ".."
                    => $"'{Name}' is not a name - paths here are absolute, and never climb.",

                { Length: > MaxNameLength }
                    => $"A name can have at most {MaxNameLength} characters, and this one has {Name.Length}.",

                _ when Name.AsSpan().IndexOfAny(forbiddenCharacters) >= 0
                    => $"'{Name}' has one of / \\ : * ? \" < > | in it, which not every file system can store.",

                _ when Name.Any(Char.IsControl)
                    => $"'{Escape(Name)}' has a control character in it.",

                _ when Name.EndsWith('.') || Name.EndsWith(' ')
                    => $"'{Name}' ends in a dot or a space, which Windows silently drops.",

                _ when windowsDeviceNames.Contains(Name.Split('.')[0].TrimEnd(' '))
                    => $"'{Name}' is a device name on Windows, with or without an extension.",

                _ when Name.StartsWith(ReservedPrefix, StringComparison.OrdinalIgnoreCase)
                    => $"Names beginning with '{ReservedPrefix}' are Mimir's own.",

                _   => null

            };

            return Problem is null;

        }

        #endregion


        #region Combine(Name)

        /// <summary>
        /// The path of the given name in this directory.
        /// </summary>
        /// <param name="Name">One name - no '/' in it.</param>
        public VirtualPath Combine(String Name)
        {

            if (!IsValidName(Name, out var problem))
                throw new VirtualFileSystemException(VirtualFileSystemError.InvalidPath, problem);

            return new VirtualPath([ .. Segments, Name ]);

        }

        #endregion

        #region Append(Relative)

        /// <summary>
        /// The given path, read as relative to this one: "/shared" and
        /// "/photos/2026" are "/shared/photos/2026".
        /// </summary>
        public VirtualPath Append(VirtualPath Relative)

            => Relative.IsRoot
                   ? this
                   : new VirtualPath([ .. Segments, .. Relative.Segments ]);

        #endregion

        #region StartsWith(Ancestor)

        /// <summary>
        /// Whether this path is the given one or lies below it.
        /// </summary>
        public Boolean StartsWith(VirtualPath Ancestor)
        {

            if (Ancestor.Depth > Depth)
                return false;

            for (var i = 0; i < Ancestor.Depth; i++)
            {
                if (!String.Equals(segments![i], Ancestor.segments![i], StringComparison.Ordinal))
                    return false;
            }

            return true;

        }

        #endregion

        #region RelativeTo(Ancestor)

        /// <summary>
        /// The rest of this path below the given one: "/shared/photos/2026"
        /// relative to "/shared" is "/photos/2026".
        /// </summary>
        public VirtualPath RelativeTo(VirtualPath Ancestor)
        {

            if (!StartsWith(Ancestor))
                throw new ArgumentException($"'{this}' does not lie below '{Ancestor}'.", nameof(Ancestor));

            return new VirtualPath(segments?[Ancestor.Depth..] ?? []);

        }

        #endregion


        #region Operator overloading

        public static Boolean operator == (VirtualPath Path1, VirtualPath Path2)
            => Path1.Equals(Path2);

        public static Boolean operator != (VirtualPath Path1, VirtualPath Path2)
            => !Path1.Equals(Path2);

        #endregion

        #region IEquatable / IComparable

        public Boolean Equals(VirtualPath Other)

            => Depth == Other.Depth &&
               StartsWith(Other);

        public override Boolean Equals(Object? Object)

            => Object is VirtualPath other &&
               Equals(other);

        public override Int32 GetHashCode()
        {

            var hash = new HashCode();

            foreach (var segment in Segments)
                hash.Add(segment, StringComparer.Ordinal);

            return hash.ToHashCode();

        }

        public Int32 CompareTo(VirtualPath Other)

            => String.CompareOrdinal(ToString(), Other.ToString());

        #endregion

        #region (override) ToString()

        /// <summary>
        /// "/" and the names, with "/" between them.
        /// </summary>
        public override String ToString()

            => "/" + String.Join('/', Segments);

        #endregion


        #region (private static) Escape(Text)

        private static String Escape(String Text)

            => String.Concat(Text.Select(character => Char.IsControl(character)
                                                          ? $"\\u{(Int32) character:x4}"
                                                          : character.ToString()));

        #endregion

    }

}
