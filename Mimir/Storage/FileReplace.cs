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

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

using Microsoft.Win32.SafeHandles;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// A file taking the place of another one, also while that one is read.
    /// </summary>
    /// <remarks>
    /// On Linux and macOS a rename does that: who has the old file open goes on
    /// reading it. On Windows <see cref="File.Move(String, String, Boolean)"/>
    /// is refused as long as anybody has the old file open, even where they
    /// allowed it to be deleted, as Mimir's downloads do. Windows 10 and newer
    /// can rename as the others do, on NTFS and ReFS, when it is asked to.
    /// </remarks>
    internal static class FileReplace
    {

        #region (private) Windows

        private const UInt32 DELETE                        = 0x00010000;
        private const UInt32 SYNCHRONIZE                   = 0x00100000;
        private const UInt32 FILE_SHARE_ALL                = 0x00000007;
        private const UInt32 OPEN_EXISTING                 = 3;
        private const UInt32 FILE_FLAG_OPEN_REPARSE_POINT  = 0x00200000;
        private const Int32  FileRenameInfoEx              = 22;
        private const UInt32 REPLACE_IF_EXISTS             = 0x00000001;
        private const UInt32 POSIX_SEMANTICS               = 0x00000002;

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [SupportedOSPlatform("windows")]
        private static extern SafeFileHandle CreateFile(String  FileName,
                                                        UInt32  DesiredAccess,
                                                        UInt32  ShareMode,
                                                        IntPtr  SecurityAttributes,
                                                        UInt32  CreationDisposition,
                                                        UInt32  FlagsAndAttributes,
                                                        IntPtr  TemplateFile);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [SupportedOSPlatform("windows")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern Boolean SetFileInformationByHandle(SafeFileHandle  File,
                                                                 Int32           InformationClass,
                                                                 Byte[]          Information,
                                                                 UInt32          Length);

        #endregion

        #region Move(Source, Target, Overwrite)

        /// <summary>
        /// The file under another name, in one step.
        /// </summary>
        /// <param name="Source">The file.</param>
        /// <param name="Target">Its new name.</param>
        /// <param name="Overwrite">Whether a file that has that name is replaced. Without it, one is an IOException.</param>
        public static void Move(String   Source,
                                String   Target,
                                Boolean  Overwrite)
        {
            try
            {
                File.Move(Source, Target, Overwrite);
            }
            catch (UnauthorizedAccessException) when (Overwrite && OperatingSystem.IsWindows() && TryReplace(Source, Target))
            {
                // Somebody reads it, and goes on reading what it was.
            }
        }

        #endregion

        #region (private) TryReplace(Source, Target)

        /// <summary>
        /// Whether Windows renamed it the other way. Not on a disk or a share
        /// that cannot do it, not over a file that is write-protected, and not
        /// where somebody has the old file open and allows nobody to delete it:
        /// then what Windows said first is the answer.
        /// </summary>
        [SupportedOSPlatform("windows")]
        private static Boolean TryReplace(String Source,
                                          String Target)
        {

            if (!File.Exists(Target))
                return false;

            using var file = CreateFile(Extended(Source), DELETE | SYNCHRONIZE, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);

            if (file.IsInvalid)
                return false;

            // FILE_RENAME_INFO: the flags, a handle that is not used, the length
            // of the name in bytes, and the name.
            var name         = Encoding.Unicode.GetBytes(Extended(Target));
            var lengthAt     = 2 * IntPtr.Size;
            var information  = new Byte[lengthAt + 4 + name.Length + 2];

            BinaryPrimitives.WriteUInt32LittleEndian(information,                    REPLACE_IF_EXISTS | POSIX_SEMANTICS);
            BinaryPrimitives.WriteInt32LittleEndian (information.AsSpan(lengthAt),   name.Length);
            name.CopyTo(information, lengthAt + 4);

            return SetFileInformationByHandle(file, FileRenameInfoEx, information, (UInt32) information.Length);

        }

        /// <summary>
        /// The path as Windows takes it at any length.
        /// </summary>
        private static String Extended(String File)
        {

            var full = Path.GetFullPath(File);

            return full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal)
                       ? full
                       : full.StartsWith(@"\\", StringComparison.Ordinal)
                             ? @"\\?\UNC\" + full[2..]
                             : @"\\?\"     + full;

        }

        #endregion

    }

}
