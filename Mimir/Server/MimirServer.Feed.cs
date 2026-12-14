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

            #region The parameters

            VirtualPath? below = null;

            if (Query(Request, "path") is String pathText)
            {
                if (!VirtualPath.TryParse(pathText, out var parsed, out var problem))
                    return Error(Request, HTTPStatusCode.BadRequest, "InvalidPath", problem ?? $"'{Printable(pathText)}' is no path.");
                below = parsed;
            }

            var max    = Query(Request, "max")  is String m && Int32.TryParse(m, NumberStyles.None, CultureInfo.InvariantCulture, out var most)
                             ? most
                             : SyncFeed.DefaultMax;

            var wait   = Query(Request, "wait") is String w && Int32.TryParse(w, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                             ? TimeSpan.FromSeconds(Math.Min(seconds, SyncFeed.MaxWait.TotalSeconds))
                             : TimeSpan.Zero;

            var since  = Query(Request, "since");

            if (since is not null && !SyncFeed.IsCursor(since))
                return Error(Request, HTTPStatusCode.BadRequest, "BadRequest", $"'{Printable(since)}' is no cursor: give the one the last answer had.");

            #endregion

            var page = await SyncFeed.ReadAsync(replicator, FileSystem.For(Who.Account), since, below, max, wait, Request.CancellationToken).ConfigureAwait(false);

            return JSONResponse(Request,
                                HTTPStatusCode.OK,
                                new JObject(
                                    new JProperty("node",    page.Node),
                                    new JProperty("cursor",  page.Cursor),
                                    new JProperty("reset",   page.Reset),
                                    new JProperty("more",    page.More),
                                    new JProperty("places",  new JArray(page.Places.Select(place => new JObject(
                                                                                                        new JProperty("path",      place.Path.ToString()),
                                                                                                        new JProperty("canWrite",  place.CanWrite)
                                                                                                    )))),
                                    new JProperty("states",  new JArray(page.States.Select(state => StateJSON(state.Path, state.State))))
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

            var path = RequestPath(Request, "v1/sync/state");

            if (SyncFeed.StateOf(replicator, FileSystem.For(Who.Account), path) is ReplicaState state)
                return Task.FromResult(JSONResponse(Request,
                                                    HTTPStatusCode.OK,
                                                    new JObject(
                                                        new JProperty("node",   replicator.Log.NodeId),
                                                        new JProperty("state",  StateJSON(path, state))
                                                    ),
                                                    response => response.CacheControl = "no-store"));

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
                    json["etag"]  = SyncFeed.ETagOf(Path, State);

                    if (State.Sha256 is String sha256)
                        json["sha256"] = sha256;

                }

            }

            return json;

        }

        #endregion

    }

}
