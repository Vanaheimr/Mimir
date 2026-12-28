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

using System.Text.Json.Serialization;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// Why something was kept.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter<KeptReason>))]
    public enum KeptReason
    {

        /// <summary>A file was replaced by another content: an old version of it.</summary>
        Replaced,

        /// <summary>A file or directory was removed.</summary>
        Deleted,

        /// <summary>Nothing was kept: a file or directory was moved, and what was kept of it before is found under its new path as well.</summary>
        Moved

    }


    /// <summary>
    /// Something that is no longer in the virtual file system, and still there.
    /// </summary>
    /// <param name="Id">Its name: the time, and a random number.</param>
    /// <param name="Path">Where it was, in the private directory or mount it was in - for a move, where it went.</param>
    /// <param name="Reason">Why it was kept.</param>
    /// <param name="IsDirectory">Whether it is a directory, with all that was in it.</param>
    /// <param name="At">When it was replaced, removed or moved.</param>
    /// <param name="By">The login that did it; null where another server did, and this one followed.</param>
    /// <param name="Length">Its length in bytes - of all files in it, for a directory.</param>
    /// <param name="Modified">When its content had last changed.</param>
    /// <param name="Sha256">The SHA-256 of a file, where it was known.</param>
    /// <param name="From">For a move, where it was before.</param>
    public sealed record KeptItem(String          Id,
                                  VirtualPath     Path,
                                  KeptReason      Reason,
                                  Boolean         IsDirectory,
                                  DateTimeOffset  At,
                                  String?         By,
                                  Int64           Length,
                                  DateTimeOffset  Modified,
                                  String?         Sha256   = null,
                                  VirtualPath?    From     = null);


    /// <summary>
    /// Something kept, as a login sees it.
    /// </summary>
    /// <param name="Path">Where it was, in the login's view.</param>
    /// <param name="Item">What it is.</param>
    /// <param name="CanRestore">Whether the login may bring it back, or remove it for good.</param>
    public sealed record KeptEntry(VirtualPath  Path,
                                   KeptItem     Item,
                                   Boolean      CanRestore);

}
