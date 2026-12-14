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

using System.Globalization;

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
        Unavailable,

        /// <summary>
        /// Somebody locked it - a WebDAV client that has it open - and the lock
        /// token was not given along.
        /// </summary>
        Locked,

        /// <summary>
        /// It is not the version the client said it changes: somebody else
        /// changed it meanwhile, and the change would have undone theirs.
        /// </summary>
        PreconditionFailed,

        /// <summary>
        /// It does not fit into what the login may keep in its private
        /// directory.
        /// </summary>
        QuotaExceeded,

        /// <summary>
        /// What arrived is not what the client said it sent: its SHA-256 is
        /// another than the one given along.
        /// </summary>
        DigestMismatch

    }


    /// <summary>
    /// Something asked of the virtual file system that could not be done, and why.
    /// </summary>
    public sealed class VirtualFileSystemException : Exception
    {

        #region Data

        private readonly String?    template;
        private readonly Object?[]  arguments;

        #endregion

        #region Properties

        /// <summary>
        /// Why, as a protocol can act on it.
        /// </summary>
        public VirtualFileSystemError  Error    { get; }

        #endregion

        #region Constructor(s)

        /// <summary>
        /// Something that could not be done, and why.
        /// </summary>
        /// <param name="Error">Why, as a protocol can act on it.</param>
        /// <param name="Message">Why, as a person can read it.</param>
        public VirtualFileSystemException(VirtualFileSystemError  Error,
                                          String                  Message)

            : base(Message)

        {
            this.Error      = Error;
            this.arguments  = [];
        }

        private VirtualFileSystemException(VirtualFileSystemError  Error,
                                           String                  Template,
                                           Object?[]               Arguments)

            : base(String.Format(CultureInfo.InvariantCulture, Template, Arguments))

        {
            this.Error      = Error;
            this.template   = Template;
            this.arguments  = Arguments;
        }

        #endregion


        #region (static) About(Error, Template, params Arguments)

        /// <summary>
        /// Something that could not be done, with the paths it is about kept
        /// apart from the words: a storage knows only its own paths - "/notes"
        /// - and the view of a login puts them where that login sees them -
        /// "/shared/notes" - with <see cref="Below"/>.
        /// </summary>
        /// <param name="Error">Why, as a protocol can act on it.</param>
        /// <param name="Template">Why, as a person can read it, with {0}, {1}, ... for the arguments.</param>
        /// <param name="Arguments">The arguments: every <see cref="VirtualPath"/> among them is one Below moves.</param>
        public static VirtualFileSystemException About(VirtualFileSystemError  Error,
                                                       String                  Template,
                                                       params Object?[]        Arguments)

            => new (Error, Template, Arguments);

        #endregion

        #region (static) NoDirectory(Parent, Doing)

        /// <summary>
        /// ParentMissing: "There is no directory '/notes' to write 'a.txt' into." -
        /// the same words wherever it is found out.
        /// </summary>
        /// <param name="Parent">The directory that is not there.</param>
        /// <param name="Doing">What was to be done, with the name: "write 'a.txt' into".</param>
        public static VirtualFileSystemException NoDirectory(VirtualPath  Parent,
                                                             String       Doing)

            => About(VirtualFileSystemError.ParentMissing, "There is no directory '{0}' to {1}.", Parent, Doing);

        #endregion

        #region Below(ShownAt)

        /// <summary>
        /// The same, with every path it is about read as one below the given
        /// path: a storage's "/notes" as "/shared/notes" where the storage is
        /// shown at "/shared". One made without <see cref="About"/> stays as it is.
        /// </summary>
        public VirtualFileSystemException Below(VirtualPath ShownAt)

            => template is null || ShownAt.IsRoot
                   ? this
                   : new (Error,
                          template,
                          [ .. arguments.Select(argument => argument is VirtualPath path
                                                                ? ShownAt.Append(path)
                                                                : argument) ]);

        #endregion

    }

}
