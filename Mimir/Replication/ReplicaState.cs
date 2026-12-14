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
    /// What a replicated thing is.
    /// </summary>
    public enum ReplicaKind
    {

        /// <summary>
        /// A file: its content is fetched by its SHA-256.
        /// </summary>
        File,

        /// <summary>
        /// A directory.
        /// </summary>
        Directory,

        /// <summary>
        /// A piece of the configuration - a login, its SSH keys, a shared link -
        /// as a JSON document that travels in the journal itself.
        /// </summary>
        Document

    }


    /// <summary>
    /// The state of one replicated thing, as one server knows it.
    /// </summary>
    /// <param name="Version">Which changes it has seen.</param>
    /// <param name="Kind">File, directory or document.</param>
    /// <param name="Deleted">Whether it was removed: a tombstone, so that the removal is not undone by a server that still has it.</param>
    /// <param name="Length">A file's length; 0 otherwise.</param>
    /// <param name="Modified">A file's time of change, in ticks of UTC; when a document changed.</param>
    /// <param name="Sha256">A file's SHA-256, in hex.</param>
    /// <param name="Document">A document's JSON.</param>
    /// <param name="Origin">The server that made this version.</param>
    /// <param name="Founded">For what was there before its server replicated - found by the first scan of its journal - when that server began to, in ticks of UTC; 0 for a change.</param>
    public sealed record ReplicaState(VersionVector  Version,
                                      ReplicaKind    Kind,
                                      Boolean        Deleted,
                                      Int64          Length,
                                      Int64          Modified,
                                      String?        Sha256,
                                      String?        Document,
                                      String         Origin,
                                      Int64          Founded = 0)
    {

        /// <summary>
        /// Whether the two states have the same content - whatever their
        /// versions and where they come from: both removed, both a directory,
        /// a file with the same bytes, a document with the same JSON.
        /// </summary>
        public Boolean SameContent(ReplicaState Other)

            => Deleted == Other.Deleted &&
               (Deleted ||
                (Kind == Other.Kind &&
                 Kind switch {
                     ReplicaKind.File      => Sha256 == Other.Sha256 && Length == Other.Length,
                     ReplicaKind.Document  => Document == Other.Document,
                     _                     => true
                 }));

        /// <summary>
        /// Which of two states made at the same time wins - the same answer on
        /// every server, whichever of them asks: something over nothing, a
        /// directory over a file, a change over what was there before its
        /// server replicated - and of two such the one of the server that
        /// replicated first, so that a server that joins takes what the others
        /// have, its first login included - then the later change over the
        /// earlier, and where both are equally late the one of the server with
        /// the greater id.
        /// </summary>
        public static ReplicaState Winner(ReplicaState A,
                                          ReplicaState B)
        {

            if (A.Deleted != B.Deleted)
                return A.Deleted ? B : A;

            if (A.Kind != B.Kind && (A.Kind == ReplicaKind.Directory || B.Kind == ReplicaKind.Directory))
                return A.Kind == ReplicaKind.Directory ? A : B;

            if ((A.Founded == 0) != (B.Founded == 0))
                return A.Founded == 0 ? A : B;

            if (A.Founded != B.Founded)
                return A.Founded < B.Founded ? A : B;

            if (A.Modified != B.Modified)
                return A.Modified > B.Modified ? A : B;

            var byOrigin = String.CompareOrdinal(A.Origin, B.Origin);

            if (byOrigin != 0)
                return byOrigin > 0 ? A : B;

            // The same server, the same time: the version that knows more.
            return A.Version.Compare(B.Version) == VersionOrder.Before ? B : A;

        }

    }

}
