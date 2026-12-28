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

using System.Runtime.CompilerServices;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// Where a path of a storage is, as one key for every storage that shows
    /// it: two storages of one directory on the disk - the private directory
    /// of alice, and a mount of all private directories for the administrator
    /// - name the same file with the same key.
    /// </summary>
    internal static class StorageKeys
    {

        #region Data

        private static readonly ConditionalWeakTable<IStorage, String> ids = new();

        private static readonly StringComparison pathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                                                                       ? StringComparison.OrdinalIgnoreCase
                                                                       : StringComparison.Ordinal;

        #endregion


        #region Key(Storage, Inside)

        /// <summary>
        /// The key of the path in the storage: the full path on the disk for a
        /// directory there, an id of the storage and the path otherwise.
        /// </summary>
        public static String Key(IStorage     Storage,
                                 VirtualPath  Inside)

            => Storage is LocalStorage local
                   ? Inside.IsRoot
                         ? local.RootDirectory
                         : Path.Join(local.RootDirectory, Path.Join([ .. Inside.Segments ]))
                   : $"{ids.GetValue(Storage, _ => Guid.NewGuid().ToString("N"))}:{Inside}";

        #endregion

        #region IsSamePlace(Physical1, Physical2)

        /// <summary>
        /// Whether two paths on the disk are one, as the operating system has it:
        /// "/a.txt" and "/A.txt" are on Windows and macOS.
        /// </summary>
        public static Boolean IsSamePlace(String  Physical1,
                                          String  Physical2)

            => Physical1.Equals(Physical2, pathComparison);

        #endregion

        #region Locate(From, Inside, In)

        /// <summary>
        /// The path in one storage that a path of another storage is: the same
        /// for the same storage, the one below the other's root where both are
        /// directories on the disk and one is inside the other - null where
        /// the other storage does not show it.
        /// </summary>
        /// <param name="From">The storage the path is in.</param>
        /// <param name="Inside">The path.</param>
        /// <param name="In">The storage it is looked for in.</param>
        public static VirtualPath? Locate(IStorage     From,
                                          VirtualPath  Inside,
                                          IStorage     In)
        {

            if (ReferenceEquals(From, In))
                return Inside;

            if (From is not LocalStorage || In is not LocalStorage other)
                return null;

            var physical  = Key(From, Inside);
            var root      = other.RootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (physical.Equals(root, pathComparison))
                return VirtualPath.Root;

            if (!physical.StartsWith(root + Path.DirectorySeparatorChar, pathComparison))
                return null;

            var path = VirtualPath.Root;

            foreach (var segment in physical[(root.Length + 1)..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
                path = path.Combine(segment);

            return path;

        }

        #endregion

    }

}
