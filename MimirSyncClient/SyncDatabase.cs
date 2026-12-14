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

using System.Text.Json;
using System.Security.Cryptography;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir.SyncClient
{

    /// <summary>
    /// What both sides last agreed on about one file or directory: the base
    /// a change on either side is told by.
    /// </summary>
    internal sealed class BaseEntry
    {

        /// <summary>
        /// Whether it is a directory.
        /// </summary>
        public Boolean       IsDirectory  { get; set; }

        /// <summary>
        /// Whether it was removed here, and the servers have not shown the
        /// removal back yet: a tombstone, kept until they do.
        /// </summary>
        public Boolean       Deleted      { get; set; }

        /// <summary>
        /// A file's length.
        /// </summary>
        public Int64         Size         { get; set; }

        /// <summary>
        /// The time of the last change of the local file, in UTC ticks.
        /// </summary>
        public Int64         LocalTicks   { get; set; }

        /// <summary>
        /// The time of the last change on the server, in UTC ticks.
        /// </summary>
        public Int64         ServerTicks  { get; set; }

        /// <summary>
        /// A file's SHA-256.
        /// </summary>
        public String?       Sha256       { get; set; }

        /// <summary>
        /// A file's ETag on the servers, for If-Match.
        /// </summary>
        public String?       ETag         { get; set; }

        /// <summary>
        /// The last version a server's feed showed - null for what was never
        /// shown yet.
        /// </summary>
        public SyncVersion?  Version      { get; set; }

        /// <summary>
        /// Whether it is a change made here, which a server took and its feed
        /// did not show back yet: a server that is gone before it handed it on
        /// may have taken it with it.
        /// </summary>
        public Boolean       Pending      { get; set; }

        /// <summary>
        /// For a change made here: the version the server that took it gave
        /// it, where it said so. A server whose state of it comes after that
        /// has it - and what came after it, which is applied here as any change
        /// there; one whose state does not lacks it.
        /// </summary>
        public SyncVersion?  Sent         { get; set; }

        /// <summary>
        /// Whether the server talked to now does not have that change: it is
        /// sent again.
        /// </summary>
        public Boolean       Repush       { get; set; }

    }


    /// <summary>
    /// What a sync client keeps about its folder: the base of every file and
    /// directory, where it is on each server's feed, and what is to be looked
    /// at again - in .mimir-sync/state.json inside the folder, a name the
    /// servers never take.
    /// </summary>
    internal sealed class SyncDatabase
    {

        #region Properties

        /// <summary>
        /// The client's id, made up at its first start: it names its conflict copies.
        /// </summary>
        public String                          ClientId  { get; private set; } = NewId();

        /// <summary>
        /// The path on the servers the folder is kept alike with.
        /// </summary>
        public String                          Remote    { get; private set; } = "/";

        /// <summary>
        /// The base, by the path relative to the folder, with '/'.
        /// </summary>
        public Dictionary<String, BaseEntry>   Entries   { get; } = new (StringComparer.Ordinal);

        /// <summary>
        /// The cursor of every server's feed, by the server's URL.
        /// </summary>
        public Dictionary<String, String>      Cursors   { get; } = new (StringComparer.Ordinal);

        /// <summary>
        /// Where the login sees files, as the feed said last.
        /// </summary>
        public List<RemotePlace>               Places    { get; } = [];

        /// <summary>
        /// Paths whose state is to be asked for again - a change that could not
        /// be applied when it came.
        /// </summary>
        public SortedSet<String>               Deferred  { get; } = new (StringComparer.Ordinal);

        #endregion

        #region Load(File, Remote)

        /// <summary>
        /// What was kept, for the given path on the servers - nothing where it
        /// was kept for another one.
        /// </summary>
        public static SyncDatabase Load(String  File,
                                        String  Remote)
        {

            var database = new SyncDatabase { Remote = Remote };

            if (!System.IO.File.Exists(File))
                return database;

            using var json = JsonDocument.Parse(System.IO.File.ReadAllBytes(File));
            var root = json.RootElement;

            if (root.TryGetProperty("client", out var client) && client.GetString() is String id && id.Length == 8)
                database.ClientId = id;

            if (!root.TryGetProperty("remote", out var remote) || remote.GetString() != Remote)
                return database;

            if (root.TryGetProperty("cursors", out var cursors))
                foreach (var cursor in cursors.EnumerateObject())
                    if (cursor.Value.GetString() is String text)
                        database.Cursors[cursor.Name] = text;

            if (root.TryGetProperty("places", out var places))
                foreach (var place in places.EnumerateArray())
                    database.Places.Add(new RemotePlace(place.GetProperty("path").GetString()!, place.GetProperty("canWrite").GetBoolean()));

            if (root.TryGetProperty("deferred", out var deferred))
                foreach (var path in deferred.EnumerateArray())
                    if (path.GetString() is String text)
                        database.Deferred.Add(text);

            if (root.TryGetProperty("entries", out var entries))
            {
                foreach (var item in entries.EnumerateArray())
                {
                    database.Entries[item.GetProperty("path").GetString()!] = new BaseEntry {
                        IsDirectory  = item.TryGetProperty("directory", out var directory) && directory.GetBoolean(),
                        Deleted      = item.TryGetProperty("deleted",   out var deleted)   && deleted.GetBoolean(),
                        Size         = item.TryGetProperty("size",      out var size)      ? size.GetInt64()   : 0,
                        LocalTicks   = item.TryGetProperty("local",     out var local)     ? local.GetInt64()  : 0,
                        ServerTicks  = item.TryGetProperty("server",    out var server)    ? server.GetInt64() : 0,
                        Sha256       = item.TryGetProperty("sha256",    out var sha256)    ? sha256.GetString() : null,
                        ETag         = item.TryGetProperty("etag",      out var etag)      ? etag.GetString()   : null,
                        Version      = item.TryGetProperty("version",   out var version)   ? SyncVersion.Parse(version) : null,
                        Pending      = item.TryGetProperty("pending",   out var pending)   && pending.GetBoolean(),
                        Sent         = item.TryGetProperty("sent",      out var sent)      ? SyncVersion.Parse(sent) : null,
                        Repush       = item.TryGetProperty("repush",    out var repush)    && repush.GetBoolean()
                    };
                }
            }

            return database;

        }

        #endregion

        #region Save(File)

        /// <summary>
        /// Everything, written anew - into a file beside it first, which then
        /// takes its place, so that a crash leaves the old one or the new one.
        /// </summary>
        public void Save(String File)
        {

            var temporary = File + ".new";

            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new Utf8JsonWriter(stream))
            {

                writer.WriteStartObject();
                writer.WriteString("client", ClientId);
                writer.WriteString("remote", Remote);

                writer.WriteStartObject("cursors");
                foreach (var cursor in Cursors)
                    writer.WriteString(cursor.Key, cursor.Value);
                writer.WriteEndObject();

                writer.WriteStartArray("places");
                foreach (var place in Places)
                {
                    writer.WriteStartObject();
                    writer.WriteString ("path",     place.Path);
                    writer.WriteBoolean("canWrite", place.CanWrite);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();

                writer.WriteStartArray("deferred");
                foreach (var path in Deferred)
                    writer.WriteStringValue(path);
                writer.WriteEndArray();

                writer.WriteStartArray("entries");
                foreach (var (path, entry) in Entries.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                {

                    writer.WriteStartObject();
                    writer.WriteString("path", path);

                    if (entry.IsDirectory)       writer.WriteBoolean("directory", true);
                    if (entry.Deleted)           writer.WriteBoolean("deleted",   true);
                    if (!entry.IsDirectory)
                    {
                        writer.WriteNumber("size",   entry.Size);
                        writer.WriteNumber("local",  entry.LocalTicks);
                        writer.WriteNumber("server", entry.ServerTicks);
                    }
                    if (entry.Sha256 is String sha256)  writer.WriteString("sha256", sha256);
                    if (entry.ETag   is String etag)    writer.WriteString("etag",   etag);

                    if (entry.Version is SyncVersion version)
                    {
                        writer.WriteStartObject("version");
                        foreach (var counter in version.Counters)
                            writer.WriteNumber(counter.Key, counter.Value);
                        writer.WriteEndObject();
                    }

                    if (entry.Pending)           writer.WriteBoolean("pending", true);

                    if (entry.Sent is SyncVersion sentVersion)
                    {
                        writer.WriteStartObject("sent");
                        foreach (var counter in sentVersion.Counters)
                            writer.WriteNumber(counter.Key, counter.Value);
                        writer.WriteEndObject();
                    }

                    if (entry.Repush)            writer.WriteBoolean("repush",  true);

                    writer.WriteEndObject();

                }
                writer.WriteEndArray();

                writer.WriteEndObject();

            }

            System.IO.File.Move(temporary, File, overwrite: true);

        }

        #endregion

        private static String NewId()
            => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));

    }

}
