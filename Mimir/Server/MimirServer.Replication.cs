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
using System.Globalization;

using org.GraphDefined.Vanaheimr.Hermod.HTTP;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    public sealed partial class MimirServer
    {

        #region Data

        private static readonly TimeSpan MaxReplicationWait = TimeSpan.FromSeconds(60);

        #endregion

        #region (private) MapReplication(API)

        /// <summary>
        /// What the peers ask for: the changes, and the content of files. Only
        /// for a peer with its secret - never for a login.
        /// </summary>
        private void MapReplication(HTTPAPI API)
        {

            API.AddHandler(HTTPPath.Root + "v1/replication/log",               ForPeers(GetReplicationLog),      HTTPMethod.GET);
            API.AddHandler(HTTPPath.Root + "v1/replication/content/{sha256}",  ForPeers(GetReplicationContent),  HTTPMethod.GET);

        }

        #endregion

        #region (private) ForPeers(Handler)

        private HTTPDelegate ForPeers(Func<HTTPRequest, Replicator, ReplicationPeer, Task<HTTPResponse>> Handler)

            => async request => {

                   if (Options.Replication is not Replicator replicator || replicator.Peers.All.Count == 0)
                       return Error(request, HTTPStatusCode.NotFound, "NotFound", "This server replicates with nobody.");

                   var address = RemoteAddress(request);

                   if (throttle.IsBlocked(address, out var retryAfter))
                       return TooManyAttempts(request, retryAfter);

                   if (replicator.Peers.Authenticate((request.Authorization as HTTPBearerAuthentication)?.Token) is not ReplicationPeer peer)
                   {

                       throttle.Failed(address);
                       Options.Logger.Log(LogLevel.Warning, $"Replication: a request from {address} without the secret of a peer.");

                       return Error(request,
                                    HTTPStatusCode.Unauthorized,
                                    "Unauthorized",
                                    "Only for the peers of this server, with their secret: Authorization: Bearer ...",
                                    response => response.Set("WWW-Authenticate", "Bearer realm=\"Mimir replication\""));

                   }

                   try
                   {
                       return await Handler(request, replicator, peer).ConfigureAwait(false);
                   }
                   catch (VirtualFileSystemException e)
                   {
                       return FileSystemError(request, e);
                   }

               };

        #endregion

        #region (private) GetReplicationLog(Request, Replicator, Peer)

        /// <summary>
        /// The state of everything that changed after ?since=, oldest first, at
        /// most ?max= of it - with ?wait=, once there is something, or the time
        /// is up.
        /// </summary>
        private async Task<HTTPResponse> GetReplicationLog(HTTPRequest      Request,
                                                           Replicator       Replicator,
                                                           ReplicationPeer  Peer)
        {

            var since  = Query(Request, "since") is String s && Int64.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var after) ? after : 0;
            var max    = Query(Request, "max")   is String m && Int32.TryParse(m, NumberStyles.None, CultureInfo.InvariantCulture, out var most)  ? Math.Clamp(most, 1, 5000) : 500;
            var wait   = Query(Request, "wait")  is String w && Int32.TryParse(w, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                             ? TimeSpan.FromSeconds(Math.Min(seconds, MaxReplicationWait.TotalSeconds))
                             : TimeSpan.Zero;

            Replicator.Acknowledge(Peer, since);

            if (wait > TimeSpan.Zero && Replicator.Log.Last <= since)
            {

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Request.CancellationToken);
                timeout.CancelAfter(wait);

                try
                {
                    await Replicator.Log.WaitAsync(since, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested && !Request.CancellationToken.IsCancellationRequested)
                {
                    // Nothing changed in time: no changes.
                }

            }

            var last     = Replicator.Log.Last;
            var entries  = Replicator.Log.Since(since, max, out var more);

            using var buffer = new MemoryStream();

            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JsonFile.Options.Encoder }))
            {

                writer.WriteStartObject();
                writer.WriteString ("node",  Replicator.NodeId);
                writer.WriteNumber ("last",  last);
                writer.WriteBoolean("more",  more);

                writer.WriteStartArray("entries");
                foreach (var entry in entries)
                    ReplicationLog.Write(writer, entry);
                writer.WriteEndArray();

                writer.WriteEndObject();

            }

            return new HTTPResponse.Builder(Request) {
                       HTTPStatusCode  = HTTPStatusCode.OK,
                       ContentType     = HTTPContentType.Application.JSON_UTF8,
                       Content         = buffer.ToArray(),
                       CacheControl    = "no-store"
                   }.WithCommonSecurityHeaders().AsImmutable;

        }

        #endregion

        #region (private) GetReplicationContent(Request, Replicator, Peer)

        /// <summary>
        /// The bytes of a file with the given SHA-256.
        /// </summary>
        private async Task<HTTPResponse> GetReplicationContent(HTTPRequest      Request,
                                                               Replicator       Replicator,
                                                               ReplicationPeer  Peer)
        {

            var sha256 = Segments(Request, "v1/replication/content").FirstOrDefault() ?? "";

            if (sha256.Length != 64 || !sha256.All(Char.IsAsciiHexDigitLower))
                return Error(Request, HTTPStatusCode.BadRequest, "BadRequest", "A SHA-256 is 64 hex digits, in lower case.");

            if (await Replicator.OpenContentAsync(sha256, Request.CancellationToken).ConfigureAwait(false) is not (Stream content, Int64 length))
                return Error(Request, HTTPStatusCode.NotFound, "NotFound", $"There is no file with the SHA-256 {sha256} here: it changed again.");

            return new HTTPResponse.Builder(Request) {
                       HTTPStatusCode  = HTTPStatusCode.OK,
                       ContentType     = HTTPContentType.Application.OCTETSTREAM,
                       ContentLength   = (UInt64) length,
                       ContentStream   = content,
                       CacheControl    = "no-store"
                   }.WithCommonSecurityHeaders().AsImmutable;

        }

        #endregion

    }

}
