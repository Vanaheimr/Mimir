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
using System.Globalization;
using System.Security.Cryptography;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// A place where a login sees files, and whether it may write there.
    /// </summary>
    public readonly record struct SyncPlace(VirtualPath  Path,
                                            Boolean      CanWrite);

    /// <summary>
    /// The state of a file or directory as a login sees it.
    /// </summary>
    public readonly record struct SyncState(VirtualPath   Path,
                                            ReplicaState  State);

    /// <summary>
    /// A page of the feed of a sync client.
    /// </summary>
    /// <param name="Node">The id of the server that gave it.</param>
    /// <param name="Cursor">Where to go on from, on that server.</param>
    /// <param name="Reset">Whether it begins anew, with the state of everything.</param>
    /// <param name="More">Whether there is more right away.</param>
    /// <param name="Places">Where the login sees files.</param>
    /// <param name="States">What changed.</param>
    public sealed record SyncFeedPage(String                    Node,
                                      String                    Cursor,
                                      Boolean                   Reset,
                                      Boolean                   More,
                                      IReadOnlyList<SyncPlace>  Places,
                                      IReadOnlyList<SyncState>  States);


    /// <summary>
    /// The feed of the sync clients - what changed of what a login sees, from
    /// the journal of the replication - however it is asked for: over HTTP, or
    /// over the sync subsystem of SSH.
    /// </summary>
    public static class SyncFeed
    {

        #region Data

        /// <summary>
        /// How long a client may have the server wait for a change at most.
        /// </summary>
        public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(60);

        /// <summary>
        /// How many states a page has, unless the client says otherwise.
        /// </summary>
        public const Int32 DefaultMax = 1000;

        #endregion


        #region ReadAsync(Replicator, View, Since, Below, Max, Wait, CancellationToken)

        /// <summary>
        /// The next page of the feed for the login of the view: after the
        /// cursor - one of another server, of another view, or none begins
        /// anew - and, where nothing changed yet, after a wait for a change.
        /// </summary>
        /// <param name="Replicator">The replication, whose journal it is.</param>
        /// <param name="View">The login's view of the file system.</param>
        /// <param name="Since">The cursor of the last page; checked with <see cref="IsCursor"/> before.</param>
        /// <param name="Below">Only what is at or below this path.</param>
        /// <param name="Max">About how many states at most: 1 to 5000.</param>
        /// <param name="Wait">How long to wait for a change, where there is none yet: up to <see cref="MaxWait"/>.</param>
        /// <param name="CancellationToken">Stops the wait.</param>
        public static async Task<SyncFeedPage> ReadAsync(Replicator         Replicator,
                                                         FileSystemView     View,
                                                         String?            Since,
                                                         VirtualPath?       Below,
                                                         Int32              Max,
                                                         TimeSpan           Wait,
                                                         CancellationToken  CancellationToken)
        {

            var log     = Replicator.Log;
            var places  = View.SyncPlaces();
            var viewId  = ViewId(places);
            var max     = Math.Clamp(Max, 1, 5000);
            var wait    = Wait > MaxWait ? MaxWait : Wait;

            var since   = 0L;
            var reset   = true;

            if (Since is not null &&
                TryParseCursor(Since, out var node, out var sequence, out var seen) &&
                node == log.NodeId && seen == viewId && sequence <= log.Last)
            {
                since = sequence;
                reset = false;
            }

            var roots   = new Dictionary<String, ReplicaRoot?>(StringComparer.Ordinal);
            var states  = new List<SyncState>();
            var more    = false;
            var looked  = 0;

            while (true)
            {

                // Page by page through the journal, until there is enough of
                // what this login sees - or the end, or a good many looked at.
                do
                {

                    var entries = log.Since(since, max, out more);

                    foreach (var entry in entries)
                    {
                        states.AddRange(Shown(entry, Replicator, roots, places, Below));
                        since = entry.Sequence;
                    }

                    looked += entries.Count;

                } while (more && states.Count < max && looked < Math.Max(50 * max, 20000));

                if (states.Count > 0 || more)
                    break;

                // Nothing this login sees: on from the end of the journal, and
                // there wait, where the client wants to.

                since = Math.Max(since, log.Last);

                if (reset || wait <= TimeSpan.Zero)
                    break;

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
                timeout.CancelAfter(wait);

                var started = DateTimeOffset.UtcNow;

                try
                {
                    await log.WaitAsync(since, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested && !CancellationToken.IsCancellationRequested)
                {
                    break;
                }

                wait -= DateTimeOffset.UtcNow - started;

                if (wait <= TimeSpan.Zero)
                    wait = TimeSpan.FromMilliseconds(1);

            }

            return new SyncFeedPage(log.NodeId,
                                    Cursor(log.NodeId, since, viewId),
                                    reset,
                                    more,
                                    [ .. places.Select(place => new SyncPlace(place.ShownAt, place.Access == Access.Write)) ],
                                    states);

        }

        #endregion

        #region RecordedAsync(Replicator, View, Path, Sha256, CancellationToken)

        /// <summary>
        /// How long an upload waits for the replication to give what it wrote
        /// a version, at most.
        /// </summary>
        public static readonly TimeSpan RecordWait = TimeSpan.FromSeconds(2);

        /// <summary>
        /// The state the replication recorded for what was just written there -
        /// with the version a sync client tells by whether a server it talks to
        /// later has that upload, or something that came after it. Null without
        /// replication, where it took longer than <see cref="RecordWait"/>, or
        /// where the file is another already.
        /// </summary>
        public static async Task<ReplicaState?> RecordedAsync(Replicator?        Replicator,
                                                              FileSystemView     View,
                                                              VirtualPath        Path,
                                                              String?            Sha256,
                                                              CancellationToken  CancellationToken)
        {

            if (Replicator is null)
                return null;

            using var within = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
            within.CancelAfter(RecordWait);

            try
            {
                await Replicator.SettleAsync(within.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!CancellationToken.IsCancellationRequested)
            {
                return null;
            }

            return StateOf(Replicator, View, Path) is { Deleted: false } state &&
                   (Sha256 is null || String.Equals(state.Sha256, Sha256, StringComparison.OrdinalIgnoreCase))
                       ? state
                       : null;

        }

        #endregion

        #region StateOf(Replicator, View, Path)

        /// <summary>
        /// The state of one file or directory, as the feed would show it - null
        /// where the journal knows nothing of it.
        /// </summary>
        public static ReplicaState? StateOf(Replicator      Replicator,
                                            FileSystemView  View,
                                            VirtualPath     Path)
        {

            foreach (var place in View.SyncPlaces().OrderByDescending(place => place.ShownAt.Depth))
            {

                if (!Path.StartsWith(place.ShownAt) || Path == place.ShownAt)
                    continue;

                return Replicator.Owner(place.Storage, Path.RelativeTo(place.ShownAt)) is (ReplicaRoot root, VirtualPath inside) &&
                       Replicator.Log.Find(root.Name, inside) is ReplicaEntry entry
                           ? entry.State
                           : null;

            }

            return null;

        }

        #endregion

        #region ETagOf(Path, State)

        /// <summary>
        /// The ETag a file of that state has - as a download of it has it.
        /// </summary>
        public static String ETagOf(VirtualPath   Path,
                                    ReplicaState  State)

            => new FileEntry(Path, false, State.Length, new DateTimeOffset(State.Modified, TimeSpan.Zero), false, false, FileEntryKind.File).ETag!;

        #endregion

        #region IsCursor(Text)

        /// <summary>
        /// Whether the text is a cursor of some server: one of another server
        /// begins anew, but what is none is a mistake of the client's.
        /// </summary>
        public static Boolean IsCursor(String Text)

            => TryParseCursor(Text, out _, out _, out _);

        #endregion


        #region (private static) Shown(Entry, Replicator, Roots, Places, Below)

        /// <summary>
        /// An entry of the journal, as the login sees it: once for every place
        /// it sees it in - none for the configuration, for what it does not
        /// see, and for its places themselves.
        /// </summary>
        private static IEnumerable<SyncState> Shown(ReplicaEntry                                              Entry,
                                                    Replicator                                                Replicator,
                                                    Dictionary<String, ReplicaRoot?>                          Roots,
                                                    (IStorage Storage, VirtualPath ShownAt, Access Access)[]  Places,
                                                    VirtualPath?                                              Below)
        {

            if (Entry.Root == Replicator.ConfigRoot || Entry.State.Kind == ReplicaKind.Document)
                yield break;

            if (!Roots.TryGetValue(Entry.Root, out var root))
                Roots[Entry.Root] = root = Replicator.Resolve(Entry.Root);

            if (root is null)
                yield break;

            foreach (var place in Places)
            {

                if (StorageKeys.Locate(root.Storage, Entry.Path, place.Storage) is not VirtualPath inside || inside.IsRoot)
                    continue;

                var shown = place.ShownAt.Append(inside);

                if (Below is VirtualPath below && !shown.StartsWith(below))
                    continue;

                yield return new SyncState(shown, Entry.State);

            }

        }

        #endregion

        #region (private static) ViewId(Places) / Cursor(...) / TryParseCursor(...)

        /// <summary>
        /// What the login sees - its places, and what it may do there - in a
        /// few hex digits: a cursor of another view begins anew.
        /// </summary>
        private static String ViewId((IStorage Storage, VirtualPath ShownAt, Access Access)[] Places)
        {

            var text = String.Join("\n", Places.Select(place => $"{StorageKeys.Key(place.Storage, VirtualPath.Root)}\t{place.ShownAt}\t{place.Access}").
                                                Order(StringComparer.Ordinal));

            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..8];

        }

        private static String Cursor(String  Node,
                                     Int64   Sequence,
                                     String  View)

            => $"{Node}.{Sequence.ToString(CultureInfo.InvariantCulture)}.{View}";

        private static Boolean TryParseCursor(String      Text,
                                              out String  Node,
                                              out Int64   Sequence,
                                              out String  View)
        {

            var parts = Text.Trim().Split('.');

            Node      = parts.Length == 3 ? parts[0] : "";
            View      = parts.Length == 3 ? parts[2] : "";
            Sequence  = 0;

            return parts.Length == 3 &&
                   ReplicationLog.IsId(Node) &&
                   Int64.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out Sequence) &&
                   View.Length == 8 && View.All(Char.IsAsciiHexDigitLower);

        }

        #endregion

    }

}
