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

using System.Text.RegularExpressions;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// Files and directories that are nobody's business but the server's:
    /// password hashes, one-time password secrets, the secrets of the peers,
    /// the key of the TLS certificate.
    /// </summary>
    /// <remarks>
    /// <para>
    /// On Linux and macOS a new file is readable by every user of the machine
    /// under the usual umask. These are made with the mode 0600, and their
    /// directories with 0700 - when they are made, not afterwards: there is no
    /// moment in which somebody else could open them.
    /// </para>
    /// <para>
    /// On Windows they inherit the rights of the directory they are in, which
    /// is the administrator's choice; nothing is changed there.
    /// </para>
    /// </remarks>
    public static partial class PrivateFiles
    {

        #region Data

        /// <summary>rw for the owner: 0600.</summary>
        private const UnixFileMode fileMode       = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        /// <summary>rwx for the owner: 0700.</summary>
        private const UnixFileMode directoryMode  = fileMode | UnixFileMode.UserExecute;

        /// <summary>Everything group and others may be allowed.</summary>
        private const UnixFileMode notTheOwner    = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                                                    UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

        /// <summary>
        /// The other name <see cref="JsonFile"/> writes a file under first.
        /// </summary>
        [GeneratedRegex(@"^\..+\.[0-9a-f]{32}\.tmp$")]
        private static partial Regex HalfWritten();

        #endregion


        #region CreateDirectory(Directory)

        /// <summary>
        /// The directory, and those above it that are not there - each made for
        /// the owner alone. One that is there stays as it is.
        /// </summary>
        public static void CreateDirectory(String Directory)
        {

            if (OperatingSystem.IsWindows())
                System.IO.Directory.CreateDirectory(Directory);

            else
                System.IO.Directory.CreateDirectory(Directory, directoryMode);

        }

        #endregion

        #region Create(File, Mode, Share = None)

        /// <summary>
        /// The file, to be written: made for the owner alone, where it is made.
        /// </summary>
        /// <param name="File">The file.</param>
        /// <param name="Mode">Whether it is made anew, emptied or added to.</param>
        /// <param name="Share">What others may do with it meanwhile.</param>
        public static FileStream Create(String     File,
                                        FileMode   Mode,
                                        FileShare  Share   = FileShare.None)
        {

            var options = new FileStreamOptions {
                              Mode    = Mode,
                              Access  = FileAccess.Write,
                              Share   = Share
                          };

            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = fileMode;

            return new FileStream(File, options);

        }

        #endregion

        #region Write(File, Content)

        /// <summary>
        /// The file with the given content, for the owner alone - all of it, or
        /// the file as it was: written under another name first.
        /// </summary>
        public static void Write(String              File,
                                 ReadOnlySpan<Byte>  Content)
        {

            var file       = Path.GetFullPath(File);
            var directory  = Path.GetDirectoryName(file)!;

            CreateDirectory(directory);

            var temporary  = Path.Join(directory, $".{Path.GetFileName(file)}.{Guid.NewGuid():N}.tmp");

            try
            {

                using (var stream = Create(temporary, FileMode.CreateNew))
                {
                    stream.Write(Content);
                    stream.Flush(flushToDisk: true);
                }

                System.IO.File.Move(temporary, file, overwrite: true);

            }
            finally
            {
                if (System.IO.File.Exists(temporary))
                    System.IO.File.Delete(temporary);
            }

        }

        #endregion

        #region Restrict(Directory)

        /// <summary>
        /// The directory and the files right in it for the owner alone, as an
        /// earlier version of Mimir did not leave them - and what a crash left
        /// half written gone. A directory that is not there is no problem.
        /// </summary>
        /// <remarks>
        /// Links are left alone: what they point to is somewhere else, and
        /// somebody else's choice.
        /// </remarks>
        /// <param name="Directory">The directory.</param>
        /// <param name="Problems">What could not be changed, and why: files of another user.</param>
        /// <returns>How many could be read by somebody else before.</returns>
        public static Int32 Restrict(String                     Directory,
                                     out IReadOnlyList<String>  Problems)
        {

            var problems  = new List<String>();
            var changed   = 0;

            Problems      = problems;

            if (!System.IO.Directory.Exists(Directory))
                return 0;

            foreach (var file in System.IO.Directory.GetFiles(Directory, ".*.tmp"))
            {
                if (HalfWritten().IsMatch(Path.GetFileName(file)))
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        problems.Add($"{file}: {e.Message}");
                    }
                }
            }

            if (OperatingSystem.IsWindows())
                return 0;

            foreach (var entry in new DirectoryInfo(Directory).EnumerateFiles().Cast<FileSystemInfo>().Prepend(new DirectoryInfo(Directory)))
            {

                try
                {

                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                        (entry.UnixFileMode & notTheOwner) == 0)
                        continue;

                    entry.UnixFileMode &= ~notTheOwner;
                    changed++;

                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    problems.Add($"{entry.FullName}: {e.Message}");
                }

            }

            return changed;

        }

        #endregion

        #region IsPrivate(Directory)

        /// <summary>
        /// Whether nobody but the owner may look into the directory - always
        /// true on Windows, where this cannot be told by a mode.
        /// </summary>
        public static Boolean IsPrivate(String Directory)

            => OperatingSystem.IsWindows() ||
               (File.GetUnixFileMode(Directory) & notTheOwner) == 0;

        #endregion

    }

}
