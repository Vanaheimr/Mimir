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

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// What a change asks of what it changes - "only the version I read",
    /// "only where nothing is" - as one look at it: null where it may go on,
    /// why not otherwise, in words for the client. Asked once more right
    /// before the change, with nobody else changing it in between.
    /// </summary>
    /// <param name="Current">What is there now; null for nothing.</param>
    public delegate String? Precondition(FileEntry? Current);


    /// <summary>
    /// How a file is to be written.
    /// </summary>
    public sealed record WriteConditions
    {

        /// <summary>
        /// Whether a file that is there is replaced.
        /// </summary>
        public Boolean        Overwrite     { get; init; } = true;

        /// <summary>
        /// What has to hold for the file as it is, right before it is replaced.
        /// </summary>
        public Precondition?  Precondition  { get; init; }

        /// <summary>
        /// How long the content says it is, where it says: so that what does
        /// not fit is refused before it is sent.
        /// </summary>
        public Int64?         Length        { get; init; }

        /// <summary>
        /// The SHA-256 the content is to have, as 64 hex digits: content that
        /// arrives with another is not written.
        /// </summary>
        public String?        Sha256        { get; init; }

        /// <summary>
        /// The time of the last change the file is to have, where the writer
        /// says - a sync client gives the one the file has on its side.
        /// </summary>
        public DateTimeOffset? LastModified { get; init; }

    }


    /// <summary>
    /// One change, as a login sees it.
    /// </summary>
    /// <param name="Cursor">Where to go on from, to see what came after it.</param>
    /// <param name="Kind">What happened.</param>
    /// <param name="Path">Where, in the login's view - for a move, where it is now.</param>
    /// <param name="From">For a move, where it was.</param>
    /// <param name="Entry">What is there now, for what was made, changed or moved.</param>
    /// <param name="Login">Who did it.</param>
    /// <param name="Time">When.</param>
    public sealed record FileChange(String          Cursor,
                                    ChangeKind      Kind,
                                    VirtualPath     Path,
                                    VirtualPath?    From,
                                    FileEntry?      Entry,
                                    String?         Login,
                                    DateTimeOffset  Time);


    /// <summary>
    /// The changes after a cursor, as one login sees them.
    /// </summary>
    /// <param name="Cursor">Where to go on from next time.</param>
    /// <param name="Changes">The changes, oldest first.</param>
    /// <param name="More">Whether there are more than fitted in.</param>
    /// <param name="Reset">Whether the changes since the cursor are not known any more - a cursor of an earlier run of the server, or too old: everything is to be listed again, and Cursor is where to go on from after that.</param>
    public sealed record ChangesPage(String                       Cursor,
                                     IReadOnlyList<FileChange>    Changes,
                                     Boolean                      More,
                                     Boolean                      Reset);

}
