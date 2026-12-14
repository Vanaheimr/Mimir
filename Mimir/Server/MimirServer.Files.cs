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
    /// The files: what a login sees at a path, and what it may do there.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every path is the virtual file system's, as the login sees it, after
    /// the route: GET /api/v1/list/shared/photos lists /shared/photos.
    /// </para>
    /// <list type="table">
    ///   <item><term>GET /api/v1/list/{path}</term><description>the entry, and for a directory what is in it; ?hashes with the SHA-256 of every file</description></item>
    ///   <item><term>GET, HEAD /api/v1/files/{path}</term><description>a file: one byte range of it with Range, a 304 with If-None-Match; Repr-Digest where the SHA-256 is known or wanted</description></item>
    ///   <item><term>PUT /api/v1/files/{path}</term><description>upload, streamed to the disk; If-None-Match: * only where nothing is, If-Match only over that version - asked again right before the file is replaced; Repr-Digest is checked</description></item>
    ///   <item><term>DELETE /api/v1/files/{path}</term><description>a file, or a directory - with ?recursive one that is not empty; If-Match, If-Unmodified-Since</description></item>
    ///   <item><term>POST /api/v1/folders/{path}</term><description>a new directory</description></item>
    ///   <item><term>POST /api/v1/move</term><description>{"from", "to", "overwrite"}: rename or move, within one mount; If-Match, If-Unmodified-Since about "from"</description></item>
    /// </list>
    /// <para>
    /// The path is read from the request-target as it was sent, and each
    /// segment percent-decoded on its own: Hermod's URL parameters are decoded
    /// as form data, which turns a '+' into a space, and an encoded '/' must
    /// stay inside its name, where VirtualPath refuses it.
    /// </para>
    /// </remarks>
    public sealed partial class MimirServer
    {

        #region (private) MapFiles(API)

        private void MapFiles(HTTPAPI API)
        {

            foreach (var route in new[] { "v1/files", "v1/files/{path..}" })
            {
                API.AddHandler(HTTPPath.Root + route,  Protected(Download, Changes: false),  HTTPMethod.GET);
                API.AddHandler(HTTPPath.Root + route,  Protected(Download, Changes: false),  HTTPMethod.HEAD);
                API.AddHandler(HTTPPath.Root + route,  Protected(Upload,   Changes: true),   HTTPMethod.PUT);
                API.AddHandler(HTTPPath.Root + route,  Protected(Delete,   Changes: true),   HTTPMethod.DELETE);
            }

            foreach (var route in new[] { "v1/list", "v1/list/{path..}" })
                API.AddHandler(HTTPPath.Root + route,  Protected(List,     Changes: false),  HTTPMethod.GET);

            API.AddHandler(HTTPPath.Root + "v1/folders/{path..}",  Protected(CreateFolder, Changes: true),  HTTPMethod.POST);
            API.AddHandler(HTTPPath.Root + "v1/move",              Protected(Move,         Changes: true),  HTTPMethod.POST);

        }

        #endregion


        #region (private) List(Request, Who)

        private async Task<HTTPResponse> List(HTTPRequest    Request,
                                              Authenticated  Who)
        {

            var path   = RequestPath(Request, "v1/list");
            var view   = FileSystem.For(Who.Account);
            var entry  = await view.StatAsync(path, Request.CancellationToken).ConfigureAwait(false);

            var json   = new JObject(
                             new JProperty("path",   path.ToString()),
                             new JProperty("entry",  EntryJSON(entry))
                         );

            if (entry.IsDirectory)
            {

                IEnumerable<FileEntry> entries = await view.ListAsync(path, Request.CancellationToken).ConfigureAwait(false);

                // ?hashes: the SHA-256 of every file, read now where it is not
                // known yet - what a sync client asks for once, to find out
                // which of its files are there already.
                if (Flag(Request, "hashes"))
                {

                    var hashed = new List<FileEntry>();

                    foreach (var child in entries)
                        hashed.Add(child.IsDirectory || child.Sha256 is not null
                                       ? child
                                       : child with { Sha256 = await TryHash(view, child.Path, Request.CancellationToken).ConfigureAwait(false) });

                    entries = hashed;

                }

                json["entries"] = new JArray(entries.Select(EntryJSON));

            }

            else if (Flag(Request, "hashes") && entry.Sha256 is null)
                json["entry"] = EntryJSON(entry with { Sha256 = await TryHash(view, path, Request.CancellationToken).ConfigureAwait(false) });

            return JSONResponse(Request, HTTPStatusCode.OK, json);

        }

        #endregion

        #region (private) Download(Request, Who)

        private async Task<HTTPResponse> Download(HTTPRequest    Request,
                                                  Authenticated  Who)
        {

            var path   = RequestPath(Request, "v1/files");
            var view   = FileSystem.For(Who.Account);
            var entry  = await view.StatAsync(path, Request.CancellationToken).ConfigureAwait(false);

            if (entry.IsDirectory)
                throw new VirtualFileSystemException(VirtualFileSystemError.IsADirectory,
                                                     $"'{path}' is a directory: GET {APIRoot}/v1/list{path} lists it.");

            return await SendFile(Request, view, path, entry, path.ToString()).ConfigureAwait(false);

        }

        #endregion

        #region (private) SendFile(Request, View, Path, Entry, Shown)

        /// <summary>
        /// A file, as GET and HEAD answer with it: its validators, the
        /// preconditions, one byte range, and a sandbox around it.
        /// </summary>
        /// <param name="Request">The request.</param>
        /// <param name="View">The view it is read through.</param>
        /// <param name="Path">Where it is in that view.</param>
        /// <param name="Entry">What it is - a file.</param>
        /// <param name="Shown">Its path as the one who asked sees it, for the messages.</param>
        private async Task<HTTPResponse> SendFile(HTTPRequest     Request,
                                                  FileSystemView  View,
                                                  VirtualPath     Path,
                                                  FileEntry       Entry,
                                                  String          Shown)
        {

            var view      = View;
            var path      = Shown;
            var entry     = Entry;
            var etag      = entry.ETag!;
            var modified  = FileHTTP.Seconds(entry.LastModified);
            var length    = entry.Length;

            // RFC 9530: the SHA-256 of the whole file - also for a range of it -
            // where it is known, or where the client asks for it.
            var sha256    = entry.Sha256 ??
                            (FileHTTP.WantsSha256(Request.GetHeaderField("Want-Repr-Digest"))
                                 ? await view.HashAsync(Path, Request.CancellationToken).ConfigureAwait(false)
                                 : null);

            void validators(HTTPResponse.Builder Response)
            {
                Response.ETag          = etag;
                Response.LastModified  = modified;
                Response.CacheControl  = "private, no-cache";
                Response.AcceptRanges  = "bytes";
                if (sha256 is not null)
                    Response.Set("Repr-Digest", FileHTTP.ReprDigest(sha256));
            }

            #region Preconditions, in the order of RFC 9110, Section 13.2.2

            if (Request.IfMatch is String ifMatch)
            {
                if (!FileHTTP.Matches(ifMatch, etag, Weak: false))
                    return Error(Request, HTTPStatusCode.PreconditionFailed, "PreconditionFailed", $"'{path}' is not the version If-Match names.", validators);
            }
            else if (FileHTTP.ParseDate(Request.IfUnmodifiedSince) is DateTimeOffset unmodifiedSince && modified > unmodifiedSince)
                return Error(Request, HTTPStatusCode.PreconditionFailed, "PreconditionFailed", $"'{path}' changed since {unmodifiedSince:r}.", validators);

            if (Request.IfNoneMatch is String ifNoneMatch)
            {
                if (FileHTTP.Matches(ifNoneMatch, etag, Weak: true))
                    return NotModified(Request, validators);
            }
            else if (FileHTTP.ParseDate(Request.IfModifiedSince) is DateTimeOffset modifiedSince && modified <= modifiedSince)
                return NotModified(Request, validators);

            #endregion

            #region One byte range, where one is asked for and If-Range lets it

            var start    = 0L;
            var count    = length;
            var partial  = false;

            if (Request.HTTPMethod == HTTPMethod.GET &&
                Request.Range is String range &&
                IfRangeAllows(Request.IfRange, etag, modified))
            {

                if (FileHTTP.TryParseRange(range, length, out var from, out var bytes, out var unsatisfiable))
                {
                    start    = from;
                    count    = bytes;
                    partial  = true;
                }

                else if (unsatisfiable)
                    return Error(Request,
                                 HTTPStatusCode.RequestedRangeNotSatisfiable,
                                 "RangeNotSatisfiable",
                                 $"'{path}' has {length} bytes.",
                                 response => {
                                     validators(response);
                                     response.ContentRange = $"bytes */{length}";
                                 });

            }

            #endregion

            var (type, inline) = FileHTTP.MediaTypeOf(entry.Name);

            var response = new HTTPResponse.Builder(Request) {
                               HTTPStatusCode      = partial ? HTTPStatusCode.PartialContent : HTTPStatusCode.OK,
                               ContentType         = type,
                               ContentLength       = (UInt64) count,
                               ContentDisposition  = inline && !Flag(Request, "download")
                                                         ? HTTPContentDisposition.Inline    (entry.Name)
                                                         : HTTPContentDisposition.Attachment(entry.Name)
                           };

            validators(response);

            if (partial)
                response.ContentRange = $"bytes {start}-{start + count - 1}/{length}";

            // Somebody's file on this server's origin: shown, if at all, in a
            // sandbox without scripts, and never sniffed into something else.
            response.Set("Content-Security-Policy",       "sandbox; default-src 'none'; img-src 'self'; media-src 'self'; style-src 'unsafe-inline'");
            response.Set("X-Content-Type-Options",        "nosniff");
            response.Set("Referrer-Policy",               "no-referrer");
            response.Set("Cross-Origin-Resource-Policy",  "same-origin");

            if (Request.HTTPMethod == HTTPMethod.GET && count > 0)
                response.ContentStream = await SliceStream.Open(await view.OpenReadAsync(Path, Request.CancellationToken).ConfigureAwait(false),
                                                                start,
                                                                count,
                                                                Request.CancellationToken).ConfigureAwait(false);

            return response.AsImmutable;

        }

        #endregion

        #region (private) Upload(Request, Who)

        /// <summary>
        /// A file, from the request's content, streamed to the disk as it
        /// arrives - into a file of its own beside it, which replaces the old
        /// one only once it is complete.
        /// </summary>
        private async Task<HTTPResponse> Upload(HTTPRequest    Request,
                                                Authenticated  Who)
        {

            var path       = RequestPath(Request, "v1/files");
            var view       = FileSystem.For(Who.Account);
            var existing   = await TryStat(view, path, Request.CancellationToken).ConfigureAwait(false);
            var overwrite  = true;

            #region Preconditions, in the order of RFC 9110, Section 13.2.2

            if (Request.IfMatch is String ifMatch)
            {
                if (existing?.ETag is not String version || !FileHTTP.Matches(ifMatch, version, Weak: false))
                    return Error(Request, HTTPStatusCode.PreconditionFailed, "PreconditionFailed", $"'{path}' is not the version If-Match names.");
            }

            // Without a file there is no modification date, and the field is
            // ignored (Section 13.1.4); so it is for a directory, which a PUT
            // does not replace anyway.
            else if (existing is { IsDirectory: false } &&
                     FileHTTP.ParseDate(Request.IfUnmodifiedSince) is DateTimeOffset unmodifiedSince &&
                     FileHTTP.Seconds(existing.LastModified) > unmodifiedSince)
                return Error(Request, HTTPStatusCode.PreconditionFailed, "PreconditionFailed", $"'{path}' changed since {unmodifiedSince:r}.");

            if (Request.IfNoneMatch is String ifNoneMatch)
            {

                if (ifNoneMatch.Trim() == "*")
                {

                    if (existing is not null)
                        return Error(Request, HTTPStatusCode.PreconditionFailed, "AlreadyExists", $"'{path}' exists already.");

                    overwrite = false;

                }

                else if (existing?.ETag is String current && FileHTTP.Matches(ifNoneMatch, current, Weak: true))
                    return Error(Request, HTTPStatusCode.PreconditionFailed, "PreconditionFailed", $"'{path}' is the version If-None-Match names.");

            }

            #endregion

            if (!FileHTTP.TryParseReprDigest(Request.GetHeaderField("Repr-Digest"), out var sha256))
                return Error(Request, HTTPStatusCode.BadRequest, "BadRequest", "Repr-Digest is sha-256=:...: with the 32 bytes of the SHA-256 in Base64 (RFC 9530).");

            var modifiedText = Request.GetHeaderField("Mimir-Modified");
            var modified     = ParseModified(modifiedText);

            if (modifiedText is not null && modified is null)
                return Error(Request, HTTPStatusCode.BadRequest, "BadRequest", "Mimir-Modified is the time of the last change the file is to have, in ISO 8601: 2026-12-14T08:00:00.1234567Z.");

            FileEntry written;

            try
            {
                // The preconditions once more, right before the file is
                // replaced: an upload takes long, and somebody else may have
                // changed the file meanwhile.
                written = await view.WriteAsync(path,
                                                Request.HTTPBodyStream ?? Stream.Null,
                                                new WriteConditions {
                                                    Overwrite     = overwrite,
                                                    Precondition  = PreconditionOf(Request, path.ToString()),
                                                    Length        = (Int64?) Request.ContentLength,
                                                    Sha256        = sha256,
                                                    LastModified  = modified
                                                },
                                                Request.CancellationToken).ConfigureAwait(false);
            }
            catch (VirtualFileSystemException e) when (e.Error == VirtualFileSystemError.AlreadyExists && !overwrite)
            {
                return Error(Request, HTTPStatusCode.PreconditionFailed, "AlreadyExists", $"'{path}' exists already.");
            }

            Options.Logger.Log(LogLevel.Info, $"'{Who.Account.Login}' {(existing is null ? "uploaded" : "replaced")} {path} ({written.Length} bytes).");

            return JSONResponse(Request,
                                existing is null ? HTTPStatusCode.Created : HTTPStatusCode.OK,
                                WithVersion(EntryJSON(written), await SyncFeed.RecordedAsync(Options.Replication, view, path, written.Sha256, Request.CancellationToken).ConfigureAwait(false)),
                                response => {
                                    response.ETag = written.ETag;
                                    if (written.Sha256 is String hash)
                                        response.Set("Repr-Digest", FileHTTP.ReprDigest(hash));
                                });

        }

        #endregion

        #region (private) Delete(Request, Who)

        private async Task<HTTPResponse> Delete(HTTPRequest    Request,
                                                Authenticated  Who)
        {

            var path       = RequestPath(Request, "v1/files");
            var recursive  = Flag(Request, "recursive");

            // If-Match: a sync client removes the version it knew, and not the
            // one somebody else put there since.
            await FileSystem.For(Who.Account).DeleteAsync(path, recursive, PreconditionOf(Request, path.ToString()), Request.CancellationToken).ConfigureAwait(false);

            Options.Logger.Log(LogLevel.Info, $"'{Who.Account.Login}' removed {path}{(recursive ? " and everything in it" : "")}.");

            return NoContent(Request);

        }

        #endregion

        #region (private) CreateFolder(Request, Who)

        private async Task<HTTPResponse> CreateFolder(HTTPRequest    Request,
                                                      Authenticated  Who)
        {

            var path   = RequestPath(Request, "v1/folders");
            var entry  = await FileSystem.For(Who.Account).CreateDirectoryAsync(path, Request.CancellationToken).ConfigureAwait(false);

            Options.Logger.Log(LogLevel.Info, $"'{Who.Account.Login}' made the directory {path}.");

            return JSONResponse(Request, HTTPStatusCode.Created, EntryJSON(entry));

        }

        #endregion

        #region (private) Move(Request, Who)

        private async Task<HTTPResponse> Move(HTTPRequest    Request,
                                              Authenticated  Who)
        {

            var json       = await ReadJSON(Request).ConfigureAwait(false);
            var fromText   = (json?["from"]      as JValue)?.Value as String;
            var toText     = (json?["to"]        as JValue)?.Value as String;
            var overwrite  = (json?["overwrite"] as JValue)?.Value is true;

            if (fromText is null || toText is null)
                return Error(Request, HTTPStatusCode.BadRequest, "BadRequest", "Move with {\"from\": \"/...\", \"to\": \"/...\", \"overwrite\": false}.");

            var from   = VirtualPath.Parse(fromText);
            var to     = VirtualPath.Parse(toText);

            // If-Match and If-Unmodified-Since are about what is moved.
            var view   = FileSystem.For(Who.Account);
            var entry  = await view.MoveAsync(from, to, overwrite, PreconditionOf(Request, from.ToString()), Request.CancellationToken).ConfigureAwait(false);

            Options.Logger.Log(LogLevel.Info, $"'{Who.Account.Login}' moved {from} to {to}.");

            // With the version the replication gave it at its new path, as an upload.
            return JSONResponse(Request, HTTPStatusCode.OK, WithVersion(EntryJSON(entry), await SyncFeed.RecordedAsync(Options.Replication, view, to, entry.Sha256, Request.CancellationToken).ConfigureAwait(false)));

        }

        #endregion


        #region (private static) RequestPath(Request, Route)

        /// <summary>
        /// The virtual path after the route in the request-target, each segment
        /// percent-decoded on its own and checked as a name.
        /// </summary>
        private static VirtualPath RequestPath(HTTPRequest  Request,
                                               String       Route)
        {

            var target  = Request.OriginFormTarget;
            var end     = target.IndexOfAny([ '?', '#' ]);

            if (end >= 0)
                target = target[..end];

            var prefix  = $"{APIRoot}/{Route}";

            if (!target.StartsWith(prefix, StringComparison.Ordinal) ||
                (target.Length > prefix.Length && target[prefix.Length] != '/'))
                throw new VirtualFileSystemException(VirtualFileSystemError.InvalidPath, $"'{target}' is not below {prefix}.");

            var path = VirtualPath.Root;

            foreach (var segment in target[prefix.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries))
                path = path.Combine(Uri.UnescapeDataString(segment));

            return path;

        }

        #endregion

        #region (private static) Flag(Request, Name)

        /// <summary>
        /// Whether the query names the flag: "?recursive", "?recursive=true" or
        /// "?recursive=1".
        /// </summary>
        private static Boolean Flag(HTTPRequest  Request,
                                    String       Name)
        {

            var target  = Request.OriginFormTarget;
            var start   = target.IndexOf('?');

            if (start < 0)
                return false;

            foreach (var pair in target[(start + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {

                var equals  = pair.IndexOf('=');
                var key     = Uri.UnescapeDataString(equals < 0 ? pair : pair[..equals]);
                var value   = equals < 0 ? "true" : Uri.UnescapeDataString(pair[(equals + 1)..]).ToLowerInvariant();

                if (key == Name)
                    return value is "" or "true" or "1" or "yes";

            }

            return false;

        }

        #endregion

        #region (private static) IfRangeAllows(IfRange, ETag, Modified)

        /// <summary>
        /// Whether If-Range lets the range through: only on the current entity
        /// tag, compared strongly, or the exact date (Section 13.1.5).
        /// </summary>
        private static Boolean IfRangeAllows(String?         IfRange,
                                             String          ETag,
                                             DateTimeOffset  Modified)
        {

            if (IfRange is null)
                return true;

            var text = IfRange.Trim();

            if (text.StartsWith('"') || text.StartsWith("W/", StringComparison.Ordinal))
                return text == ETag;

            return FileHTTP.ParseDate(text) == Modified;

        }

        #endregion

        #region (private static) TryStat(View, Path, CancellationToken)

        private static async Task<FileEntry?> TryStat(FileSystemView     View,
                                                      VirtualPath        Path,
                                                      CancellationToken  CancellationToken)
        {
            try
            {
                return await View.StatAsync(Path, CancellationToken).ConfigureAwait(false);
            }
            catch (VirtualFileSystemException e) when (e.Error == VirtualFileSystemError.NotFound)
            {
                return null;
            }
        }

        #endregion

        #region (private static) TryHash(View, Path, CancellationToken)

        /// <summary>
        /// The SHA-256 of a file in a listing - null for one that went away
        /// while the others were hashed.
        /// </summary>
        private static async Task<String?> TryHash(FileSystemView     View,
                                                   VirtualPath        Path,
                                                   CancellationToken  CancellationToken)
        {
            try
            {
                return await View.HashAsync(Path, CancellationToken).ConfigureAwait(false);
            }
            catch (VirtualFileSystemException e) when (e.Error is VirtualFileSystemError.NotFound or VirtualFileSystemError.IsADirectory)
            {
                return null;
            }
        }

        #endregion

        #region (private static) NotModified(Request, Validators)

        private static HTTPResponse NotModified(HTTPRequest                   Request,
                                                Action<HTTPResponse.Builder>  Validators)
        {

            var response = new HTTPResponse.Builder(Request) {
                               HTTPStatusCode = HTTPStatusCode.NotModified
                           };

            Validators(response);

            return response.AsImmutable;

        }

        #endregion

        #region (static) WithVersion(EntryJSON, Recorded)

        /// <summary>
        /// The entry of what was just uploaded or moved, with the version the
        /// replication gave it - where it did so in time.
        /// </summary>
        private static JObject WithVersion(JObject        EntryJSON,
                                           ReplicaState?  Recorded)
        {

            if (Recorded is not null)
                EntryJSON["version"] = new JObject(Recorded.Version.Counters.Select(counter => new JProperty(counter.Key, counter.Value)));

            return EntryJSON;

        }

        #endregion

        #region (static) EntryJSON(Entry)

        /// <summary>
        /// An entry as the API shows it.
        /// </summary>
        public static JObject EntryJSON(FileEntry Entry)
        {

            var json = new JObject(
                           new JProperty("name",       Entry.Name),
                           new JProperty("path",       Entry.Path.ToString()),
                           new JProperty("type",       Entry.Kind.ToString().ToLowerInvariant()),
                           new JProperty("modified",   Entry.LastModified.ToString("o")),
                           new JProperty("canWrite",   Entry.CanWrite),
                           new JProperty("canRemove",  Entry.CanRemove)
                       );

            if (!Entry.IsDirectory)
            {

                json["size"]  = Entry.Length;
                json["etag"]  = Entry.ETag;

                if (Entry.Sha256 is String sha256)
                    json["sha256"] = sha256;

            }

            return json;

        }

        #endregion

        #region (private static) PreconditionOf(Request, Shown)

        /// <summary>
        /// What the request's If-Match, If-Unmodified-Since and If-None-Match
        /// ask of the file it changes, in the order of RFC 9110, Section
        /// 13.2.2 - as a precondition the virtual file system asks right before
        /// the change, with nobody else changing the file in between. Null for
        /// a request that asks nothing. "If-None-Match: *" is the caller's: it
        /// is "do not overwrite", which the change itself makes sure of.
        /// </summary>
        /// <param name="Request">The request.</param>
        /// <param name="Shown">The path as the client sees it, for the messages.</param>
        private static Precondition? PreconditionOf(HTTPRequest  Request,
                                                    String       Shown)
        {

            var ifMatch          = Request.IfMatch?.Trim();
            var unmodifiedSince  = ifMatch is null ? FileHTTP.ParseDate(Request.IfUnmodifiedSince) : null;
            var ifNoneMatch      = Request.IfNoneMatch?.Trim();

            if (ifNoneMatch == "*")
                ifNoneMatch = null;

            if (ifMatch is null && unmodifiedSince is null && ifNoneMatch is null)
                return null;

            return current => {

                if (ifMatch is not null)
                {

                    var matches = ifMatch == "*"
                                      ? current is not null
                                      : current?.ETag is String version && FileHTTP.Matches(ifMatch, version, Weak: false);

                    if (!matches)
                        return $"'{Shown}' is not the version If-Match names.";

                }

                // Without a file there is no modification date, and the field
                // is ignored (Section 13.1.4); so it is for a directory.
                else if (current is { IsDirectory: false } &&
                         unmodifiedSince is DateTimeOffset since &&
                         FileHTTP.Seconds(current.LastModified) > since)
                    return $"'{Shown}' changed since {since:r}.";

                if (ifNoneMatch is not null &&
                    current?.ETag is String now &&
                    FileHTTP.Matches(ifNoneMatch, now, Weak: true))
                    return $"'{Shown}' is the version If-None-Match names.";

                return null;

            };

        }

        #endregion

    }

}
