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

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Hermod.HTTP;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// The trash and the old versions of files.
    /// </summary>
    /// <remarks>
    /// <list type="table">
    ///   <item><term>GET /api/v1/versions/{path}</term><description>the old versions of a file, the newest first - also of one that was removed</description></item>
    ///   <item><term>GET /api/v1/versions/{path}?id={id}</term><description>the content of one of them</description></item>
    ///   <item><term>POST /api/v1/versions/{path}</term><description>{"restore": "{id}"}: the file with the content of that one; what it is now becomes an old version</description></item>
    ///   <item><term>GET /api/v1/trash/{path}</term><description>what was removed below the path, the newest first</description></item>
    ///   <item><term>POST /api/v1/trash/{path}</term><description>{"restore": "{id}"}: it is back - beside what is there by now, where something is</description></item>
    ///   <item><term>DELETE /api/v1/trash/{path}?id={id}</term><description>it is gone for good; with ?all instead, everything below the path is</description></item>
    /// </list>
    /// </remarks>
    public sealed partial class MimirServer
    {

        #region (private) MapVersions(API)

        private void MapVersions(HTTPAPI API)
        {

            API.AddHandler(HTTPPath.Root + "v1/versions/{path..}",  Protected(GetVersions,     Changes: false),  HTTPMethod.GET);
            API.AddHandler(HTTPPath.Root + "v1/versions/{path..}",  Protected(RestoreVersion,  Changes: true),   HTTPMethod.POST);

            foreach (var route in new[] { "v1/trash", "v1/trash/{path..}" })
            {
                API.AddHandler(HTTPPath.Root + route,  Protected(GetTrash,      Changes: false),  HTTPMethod.GET);
                API.AddHandler(HTTPPath.Root + route,  Protected(RestoreTrash,  Changes: true),   HTTPMethod.POST);
                API.AddHandler(HTTPPath.Root + route,  Protected(PurgeTrash,    Changes: true),   HTTPMethod.DELETE);
            }

        }

        #endregion


        #region (private) GetVersions(Request, Who)

        private async Task<HTTPResponse> GetVersions(HTTPRequest    Request,
                                                     Authenticated  Who)
        {

            var path  = RequestPath(Request, "v1/versions");
            var view  = FileSystem.For(Who.Account);

            #region One of them: its content, never shown as a page of this server

            if (Query(Request, "id") is String id)
            {

                var (entry, content) = await view.OpenVersionAsync(path, id, Request.CancellationToken).ConfigureAwait(false);

                var response = new HTTPResponse.Builder(Request) {
                                   HTTPStatusCode      = HTTPStatusCode.OK,
                                   ContentType         = FileHTTP.MediaTypeOf(path.Name).Type,
                                   ContentLength       = (UInt64) entry.Item.Length,
                                   ContentDisposition  = HTTPContentDisposition.Attachment(path.Name),
                                   LastModified        = FileHTTP.Seconds(entry.Item.Modified),
                                   CacheControl        = "private, no-cache"
                               };

                response.Set("Content-Security-Policy",       "sandbox; default-src 'none'");
                response.Set("X-Content-Type-Options",        "nosniff");
                response.Set("Referrer-Policy",               "no-referrer");
                response.Set("Cross-Origin-Resource-Policy",  "same-origin");

                if (entry.Item.Sha256 is String sha256)
                    response.Set("Repr-Digest", FileHTTP.ReprDigest(sha256));

                response.ContentStream = await SliceStream.Open(content, 0, entry.Item.Length, Request.CancellationToken).ConfigureAwait(false);

                return response.AsImmutable;

            }

            #endregion

            var versions = await view.VersionsAsync(path, Request.CancellationToken).ConfigureAwait(false);

            return JSONResponse(Request,
                                HTTPStatusCode.OK,
                                new JObject(
                                    new JProperty("path",      path.ToString()),
                                    new JProperty("keepDays",  FileSystem.Versions.KeepFor.TotalDays),
                                    new JProperty("versions",  new JArray(versions.Select(KeptJSON)))
                                ));

        }

        #endregion

        #region (private) RestoreVersion(Request, Who)

        private async Task<HTTPResponse> RestoreVersion(HTTPRequest    Request,
                                                        Authenticated  Who)
        {

            var path = RequestPath(Request, "v1/versions");

            if (((await ReadJSON(Request).ConfigureAwait(false))?["restore"] as JValue)?.Value is not String id)
                return Error(Request, HTTPStatusCode.BadRequest, "BadRequest", "Bring a version back with {\"restore\": \"its id\"}.");

            var view   = FileSystem.For(Who.Account);
            var entry  = await view.RestoreVersionAsync(path, id, Request.CancellationToken).ConfigureAwait(false);

            Options.Logger.Log(LogLevel.Info, $"'{Who.Account.Login}' brought the version {id} of {path} back.");

            return JSONResponse(Request, HTTPStatusCode.OK, EntryJSON(entry));

        }

        #endregion


        #region (private) GetTrash(Request, Who)

        private async Task<HTTPResponse> GetTrash(HTTPRequest    Request,
                                                  Authenticated  Who)
        {

            var path   = RequestPath(Request, "v1/trash");
            var trash  = await FileSystem.For(Who.Account).TrashAsync(path, Request.CancellationToken).ConfigureAwait(false);

            return JSONResponse(Request,
                                HTTPStatusCode.OK,
                                new JObject(
                                    new JProperty("path",      path.ToString()),
                                    new JProperty("keepDays",  FileSystem.Versions.KeepFor.TotalDays),
                                    new JProperty("entries",   new JArray(trash.Select(KeptJSON)))
                                ));

        }

        #endregion

        #region (private) RestoreTrash(Request, Who)

        private async Task<HTTPResponse> RestoreTrash(HTTPRequest    Request,
                                                      Authenticated  Who)
        {

            var path = RequestPath(Request, "v1/trash");

            if (((await ReadJSON(Request).ConfigureAwait(false))?["restore"] as JValue)?.Value is not String id)
                return Error(Request, HTTPStatusCode.BadRequest, "BadRequest", "Bring something back with {\"restore\": \"its id\"}.");

            var entry = await FileSystem.For(Who.Account).RestoreAsync(path, id, Request.CancellationToken).ConfigureAwait(false);

            Options.Logger.Log(LogLevel.Info, $"'{Who.Account.Login}' brought {entry.Path} back from the trash.");

            return JSONResponse(Request, HTTPStatusCode.OK, EntryJSON(entry));

        }

        #endregion

        #region (private) PurgeTrash(Request, Who)

        private async Task<HTTPResponse> PurgeTrash(HTTPRequest    Request,
                                                    Authenticated  Who)
        {

            var path    = RequestPath(Request, "v1/trash");
            var id      = Query(Request, "id");

            // Everything only for who says so: not for a mistyped "?Id=".
            if (String.IsNullOrEmpty(id) && !Flag(Request, "all"))
                return Error(Request, HTTPStatusCode.BadRequest, "BadRequest", "Say what is to go for good: ?id=... for one thing, ?all for everything below the path.");

            if (id is "")
                id = null;

            var purged  = await FileSystem.For(Who.Account).PurgeAsync(path, id, Request.CancellationToken).ConfigureAwait(false);

            Options.Logger.Log(LogLevel.Info, $"'{Who.Account.Login}' removed {(id is null ? $"{purged} thing(s) from below {path}" : $"{id} from below {path}")} from the trash for good.");

            return NoContent(Request);

        }

        #endregion


        #region (private static) KeptJSON(Entry)

        private static JObject KeptJSON(KeptEntry Entry)
        {

            var json = new JObject(
                           new JProperty("id",          Entry.Item.Id),
                           new JProperty("name",        Entry.Path.Name),
                           new JProperty("path",        Entry.Path.ToString()),
                           new JProperty("type",        Entry.Item.IsDirectory ? "directory" : "file"),
                           new JProperty("size",        Entry.Item.Length),
                           new JProperty("modified",    Entry.Item.Modified.ToUniversalTime().ToString("o")),
                           new JProperty("until",       Entry.Item.At.      ToUniversalTime().ToString("o")),
                           new JProperty("by",          Entry.Item.By),
                           new JProperty("reason",      Entry.Item.Reason.ToString().ToLowerInvariant()),
                           new JProperty("canRestore",  Entry.CanRestore)
                       );

            if (Entry.Item.Sha256 is String sha256)
                json["sha256"] = sha256;

            return json;

        }

        #endregion

    }

}
