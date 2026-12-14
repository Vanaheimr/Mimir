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

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Hermod.HTTP;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// The feed of a sync client: the state of everything a login sees, from
    /// the journal of the replication - which outlives a restart, and is had
    /// on every server alike.
    /// </summary>
    /// <remarks>
    /// <list type="table">
    ///   <item><term>GET /api/v1/sync?since={cursor}&amp;path=&amp;max=&amp;wait=</term><description>the state of what changed after the cursor; without one, of everything</description></item>
    ///   <item><term>GET /api/v1/sync/state/{path}</term><description>the state of one file or directory, as the feed would show it</description></item>
    ///   <item><term>GET /api/v1/sync/servers</term><description>the other servers that keep alike with this one, for a client to go to when this one is down</description></item>
    /// </list>
    /// <para>
    /// A cursor is this server's own: it names the server, how far its journal
    /// was read, and what the login saw then. A cursor of another server - or
    /// of this one, when the login now sees other mounts - begins anew, with
    /// the state of everything, and "reset": true.
    /// </para>
    /// </remarks>
    public sealed partial class MimirServer
    {

        #region Data

        private static readonly TimeSpan MaxFeedWait = TimeSpan.FromSeconds(60);

        #endregion

        #region (private) MapFeed(API)

        private void MapFeed(HTTPAPI API)
        {

            API.AddHandler(HTTPPath.Root + "v1/sync",          Protected(GetFeed,         Changes: false),  HTTPMethod.GET);
            API.AddHandler(HTTPPath.Root + "v1/sync/servers",  Protected(GetFeedServers,  Changes: false),  HTTPMethod.GET);
            API.AddHandler(HTTPPath.Root + "v1/sync/state",    Protected(GetFeedState,    Changes: false),  HTTPMethod.GET);
            API.AddHandler(HTTPPath.Root + "v1/sync/state/{path..}", Protected(GetFeedState, Changes: false), HTTPMethod.GET);

        }

        #endregion


        #region (private) GetFeed(Request, Who)

        private async Task<HTTPResponse> GetFeed(HTTPRequest    Request,
                                                 Authenticated  Who)
        {

            if (Options.Replication is not Replicator replicator)
                return Error(Request, HTTPStatusCode.NotFound, "NotFound", "This server keeps no journal for sync clients.");

            var log       = replicator.Log;
            var view      = FileSystem.For(Who.Account);
            var places    = view.SyncPlaces();
            var viewId    = ViewId(places);

            #region The parameters

            VirtualPath? below = null;

            if (Query(Request, "path") is String pathText)
            {
                if (!VirtualPath.TryParse(pathText, out var parsed, out var problem))
                    return Error(Request, HTTPStatusCode.BadRequest, "InvalidPath", problem ?? $"'{Printable(pathText)}' is no path.");
                below = parsed;
            }

            var max       = Query(Request, "max")  is String m && Int32.TryParse(m, NumberStyles.None, CultureInfo.InvariantCulture, out var most)
                                ? Math.Clamp(most, 1, 5000)
                                : 1000;

            var wait      = Query(Request, "wait") is String w && Int32.TryParse(w, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                                ? TimeSpan.FromSeconds(Math.Min(seconds, MaxFeedWait.TotalSeconds))
                                : TimeSpan.Zero;

            var since     = 0L;
            var reset     = true;

            if (Query(Request, "since") is String cursorText)
            {

                if (!TryParseFeedCursor(cursorText, out var node, out var sequence, out var seen))
                    return Error(Request, HTTPStatusCode.BadRequest, "BadRequest", $"'{Printable(cursorText)}' is no cursor: give the one the last answer had.");

                if (node == log.NodeId && seen == viewId && sequence <= log.Last)
                {
                    since = sequence;
                    reset = false;
                }

            }

            #endregion

            var roots     = new Dictionary<String, ReplicaRoot?>(StringComparer.Ordinal);
            var states    = new JArray();
            var more      = false;
            var looked    = 0;

            while (true)
            {

                // Page by page through the journal, until there is enough of
                // what this login sees - or the end, or a good many looked at.
                do
                {

                    var entries = log.Since(since, max, out more);

                    foreach (var entry in entries)
                    {
                        foreach (var state in Shown(entry, replicator, roots, places, below))
                            states.Add(state);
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

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Request.CancellationToken);
                timeout.CancelAfter(wait);

                var started = DateTimeOffset.UtcNow;

                try
                {
                    await log.WaitAsync(since, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested && !Request.CancellationToken.IsCancellationRequested)
                {
                    break;
                }

                wait -= DateTimeOffset.UtcNow - started;

                if (wait <= TimeSpan.Zero)
                    wait = TimeSpan.FromMilliseconds(1);

            }

            return JSONResponse(Request,
                                HTTPStatusCode.OK,
                                new JObject(
                                    new JProperty("node",    log.NodeId),
                                    new JProperty("cursor",  FeedCursor(log.NodeId, since, viewId)),
                                    new JProperty("reset",   reset),
                                    new JProperty("more",    more),
                                    new JProperty("places",  new JArray(places.Select(place => new JObject(
                                                                                                   new JProperty("path",      place.ShownAt.ToString()),
                                                                                                   new JProperty("canWrite",  place.Access == Access.Write)
                                                                                               )))),
                                    new JProperty("states",  states)
                                ),
                                response => response.CacheControl = "no-store");

        }

        #endregion

        #region (private) GetFeedState(Request, Who)

        /// <summary>
        /// The state of one file or directory - for a client that has to know
        /// it now, and not when the feed comes to it: 404 where the journal
        /// knows nothing of it.
        /// </summary>
        private Task<HTTPResponse> GetFeedState(HTTPRequest    Request,
                                                Authenticated  Who)
        {

            if (Options.Replication is not Replicator replicator)
                return Task.FromResult(Error(Request, HTTPStatusCode.NotFound, "NotFound", "This server keeps no journal for sync clients."));

            var path   = RequestPath(Request, "v1/sync/state");
            var view   = FileSystem.For(Who.Account);
            var places = view.SyncPlaces();

            foreach (var place in places.OrderByDescending(place => place.ShownAt.Depth))
            {

                if (!path.StartsWith(place.ShownAt) || path == place.ShownAt)
                    continue;

                if (replicator.Owner(place.Storage, path.RelativeTo(place.ShownAt)) is not (ReplicaRoot root, VirtualPath inside) ||
                    replicator.Log.Find(root.Name, inside) is not ReplicaEntry entry)
                    break;

                return Task.FromResult(JSONResponse(Request,
                                                    HTTPStatusCode.OK,
                                                    new JObject(
                                                        new JProperty("node",   replicator.Log.NodeId),
                                                        new JProperty("state",  StateJSON(path, entry.State))
                                                    ),
                                                    response => response.CacheControl = "no-store"));

            }

            return Task.FromResult(Error(Request, HTTPStatusCode.NotFound, "NotFound", $"The journal of this server knows nothing of '{path}'."));

        }

        #endregion

        #region (private) GetFeedServers(Request, Who)

        /// <summary>
        /// The servers that keep alike with this one: their names, URLs, and
        /// the SHA-256 of a certificate of their own, to pin it.
        /// </summary>
        private Task<HTTPResponse> GetFeedServers(HTTPRequest    Request,
                                                  Authenticated  Who)
        {

            var replicator = Options.Replication;

            return Task.FromResult(
                       JSONResponse(Request,
                                    HTTPStatusCode.OK,
                                    new JObject(
                                        new JProperty("node",     replicator?.NodeId),
                                        new JProperty("servers",  new JArray((replicator?.Peers.All ?? []).Select(peer => {
                                                                                 var json = new JObject(
                                                                                                new JProperty("name",  peer.Name),
                                                                                                new JProperty("url",   peer.Url.ToString())
                                                                                            );
                                                                                 if (peer.Certificate is String certificate)
                                                                                     json["certificate"] = certificate;
                                                                                 return json;
                                                                             })))
                                    ),
                                    response => response.CacheControl = "no-store"));

        }

        #endregion


        #region (private static) Shown(Entry, Replicator, Roots, Places, Below)

        /// <summary>
        /// An entry of the journal, as the login sees it: once for every place
        /// it sees it in - none for the configuration, for what it does not
        /// see, and for its places themselves.
        /// </summary>
        private static IEnumerable<JObject> Shown(ReplicaEntry                                                 Entry,
                                                  Replicator                                                   Replicator,
                                                  Dictionary<String, ReplicaRoot?>                             Roots,
                                                  (IStorage Storage, VirtualPath ShownAt, Access Access)[]     Places,
                                                  VirtualPath?                                                 Below)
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

                yield return StateJSON(shown, Entry.State);

            }

        }

        #endregion

        #region (internal static) StateJSON(Path, State)

        /// <summary>
        /// The state of a file or directory, as the feed shows it.
        /// </summary>
        internal static JObject StateJSON(VirtualPath   Path,
                                          ReplicaState  State)
        {

            var directory  = State.Kind == ReplicaKind.Directory;
            var modified   = new DateTimeOffset(State.Modified, TimeSpan.Zero);

            var json = new JObject(
                           new JProperty("path",     Path.ToString()),
                           new JProperty("type",     directory ? "directory" : "file"),
                           new JProperty("deleted",  State.Deleted),
                           new JProperty("version",  new JObject(State.Version.Counters.Select(counter => new JProperty(counter.Key, counter.Value))))
                       );

            if (!State.Deleted)
            {

                json["modified"] = modified.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

                if (!directory)
                {

                    json["size"]  = State.Length;
                    json["etag"]  = new FileEntry(Path, false, State.Length, modified, false, false, FileEntryKind.File).ETag;

                    if (State.Sha256 is String sha256)
                        json["sha256"] = sha256;

                }

            }

            return json;

        }

        #endregion

        #region (private static) ViewId(Places) / FeedCursor(...) / TryParseFeedCursor(...)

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

        private static String FeedCursor(String  Node,
                                         Int64   Sequence,
                                         String  View)

            => $"{Node}.{Sequence.ToString(CultureInfo.InvariantCulture)}.{View}";

        private static Boolean TryParseFeedCursor(String      Text,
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
