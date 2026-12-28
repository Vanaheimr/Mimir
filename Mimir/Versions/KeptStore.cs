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

using System.Globalization;
using System.Security.Cryptography;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// What was removed from one directory of the server - a private directory,
    /// a mount - or replaced there, in a directory of Mimir's own inside it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Inside it, and so on the same disk: something is kept by giving it
    /// another name, however large it is, and brought back the same way. No
    /// path can name the directory - its name begins with
    /// <see cref="VirtualPath.ReservedPrefix"/> - so nobody lists, syncs or
    /// replicates it.
    /// </para>
    /// <para>
    /// Every kept thing is two entries in the directory of its month: the
    /// thing itself, named by its id, and what is known of it as JSON. The
    /// JSON is written first; one without its thing is what a crash left, and
    /// dropped.
    /// </para>
    /// </remarks>
    internal sealed class KeptStore
    {

        #region (private record) KeptRecord

        private sealed record KeptRecord(String           Path,
                                         KeptReason       Reason,
                                         Boolean          Directory,
                                         DateTimeOffset   At,
                                         String?          By,
                                         Int64            Length,
                                         DateTimeOffset   Modified,
                                         String?          Sha256,
                                         String?          From);

        #endregion

        #region Data

        /// <summary>
        /// The name of the directory.
        /// </summary>
        public const String DirectoryName = VirtualPath.ReservedPrefix + "versions";

        private const String timeFormat = "yyyyMMdd'T'HHmmssfff";

        private static readonly StringComparer pathComparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                                                                  ? StringComparer.OrdinalIgnoreCase
                                                                  : StringComparer.Ordinal;

        private readonly Lock                                 padlock  = new();
        private readonly Dictionary<String, KeptItem>         byId     = new (StringComparer.Ordinal);
        private readonly Dictionary<String, List<KeptItem>>   byPath   = new (pathComparer);
        private readonly List<KeptItem>                       moves    = [];
        private          Boolean                              loaded;
        private          Boolean                              existed;
        private          Int64                                bytes;

        #endregion

        #region Properties

        /// <summary>
        /// The directory whose things are kept.
        /// </summary>
        public LocalStorage  Storage      { get; }

        /// <summary>
        /// Where they are kept.
        /// </summary>
        public String        Directory    { get; }

        /// <summary>
        /// How many bytes all of them have.
        /// </summary>
        public Int64         Bytes
        {
            get
            {
                lock (padlock)
                {
                    Load();
                    return bytes;
                }
            }
        }

        #endregion

        #region Constructor(s)

        public KeptStore(LocalStorage Storage)
        {
            this.Storage    = Storage;
            this.Directory  = Path.Combine(Storage.RootDirectory, DirectoryName);
        }

        #endregion


        #region All() / Find(Id) / At(Path)

        /// <summary>
        /// Everything kept, the oldest first.
        /// </summary>
        public IReadOnlyList<KeptItem> All()
        {
            lock (padlock)
            {
                Load();
                return [ .. byId.Values.OrderBy(item => item.At).ThenBy(item => item.Id, StringComparer.Ordinal) ];
            }
        }

        /// <summary>
        /// The kept thing of the given id, or null.
        /// </summary>
        public KeptItem? Find(String Id)
        {
            lock (padlock)
            {
                Load();
                return byId.GetValueOrDefault(Id);
            }
        }

        /// <summary>
        /// What was kept from exactly this path, the oldest first.
        /// </summary>
        public IReadOnlyList<KeptItem> At(VirtualPath Path)
        {
            lock (padlock)
            {
                Load();
                return byPath.TryGetValue(Path.ToString(), out var items) ? [ .. items ] : [];
            }
        }

        #endregion

        #region History(Path)

        /// <summary>
        /// The files kept that were this one: from its path, and from where it
        /// was before it was moved here - or a directory above it was. The
        /// oldest first.
        /// </summary>
        public IReadOnlyList<KeptItem> History(VirtualPath Path)
        {

            var found    = new Dictionary<String, KeptItem>(StringComparer.Ordinal);
            var visited  = new HashSet<(String, DateTimeOffset)>();

            lock (padlock)
            {
                Load();
                Collect(Path, DateTimeOffset.MaxValue);
            }

            return [ .. found.Values.OrderBy(item => item.At).ThenBy(item => item.Id, StringComparer.Ordinal) ];

            void Collect(VirtualPath At, DateTimeOffset Before)
            {

                if (visited.Count > 1000 || !visited.Add((At.ToString(), Before)))
                    return;

                foreach (var item in byPath.GetValueOrDefault(At.ToString()) ?? [])
                    if (!item.IsDirectory && item.At < Before)
                        found[item.Id] = item;

                foreach (var move in moves)
                    if (move.At < Before && At.StartsWith(move.Path))
                        Collect(move.From!.Value.Append(At.RelativeTo(move.Path)), move.At);

            }

        }

        #endregion

        #region Knows(Path)

        /// <summary>
        /// Whether something is kept from this path or below it, or from where
        /// it was before.
        /// </summary>
        public Boolean Knows(VirtualPath Path)
        {
            lock (padlock)
            {
                Load();
                return byId.Values.Any(item => item.Path.StartsWith(Path) || (item.Reason == KeptReason.Moved && Path.StartsWith(item.Path)));
            }
        }

        #endregion


        #region NewId(At) / ContentOf(Id)

        public static String NewId(DateTimeOffset At)

            => $"{At.UtcDateTime.ToString(timeFormat, CultureInfo.InvariantCulture)}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}";

        /// <summary>
        /// Where the kept thing is on the disk.
        /// </summary>
        public String ContentOf(String Id)

            => Path.Combine(Directory, $"{Id[..4]}-{Id[4..6]}", Id);

        private String RecordOf(String Id)

            => ContentOf(Id) + ".json";

        private static Boolean IsId(String Text, out DateTimeOffset At)
        {

            At = default;

            return Text.Length == 27 && Text[18] == '-' &&
                   Text[19..].All(Char.IsAsciiHexDigitLower) &&
                   DateTimeOffset.TryParseExact(Text[..18], timeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out At);

        }

        #endregion

        #region Add(Item, Keep)

        /// <summary>
        /// Something more: what is known of it written down, then the thing
        /// itself put where <see cref="ContentOf"/> says.
        /// </summary>
        /// <param name="Item">What it is.</param>
        /// <param name="Keep">Puts it at the given place on the disk; null for a move, which keeps nothing.</param>
        public void Add(KeptItem         Item,
                        Action<String>?  Keep)
        {

            lock (padlock)
            {

                Load();

                var content = ContentOf(Item.Id);

                if (!System.IO.Directory.Exists(Directory))
                {

                    PrivateFiles.CreateDirectory(Directory);

                    // A name with a dot in front hides nothing on Windows.
                    if (OperatingSystem.IsWindows())
                        File.SetAttributes(Directory, FileAttributes.Directory | FileAttributes.Hidden);

                }

                JsonFile.Write(RecordOf(Item.Id),
                               new KeptRecord(Item.Path.ToString(), Item.Reason, Item.IsDirectory, Item.At, Item.By, Item.Length, Item.Modified, Item.Sha256, Item.From?.ToString()));

                try
                {
                    Keep?.Invoke(content);
                }
                catch
                {
                    TryDelete(RecordOf(Item.Id));
                    throw;
                }

                existed = true;
                Index(Item);

            }

        }

        #endregion

        #region Forget(Id) / Purge(Id)

        /// <summary>
        /// The thing is no longer here: it was brought back.
        /// </summary>
        public void Forget(String Id)
        {
            lock (padlock)
            {

                if (!byId.Remove(Id, out var item))
                    return;

                bytes -= item.Length;
                moves.Remove(item);

                if (byPath.TryGetValue(item.Path.ToString(), out var items))
                {
                    items.Remove(item);
                    if (items.Count == 0)
                        byPath.Remove(item.Path.ToString());
                }

                TryDelete(RecordOf(Id));

            }
        }

        /// <summary>
        /// The thing gone for good. What cannot be removed now - open on
        /// Windows - stays listed, and is tried again.
        /// </summary>
        public Boolean Purge(String Id)
        {
            lock (padlock)
            {

                if (!byId.ContainsKey(Id))
                    return false;

                if (!TryDelete(ContentOf(Id)))
                    return false;

                Forget(Id);

                return true;

            }
        }

        #endregion

        #region RemoveOrphans(Before)

        /// <summary>
        /// What nothing is known of - a record that was damaged - gone once it
        /// is old enough, and the directories of months that are empty.
        /// </summary>
        public void RemoveOrphans(DateTimeOffset Before)
        {
            lock (padlock)
            {

                Load();

                if (!System.IO.Directory.Exists(Directory))
                    return;

                foreach (var month in System.IO.Directory.GetDirectories(Directory))
                {

                    foreach (var entry in System.IO.Directory.GetFileSystemEntries(month))
                    {

                        var name = Path.GetFileName(entry);

                        if (name.EndsWith(".json", StringComparison.Ordinal))
                            name = name[..^5];

                        if (IsId(name, out var at) && at < Before && !byId.ContainsKey(name))
                            TryDelete(entry);

                    }

                    try
                    {
                        if (!System.IO.Directory.EnumerateFileSystemEntries(month).Any())
                            System.IO.Directory.Delete(month);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    { }

                }

            }
        }

        #endregion


        #region (private) Load() / Index(Item)

        /// <summary>
        /// What is on the disk, read once - and again where the directory came
        /// or went meanwhile: a disk mounted after the server started.
        /// </summary>
        private void Load()
        {

            var exists = System.IO.Directory.Exists(Directory);

            if (loaded && exists == existed)
                return;

            byId.  Clear();
            byPath.Clear();
            moves. Clear();
            bytes    = 0;
            loaded   = true;
            existed  = exists;

            if (!exists)
                return;

            var found = new List<KeptItem>();

            foreach (var month in System.IO.Directory.GetDirectories(Directory))
                foreach (var file in System.IO.Directory.GetFiles(month, "*.json"))
                {

                    var id = Path.GetFileNameWithoutExtension(file);

                    if (!IsId(id, out _))
                        continue;

                    KeptRecord? record;

                    try
                    {
                        record = JsonFile.Read<KeptRecord>(file);
                    }
                    catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
                    {
                        continue;
                    }

                    VirtualPath from = default;

                    if (record is null ||
                        !VirtualPath.TryParse(record.Path, out var path, out _) ||
                        (record.Reason == KeptReason.Moved && !VirtualPath.TryParse(record.From, out from, out _)))
                        continue;

                    var content = ContentOf(id);

                    if (record.Reason != KeptReason.Moved && !File.Exists(content) && !System.IO.Directory.Exists(content))
                    {
                        TryDelete(file);
                        continue;
                    }

                    found.Add(new KeptItem(id, path, record.Reason, record.Directory, record.At, record.By, record.Length, record.Modified, record.Sha256,
                                           record.Reason == KeptReason.Moved ? from : null));

                }

            foreach (var item in found.OrderBy(item => item.At).ThenBy(item => item.Id, StringComparer.Ordinal))
                Index(item);

        }

        private void Index(KeptItem Item)
        {

            byId[Item.Id]  = Item;
            bytes         += Item.Length;

            if (Item.Reason == KeptReason.Moved)
            {
                moves.Add(Item);
                return;
            }

            if (!byPath.TryGetValue(Item.Path.ToString(), out var items))
                byPath[Item.Path.ToString()] = items = [];

            items.Add(Item);

        }

        #endregion

        #region (private static) TryDelete(Path)

        /// <summary>
        /// The file or directory gone - true where there was none.
        /// </summary>
        private static Boolean TryDelete(String Path)
        {
            try
            {

                if (System.IO.Directory.Exists(Path))
                    System.IO.Directory.Delete(Path, recursive: true);

                else if (File.Exists(Path))
                    File.Delete(Path);

                return true;

            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        #endregion

    }

}
