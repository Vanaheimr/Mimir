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
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Security.Cryptography;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// One line of the replication journal: the state a replicated thing has
    /// had since the change with this number.
    /// </summary>
    /// <param name="Sequence">The number of the change on this server.</param>
    /// <param name="Root">What it belongs to: "home/alice", "mount/team", "config".</param>
    /// <param name="Path">Where it is in there.</param>
    /// <param name="State">Its state.</param>
    /// <param name="Recorded">For a removal: when this server learned of it, in ticks of UTC; 0 where that was not noted. Its own business, and not told to the peers.</param>
    public sealed record ReplicaEntry(Int64         Sequence,
                                      String        Root,
                                      VirtualPath   Path,
                                      ReplicaState  State,
                                      Int64         Recorded = 0);


    /// <summary>
    /// What a server knows about everything it replicates - every file, every
    /// directory, every piece of the configuration, removed ones included -
    /// and the journal of how that came to be, kept on the disk.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The journal is a file of JSON lines, one per change, appended to and
    /// read once at start. It holds states, not steps: where something changed
    /// three times, the last line counts, and the lines before it are dropped
    /// when the file is written anew, now and then. Other servers ask for the
    /// lines after the number they had last, and get the state of everything
    /// that changed since.
    /// </para>
    /// <para>
    /// What was removed is known as removed, so that a server or a client that
    /// still has it does not bring it back - until <see cref="ForgetRemoved"/>
    /// is told that nobody needs to know any more.
    /// </para>
    /// <para>
    /// The directory also holds the server's id - made up at the first start.
    /// A copy of the directory on another server would make two servers one:
    /// a server set up anew from a backup is given a new id by removing
    /// node.json.
    /// </para>
    /// </remarks>
    public sealed class ReplicationLog : IDisposable
    {

        #region (private records) node.json

        private sealed record NodeFile(String Id, DateTimeOffset? Founded);

        #endregion

        #region Data

        private readonly Lock                                       padlock     = new();
        private readonly Dictionary<String, ReplicaEntry>           index       = new (StringComparer.Ordinal);
        private readonly Dictionary<String, HashSet<String>>        bySha256    = new (StringComparer.Ordinal);

        // The keys in their order, for what is below a path, and by the number
        // of their last change, for what changed since: both are asked for all
        // the time, and are found without looking at everything known.
        private readonly SortedSet<String>                          sortedKeys  = new (StringComparer.Ordinal);
        private readonly SortedSet<(Int64 Sequence, String Key)>    bySequence  = new (Comparer<(Int64 Sequence, String Key)>.Create((a, b) => a.Sequence.CompareTo(b.Sequence)));

        private readonly TimeProvider                               clock;
        private          FileStream?                                file;
        private          Int64                                      last;
        private          Int64                                      lines;
        private          TaskCompletionSource                       next        = new (TaskCreationOptions.RunContinuationsAsynchronously);

        #endregion

        #region Properties

        /// <summary>
        /// Where the journal and the id are; null for a journal in memory only.
        /// </summary>
        public String?  Directory    { get; }

        /// <summary>
        /// This server's id: 16 hex digits, made up once.
        /// </summary>
        public String   NodeId       { get; }

        /// <summary>
        /// When this server began to replicate: when its journal was made.
        /// </summary>
        public DateTimeOffset  Founded  { get; }

        /// <summary>
        /// The number of the last change.
        /// </summary>
        public Int64    Last
        {
            get
            {
                lock (padlock)
                    return last;
            }
        }

        /// <summary>
        /// How many things - removed ones included - are known.
        /// </summary>
        public Int32    Count
        {
            get
            {
                lock (padlock)
                    return index.Count;
            }
        }

        #endregion

        #region Events

        /// <summary>
        /// A line was appended - outside the lock.
        /// </summary>
        public event Action<ReplicaEntry>? Appended;

        #endregion

        #region Constructor(s)

        /// <summary>
        /// The journal in the given directory - empty, and with a new id, where
        /// there is none yet.
        /// </summary>
        /// <param name="Directory">Where it is kept; null to keep it in memory only, as the tests do.</param>
        /// <param name="NodeId">The id to use for a journal in memory.</param>
        /// <param name="Clock">The clock; the system's, unless a test has another.</param>
        public ReplicationLog(String?        Directory,
                              String?        NodeId   = null,
                              TimeProvider?  Clock    = null)
        {

            this.clock = Clock ?? TimeProvider.System;

            if (Directory is null)
            {
                this.NodeId   = NodeId ?? NewId();
                this.Founded  = clock.GetUtcNow();
                return;
            }

            this.Directory = Path.GetFullPath(Directory);

            // The journal holds the logins and their one-time password secrets.
            PrivateFiles.CreateDirectory(this.Directory);
            PrivateFiles.Restrict(this.Directory, out _);

            var nodeFile = Path.Combine(this.Directory, "node.json");
            var journal  = Path.Combine(this.Directory, "journal.jsonl");

            // An id without its journal would count its changes from 1 again -
            // numbers the other servers have seen already: a new server.
            if (JsonFile.Read<NodeFile>(nodeFile) is NodeFile node && IsId(node.Id) && File.Exists(journal))
            {
                this.NodeId   = node.Id;
                this.Founded  = node.Founded ?? File.GetCreationTimeUtc(nodeFile);
            }

            else
            {
                this.NodeId   = NodeId ?? NewId();
                this.Founded  = clock.GetUtcNow();
                JsonFile.Write(nodeFile, new NodeFile(this.NodeId, this.Founded));
                PrivateFiles.Write(journal, []);
            }

            if (File.Exists(journal))
                foreach (var line in File.ReadLines(journal, Encoding.UTF8))
                {

                    // A line cut short by a crash is the last one; it is lost,
                    // as its change was never answered as done.
                    if (TryParse(line, out var entry))
                    {
                        Index(entry);
                        last = Math.Max(last, entry.Sequence);
                        lines++;
                    }

                }

            if (lines > 2 * index.Count + 1000)
                Rewrite();

            var cutShort = EndsWithinALine(journal);

            file = PrivateFiles.Create(journal, FileMode.Append, FileShare.Read);

            // The next change on a line of its own: behind the rest of the one
            // that was cut short it would be lost as well, at the next start,
            // and its number given to another change.
            if (cutShort)
            {
                file.WriteByte((Byte) '\n');
                file.Flush(flushToDisk: true);
            }

        }

        private static Boolean EndsWithinALine(String Journal)
        {

            using var stream = File.OpenRead(Journal);

            if (stream.Length == 0)
                return false;

            stream.Seek(-1, SeekOrigin.End);

            return stream.ReadByte() != '\n';

        }

        private static String NewId()

            => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

        /// <summary>
        /// Whether the text is a server id: 16 lower-case hex digits.
        /// </summary>
        public static Boolean IsId(String? Text)

            => Text is { Length: 16 } && Text.All(Char.IsAsciiHexDigitLower);

        #endregion


        #region Find(Root, Path) / Below(Root, Path) / WithSha256(Sha256) / Roots()

        /// <summary>
        /// What is known about the thing, or null.
        /// </summary>
        public ReplicaEntry? Find(String       Root,
                                  VirtualPath  Path)
        {
            lock (padlock)
                return index.TryGetValue(Key(Root, Path), out var entry) ? entry : null;
        }

        /// <summary>
        /// Everything known below the path - not the path itself - deepest first.
        /// </summary>
        public IReadOnlyList<ReplicaEntry> Below(String       Root,
                                                 VirtualPath  Path)
        {

            var prefix = Key(Root, Path);

            if (!prefix.EndsWith('/'))
                prefix += "/";

            // '0' comes right after '/': up to there, everything begins with the
            // prefix - but for the thing of that very name.
            var end = prefix[..^1] + "0";

            ReplicaEntry[] below;

            lock (padlock)
                below = [ .. sortedKeys.GetViewBetween(prefix, end).
                                        Where (key => key.StartsWith(prefix, StringComparison.Ordinal)).
                                        Select(key => index[key]) ];

            return [ .. below.OrderByDescending(entry => entry.Path.Segments.Count).
                              ThenBy(entry => entry.Path.ToString(), StringComparer.Ordinal) ];

        }

        /// <summary>
        /// The files that are there with the given SHA-256.
        /// </summary>
        public IReadOnlyList<ReplicaEntry> WithSha256(String Sha256)
        {
            lock (padlock)
                return bySha256.TryGetValue(Sha256, out var keys)
                           ? [ .. keys.Select(key => index[key]) ]
                           : [];
        }

        /// <summary>
        /// Every root something is known of.
        /// </summary>
        public IReadOnlyList<String> Roots()
        {
            lock (padlock)
                return [ .. index.Values.Select(entry => entry.Root).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal) ];
        }

        #endregion

        #region Append(Root, Path, State) / AppendLocal(Root, Path, Make)

        /// <summary>
        /// A new state of the thing, as another server made it.
        /// </summary>
        public ReplicaEntry Append(String        Root,
                                   VirtualPath   Path,
                                   ReplicaState  State)

            => AppendLocal(Root, Path, _ => State);

        /// <summary>
        /// A new state of the thing, made with the number its change gets -
        /// for a change of this server, whose version counts that number.
        /// </summary>
        public ReplicaEntry AppendLocal(String                     Root,
                                        VirtualPath                Path,
                                        Func<Int64, ReplicaState>  Make)
        {

            ReplicaEntry          entry;
            TaskCompletionSource  woken;

            lock (padlock)
            {

                var state = Make(last + 1);

                entry = new ReplicaEntry(last + 1, Root, Path, state, state.Deleted ? clock.GetUtcNow().UtcTicks : 0);

                if (file is not null)
                {
                    file.Write(Serialize(entry));
                    file.Flush(flushToDisk: true);
                    lines++;
                }

                last = entry.Sequence;

                Index(entry);

                if (file is not null && lines > 2 * index.Count + 1000)
                    Rewrite();

                woken  = next;
                next   = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            }

            woken.TrySetResult();
            Appended?.Invoke(entry);

            return entry;

        }

        #endregion

        #region ForgetRemoved(UpTo, Before)

        /// <summary>
        /// Forget the files and directories removed before the given time -
        /// those the peers know to be removed as well.
        /// </summary>
        /// <remarks>
        /// Kept, however old, are the logins, keys and links that were removed:
        /// an old copy of the configuration would bring back a login somebody
        /// was locked out with. And the last change, whatever it is: its number
        /// tells after a restart where to count on, and one given out twice
        /// would be passed over by the peers.
        /// </remarks>
        /// <param name="UpTo">The number of the last change every peer has.</param>
        /// <param name="Before">Only what this server knows to be removed since before then.</param>
        /// <returns>How many were forgotten, how many are old enough, but not known to every peer, and the number of the last of those.</returns>
        public (Int32 Forgotten, Int32 Waiting, Int64 LastWaiting) ForgetRemoved(Int64           UpTo,
                                                                                 DateTimeOffset  Before)
        {

            lock (padlock)
            {

                var due          = new List<(Int64 Sequence, String Key)>();
                var waiting      = 0;
                var lastWaiting  = 0L;

                foreach (var change in bySequence)
                {

                    if (change.Sequence == last)
                        continue;

                    var entry = index[change.Key];

                    if (!entry.State.Deleted                       ||
                         entry.State.Kind == ReplicaKind.Document  ||
                         entry.Root       == Replicator.ConfigRoot ||
                         KnownSince(entry) >= Before.UtcTicks)
                        continue;

                    if (change.Sequence <= UpTo)
                        due.Add(change);
                    else
                    {
                        waiting++;
                        lastWaiting = change.Sequence;
                    }

                }

                foreach (var change in due)
                {
                    index.     Remove(change.Key);
                    sortedKeys.Remove(change.Key);
                    bySequence.Remove(change);
                }

                // Out of the file as well, where that is worth writing all of
                // it. Until then it may come back with a restart, and is
                // forgotten once more: nobody is harmed by that.
                if (due.Count > 0 && file is not null && (lines - index.Count) * 10 > lines)
                    Rewrite();

                return (due.Count, waiting, lastWaiting);

            }

        }

        /// <summary>
        /// Since when this server knows of the removal. Where that was not
        /// noted - by a version before this one - the time of the removal, but
        /// not from before there was a journal here: from another server then,
        /// whose clock may have been wrong.
        /// </summary>
        private Int64 KnownSince(ReplicaEntry Entry)

            => Entry.Recorded != 0
                   ? Entry.Recorded
                   : Math.Max(Entry.State.Modified, Founded.UtcTicks);

        #endregion

        #region Since(After, Max, out More) / WaitAsync(After, CancellationToken)

        /// <summary>
        /// What changed after the given number, oldest first, at most Max of it.
        /// </summary>
        public IReadOnlyList<ReplicaEntry> Since(Int64        After,
                                                 Int32        Max,
                                                 out Boolean  More)
        {

            lock (padlock)
            {

                // From After on, not from the number after it: there is none
                // after the greatest one a client can send.
                var changed = bySequence.GetViewBetween((After, ""), (Int64.MaxValue, "")).
                                         SkipWhile(change => change.Sequence <= After).
                                         Take(Max + 1).
                                         Select(change => index[change.Key]).
                                         ToList();

                More = changed.Count > Max;

                return More ? changed[..Max] : changed;

            }

        }

        /// <summary>
        /// Done once there is a change after the given number.
        /// </summary>
        public async Task WaitAsync(Int64              After,
                                    CancellationToken  CancellationToken)
        {

            Task woken;

            lock (padlock)
            {
                if (last > After)
                    return;
                woken = next.Task;
            }

            await woken.WaitAsync(CancellationToken).ConfigureAwait(false);

        }

        #endregion


        #region (private) Index(Entry) / Key(Root, Path)

        private void Index(ReplicaEntry Entry)
        {

            var key = Key(Entry.Root, Entry.Path);

            if (index.TryGetValue(key, out var before))
            {

                bySequence.Remove((before.Sequence, key));

                if (before.State.Sha256 is String old && bySha256.TryGetValue(old, out var had))
                {
                    had.Remove(key);
                    if (had.Count == 0)
                        bySha256.Remove(old);
                }

            }

            else
                sortedKeys.Add(key);

            index[key] = Entry;

            // A number twice is in no journal of ours: the later line counts.
            if (!bySequence.Add((Entry.Sequence, key)))
            {
                bySequence.Remove((Entry.Sequence, key));
                bySequence.Add   ((Entry.Sequence, key));
            }

            if (Entry.State is { Kind: ReplicaKind.File, Deleted: false, Sha256: String sha256 })
            {
                if (!bySha256.TryGetValue(sha256, out var keys))
                    bySha256[sha256] = keys = new HashSet<String>(StringComparer.Ordinal);
                keys.Add(key);
            }

        }

        private static String Key(String       Root,
                                  VirtualPath  Path)

            => Root + Path.ToString();

        #endregion

        #region (private) Rewrite()

        /// <summary>
        /// The journal written anew, with the last line of everything only.
        /// Where that fails - a full disk - the one there is stays in use.
        /// </summary>
        private void Rewrite()
        {

            var journal    = Path.Combine(Directory!, "journal.jsonl");
            var temporary  = journal + ".tmp";

            // One a crash left may still be readable by others: made anew.
            File.Delete(temporary);

            using (var stream = PrivateFiles.Create(temporary, FileMode.CreateNew))
            {

                foreach (var (_, key) in bySequence)
                    stream.Write(Serialize(index[key]));

                stream.Flush(flushToDisk: true);

            }

            // One that is open cannot be replaced on every system.
            var open = file is not null;

            file?.Dispose();

            try
            {
                File.Move(temporary, journal, overwrite: true);
                lines = index.Count;
            }
            finally
            {
                if (open)
                    file = PrivateFiles.Create(journal, FileMode.Append, FileShare.Read);
            }

        }

        #endregion

        #region (static) Serialize(Entry) / TryParse(Line, out Entry)

        /// <summary>
        /// One line of JSON, with its line feed.
        /// </summary>
        public static Byte[] Serialize(ReplicaEntry Entry)
        {

            using var buffer = new MemoryStream();

            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JsonFile.Options.Encoder }))
                Write(writer, Entry, Entry.Recorded);

            buffer.WriteByte((Byte) '\n');

            return buffer.ToArray();

        }

        /// <summary>
        /// The entry as JSON - in the journal, and as the replication API sends it:
        /// there without when this server learned of a removal.
        /// </summary>
        public static void Write(Utf8JsonWriter  Writer,
                                 ReplicaEntry    Entry,
                                 Int64           Recorded = 0)
        {

            var state = Entry.State;

            Writer.WriteStartObject();
            Writer.WriteNumber("seq",   Entry.Sequence);
            Writer.WriteString("root",  Entry.Root);
            Writer.WriteString("path",  Entry.Path.ToString());

            Writer.WriteStartObject("version");
            foreach (var (node, counter) in state.Version.Counters)
                Writer.WriteNumber(node, counter);
            Writer.WriteEndObject();

            Writer.WriteString("kind",  state.Kind switch { ReplicaKind.File => "file", ReplicaKind.Directory => "directory", _ => "document" });

            if (state.Deleted)
                Writer.WriteBoolean("deleted", true);

            if (state.Kind == ReplicaKind.File && !state.Deleted)
                Writer.WriteNumber("length", state.Length);

            Writer.WriteNumber("modified", state.Modified);

            if (state.Sha256 is not null)
                Writer.WriteString("sha256", state.Sha256);

            if (state.Document is not null)
                Writer.WriteString("document", state.Document);

            Writer.WriteString("origin", state.Origin);

            if (state.Founded != 0)
                Writer.WriteNumber("founded", state.Founded);

            if (Recorded != 0)
                Writer.WriteNumber("recorded", Recorded);

            Writer.WriteEndObject();

        }

        /// <summary>
        /// The entry in a line of JSON, as written by <see cref="Write"/>.
        /// </summary>
        public static Boolean TryParse(String                                    Line,
                                       [NotNullWhen(true)] out ReplicaEntry?     Entry)
        {

            Entry = null;

            try
            {
                using var json = JsonDocument.Parse(Line);
                return TryRead(json.RootElement, out Entry);
            }
            catch (JsonException)
            {
                return false;
            }

        }

        /// <summary>
        /// The entry in a JSON object, as written by <see cref="Write"/>.
        /// </summary>
        public static Boolean TryRead(JsonElement                               Json,
                                      [NotNullWhen(true)] out ReplicaEntry?     Entry)
        {

            Entry = null;

            if (Json.ValueKind != JsonValueKind.Object ||
                !Json.TryGetProperty("seq",      out var seq)      || !seq.TryGetInt64(out var sequence)       ||
                !Json.TryGetProperty("root",     out var root)     || root.GetString()   is not String rootText ||
                !Json.TryGetProperty("path",     out var path)     || !VirtualPath.TryParse(path.GetString(), out var virtualPath, out _) ||
                !Json.TryGetProperty("version",  out var version)  || version.ValueKind != JsonValueKind.Object  ||
                !Json.TryGetProperty("kind",     out var kind)     ||
                !Json.TryGetProperty("modified", out var modified) || !modified.TryGetInt64(out var ticks)    ||
                !Json.TryGetProperty("origin",   out var origin)   || origin.GetString() is not String originText)
                return false;

            var counters = new List<KeyValuePair<String, Int64>>();

            foreach (var counter in version.EnumerateObject())
            {
                if (!counter.Value.TryGetInt64(out var value))
                    return false;
                counters.Add(new (counter.Name, value));
            }

            ReplicaKind? replicaKind = kind.GetString() switch {
                                           "file"       => ReplicaKind.File,
                                           "directory"  => ReplicaKind.Directory,
                                           "document"   => ReplicaKind.Document,
                                           _            => null
                                       };

            if (replicaKind is null)
                return false;

            var deleted  = Json.TryGetProperty("deleted",  out var d) && d.ValueKind == JsonValueKind.True;
            var length   = Json.TryGetProperty("length",   out var l) && l.TryGetInt64(out var bytes) ? bytes : 0;
            var sha256   = Json.TryGetProperty("sha256",   out var h) ? h.GetString() : null;
            var document = Json.TryGetProperty("document", out var c) ? c.GetString() : null;
            var founded  = Json.TryGetProperty("founded",  out var f) && f.TryGetInt64(out var born) ? born : 0;
            var recorded = Json.TryGetProperty("recorded", out var r) && r.TryGetInt64(out var since) ? since : 0;

            if (sha256 is not null && (sha256.Length != 64 || !sha256.All(Char.IsAsciiHexDigitLower)))
                return false;

            if (replicaKind == ReplicaKind.File && !deleted && sha256 is null)
                return false;

            Entry = new ReplicaEntry(sequence,
                                     rootText,
                                     virtualPath,
                                     new ReplicaState(VersionVector.Of(counters), replicaKind.Value, deleted, length, ticks, sha256, document, originText, founded),
                                     recorded);

            return true;

        }

        #endregion

        #region Dispose()

        public void Dispose()
        {
            lock (padlock)
            {
                file?.Dispose();
                file = null;
            }
        }

        #endregion

    }

}
