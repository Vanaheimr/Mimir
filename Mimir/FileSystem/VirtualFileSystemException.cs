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

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// Why something asked of the virtual file system could not be done. Every
    /// protocol turns these into its own answers - HTTP into status codes,
    /// SFTP into status packets - so each one says one thing a client can act
    /// on.
    /// </summary>
    public enum VirtualFileSystemError
    {

        /// <summary>
        /// There is nothing at the path - or nothing this login may know about.
        /// A mount a login may not read is not "forbidden" but absent: its name
        /// alone would say more than it should.
        /// </summary>
        NotFound,

        /// <summary>
        /// There is something, and this login may not do this with it: write
        /// where it may only read, or change a mount point or a directory Mimir
        /// makes up to hold them.
        /// </summary>
        AccessDenied,

        /// <summary>
        /// Something is at the path already, and was not to be replaced.
        /// </summary>
        AlreadyExists,

        /// <summary>
        /// The directory a new file or directory was to go into does not exist.
        /// </summary>
        ParentMissing,

        /// <summary>
        /// A directory was expected, and the path names a file.
        /// </summary>
        NotADirectory,

        /// <summary>
        /// A file was expected, and the path names a directory.
        /// </summary>
        IsADirectory,

        /// <summary>
        /// A directory was to be removed without what is in it, and is not empty.
        /// </summary>
        NotEmpty,

        /// <summary>
        /// Something was to move from one mount to another, which is a copy and
        /// a delete rather than a move, and not done behind the client's back.
        /// </summary>
        CrossMount,

        /// <summary>
        /// The path is no path: a name in it that no file system here may store,
        /// or a directory that was to move into itself.
        /// </summary>
        InvalidPath,

        /// <summary>
        /// The mount is configured, and its directory is not there - a disk not
        /// mounted, a share not reachable. Said as itself, never as "empty" or
        /// "not found": a sync client told that a folder vanished deletes its
        /// copy of it.
        /// </summary>
        Unavailable

    }


    /// <summary>
    /// Something asked of the virtual file system that could not be done, and why.
    /// </summary>
    /// <param name="Error">Why, as a protocol can act on it.</param>
    /// <param name="Message">Why, as a person can read it.</param>
    public sealed class VirtualFileSystemException(VirtualFileSystemError  Error,
                                                   String                  Message) : Exception(Message)
    {

        /// <summary>
        /// Why, as a protocol can act on it.
        /// </summary>
        public VirtualFileSystemError  Error    { get; } = Error;

    }

}
