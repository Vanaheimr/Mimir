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

using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Text.Json.Serialization;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// The configuration files of Mimir - the logins, the mounts - as JSON:
    /// read whole, and written whole under another name first, so that a
    /// crash in the middle of a save leaves the old file and not half a new one.
    /// </summary>
    internal static class JsonFile
    {

        #region Data

        internal static readonly JsonSerializerOptions Options = new() {
                                                                     WriteIndented           = true,
                                                                     PropertyNamingPolicy    = JsonNamingPolicy.CamelCase,
                                                                     DefaultIgnoreCondition  = JsonIgnoreCondition.WhenWritingNull,
                                                                     ReadCommentHandling     = JsonCommentHandling.Skip,
                                                                     AllowTrailingCommas     = true,

                                                                     // Files people read and edit, not HTML: a '+' in
                                                                     // a password hash stays a '+', and a path with an
                                                                     // umlaut stays readable.
                                                                     Encoder                 = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                                                                 };

        /// <summary>
        /// The same, on one line: for the documents the replication sends.
        /// </summary>
        internal static readonly JsonSerializerOptions Compact = new(Options) { WriteIndented = false };

        #endregion


        #region Read<T>(Path)

        /// <summary>
        /// What the file holds, or null where there is no file.
        /// </summary>
        public static T? Read<T>(String Path)
            where T : class
        {

            if (!File.Exists(Path))
                return null;

            try
            {
                return JsonSerializer.Deserialize<T>(File.ReadAllText(Path, Encoding.UTF8), Options)
                           ?? throw new InvalidDataException($"'{Path}' holds nothing.");
            }
            catch (JsonException e)
            {
                throw new InvalidDataException($"'{Path}' is no valid JSON: {e.Message}", e);
            }

        }

        #endregion

        #region Write<T>(Path, Value)

        /// <summary>
        /// The file, holding the value - all of it, or the file as it was.
        /// </summary>
        public static void Write<T>(String  Path,
                                    T       Value)
        {

            var directory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!;

            Directory.CreateDirectory(directory);

            var temporary = System.IO.Path.Join(directory, $".{System.IO.Path.GetFileName(Path)}.{Guid.NewGuid():N}.tmp");

            try
            {

                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, Value, Options);
                    stream.Write("\n"u8);
                    stream.Flush(flushToDisk: true);
                }

                File.Move(temporary, Path, overwrite: true);

            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }

        }

        #endregion

    }

}
