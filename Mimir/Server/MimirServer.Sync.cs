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

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Hermod.HTTP;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// What a sync client needs beyond the files: what changed since it last
    /// looked, and uploads that go on where a broken connection left them.
    /// </summary>
    /// <remarks>
    /// <list type="table">
    ///   <item><term>GET /api/v1/changes?since={cursor}</term><description>what changed after the cursor; without one, the cursor to start from; ?wait=30 waits up to 30 seconds for a change</description></item>
    ///   <item><term>GET /api/v1/changes/stream</term><description>the same as Server-Sent Events, from ?since or Last-Event-ID on, for as long as the client listens</description></item>
    ///   <item><term>POST /api/v1/uploads</term><description>{"path", "length", "sha256"}: an upload to be sent in pieces; If-Match, If-None-Match and If-Unmodified-Since are about the file it replaces</description></item>
    ///   <item><term>HEAD, GET /api/v1/uploads/{id}</term><description>how much of it arrived: Upload-Offset</description></item>
    ///   <item><term>PATCH /api/v1/uploads/{id}</term><description>the next piece, at Upload-Offset; with Upload-Complete: ?1 the last one, after which it becomes the file</description></item>
    ///   <item><term>DELETE /api/v1/uploads/{id}</term><description>the upload given up</description></item>
    /// </list>
    /// <para>
    /// The uploads borrow the header fields of the IETF's resumable uploads
    /// for HTTP - Upload-Offset, Upload-Length, Upload-Complete - but are
    /// created through POST /api/v1/uploads alone.
    /// </para>
    /// </remarks>
    public sealed partial class MimirServer
    {

        #region Data

        /// <summary>
        /// The longest a GET of the changes waits for one.
        /// </summary>
        private static readonly TimeSpan MaxChangesWait   = TimeSpan.FromSeconds(60);

        /// <summary>
        /// How long the stream of changes stays silent at most before it sends
        /// a comment: for proxies that give up on a quiet connection, and to
        /// find out that the client has gone.
        /// </summary>
        private static readonly TimeSpan StreamHeartbeat  = TimeSpan.FromSeconds(25);

        #endregion

        #region (private) MapSync(API)

        private void MapSync(HTTPAPI API)
        {

            API.AddHandler(HTTPPath.Root + "v1/changes",         Protected(GetChanges,     Changes: false),  HTTPMethod.GET);
            API.AddHandler(HTTPPath.Root + "v1/changes/stream",  Protected(StreamChanges,  Changes: false),  HTTPMethod.GET);

            API.AddHandler(HTTPPath.Root + "v1/uploads",         Protected(CreateUpload,   Changes: true),   HTTPMethod.POST);
            API.AddHandler(HTTPPath.Root + "v1/uploads/{id}",    Protected(UploadStatus,   Changes: false),  HTTPMethod.GET);
            API.AddHandler(HTTPPath.Root + "v1/uploads/{id}",    Protected(UploadStatus,   Changes: false),  HTTPMethod.HEAD);
            API.AddHandler(HTTPPath.Root + "v1/uploads/{id}",    Protected(AppendUpload,   Changes: true),   HTTPMethod.PATCH);
            API.AddHandler(HTTPPath.Root + "v1/uploads/{id}",    Protected(CancelUpload,   Changes: true),   HTTPMethod.DELETE);

        }

        #endregion


        #region (private) GetChanges(Request, Who)

        private async Task<HTTPResponse> GetChanges(HTTPRequest    Request,
                                                    Authenticated  Who)
        {

            var since  = Query(Request, "since");
            var view   = FileSystem.For(Who.Account);

            if (since is not null && !FileSystem.Journal.TryParse(since, out _))
                return Error(Request, HTTPStatusCode.BadRequest, "BadRequest", $"'{Printable(since)}' is no cursor: give the one the last answer had.");

            var wait   = Query(Request, "wait") is String text &&
                         Int32.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                             ? TimeSpan.FromSeconds(Math.Min(seconds, MaxChangesWait.TotalSeconds))
                             : TimeSpan.Zero;

            var page   = view.ChangesSince(since);

            #region ?wait: until something this login sees changed, or the time is up

            if (since is not null && wait > TimeSpan.Zero && page.Changes.Count == 0 && !page.Reset)
            {

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Request.CancellationToken);
                timeout.CancelAfter(wait);

                try
                {
                    while (page.Changes.Count == 0 && !page.Reset)
                    {
                        await view.WaitForChangesAsync(page.Cursor, timeout.Token).ConfigureAwait(false);
                        page = view.ChangesSince(page.Cursor);
                    }
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested && !Request.CancellationToken.IsCancellationRequested)
                {
                    // Nothing changed in time: an empty page, with the cursor.
                }

            }

            #endregion

            if (page.Reset)
                return Error(Request,
                             HTTPStatusCode.Gone,
                             "CursorExpired",
                             "The changes since that cursor are not known any more - the server was restarted, or it is too old: " +
                             "list everything again, then go on from the cursor given here.",
                             response => response.Set("Mimir-Cursor", page.Cursor));

            return JSONResponse(Request, HTTPStatusCode.OK, PageJSON(page));

        }

        #endregion

        #region (private) StreamChanges(Request, Who)

        /// <summary>
        /// The changes as Server-Sent Events: an event "changes" for every
        /// step, with the cursor after it as its id, so that a client that
        /// comes back with Last-Event-ID misses nothing; an event "reset" where
        /// the changes since its cursor are not known any more.
        /// </summary>
        private Task<HTTPResponse> StreamChanges(HTTPRequest    Request,
                                                 Authenticated  Who)
        {

            var since = Query(Request, "since") ?? Request.GetHeaderField("Last-Event-ID")?.Trim();

            if (since is { Length: 0 })
                since = null;

            if (since is not null && !FileSystem.Journal.TryParse(since, out _))
                return Task.FromResult(Error(Request, HTTPStatusCode.BadRequest, "BadRequest", $"'{Printable(since)}' is no cursor: give the one the last event had."));

            var view    = FileSystem.For(Who.Account);
            var token   = CookieToken(Request);
            var login   = Who.Account.Login;

            return Task.FromResult(new HTTPResponse.Builder(Request) {

                HTTPStatusCode  = HTTPStatusCode.OK,
                ContentType     = HTTPContentType.Text.EVENTSTREAM,
                CacheControl    = "no-store",
                X_AccelBuffering = "no",

                HTTPSSEWorker   = async (response, stream) => {

                    var cancellation = Request.CancellationToken;

                    try
                    {

                        await stream.WriteAsync($"retry: 5000\n\n").ConfigureAwait(false);

                        var cursor = since;

                        if (cursor is null)
                        {
                            cursor = view.ChangesSince(null).Cursor;
                            await Event(stream, "hello", cursor, new JObject(new JProperty("cursor", cursor))).ConfigureAwait(false);
                        }

                        while (!cancellation.IsCancellationRequested)
                        {

                            // Signed out, or the login gone: the stream ends.
                            if (FileSystem.Accounts.Find(login) is null ||
                                (Who.Session is not null && (token is null || Sessions.Find(token, FileSystem.Accounts) is null)))
                                break;

                            var page = view.ChangesSince(cursor);

                            if (page.Reset)
                            {
                                cursor = page.Cursor;
                                await Event(stream, "reset", cursor, new JObject(new JProperty("cursor", cursor))).ConfigureAwait(false);
                                continue;
                            }

                            if (page.Changes.Count > 0)
                                await Event(stream, "changes", page.Cursor, PageJSON(page)).ConfigureAwait(false);

                            cursor = page.Cursor;

                            if (page.More)
                                continue;

                            using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                            heartbeat.CancelAfter(StreamHeartbeat);

                            try
                            {
                                await view.WaitForChangesAsync(cursor, heartbeat.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
                            {
                                await stream.WriteAsync(": still here\n\n").ConfigureAwait(false);
                                await stream.FlushAsync(cancellation).ConfigureAwait(false);
                            }

                        }

                    }
                    catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
                    {
                        // The client went away, or the server stops.
                    }

                }

            }.AsImmutable);

        }

        private static async Task Event(StreamWriter  Stream,
                                        String        Name,
                                        String        Id,
                                        JObject       Data)
        {
            await Stream.WriteAsync($"event: {Name}\nid: {Id}\ndata: {Data.ToString(Formatting.None)}\n\n").ConfigureAwait(false);
            await Stream.FlushAsync().ConfigureAwait(false);
        }

        #endregion

        #region (private static) PageJSON(Page) / ChangeJSON(Change)

        /// <summary>
        /// A page of changes, as the API shows it.
        /// </summary>
        private static JObject PageJSON(ChangesPage Page)

            => new (new JProperty("cursor",   Page.Cursor),
                    new JProperty("more",     Page.More),
                    new JProperty("changes",  new JArray(Page.Changes.Select(ChangeJSON))));

        /// <summary>
        /// One change, as the API shows it.
        /// </summary>
        public static JObject ChangeJSON(FileChange Change)
        {

            var json = new JObject(
                           new JProperty("type",  Change.Kind.ToString().ToLowerInvariant()),
                           new JProperty("path",  Change.Path.ToString())
                       );

            if (Change.From is VirtualPath from)
                json["from"]   = from.ToString();

            if (Change.Entry is FileEntry entry)
                json["entry"]  = EntryJSON(entry);

            if (Change.Login is String login)
                json["login"]  = login;

            json["time"] = Change.Time.ToString("o");

            return json;

        }

        #endregion


        #region (private) CreateUpload(Request, Who)

        private async Task<HTTPResponse> CreateUpload(HTTPRequest    Request,
                                                      Authenticated  Who)
        {

            var json        = await ReadJSON(Request).ConfigureAwait(false);
            var pathText    = (json?["path"]   as JValue)?.Value as String;
            var lengthJSON  = json?["length"] as JValue;
            var sha256      = ((json?["sha256"] as JValue)?.Value as String)?.Trim().ToLowerInvariant();
            var modifiedJSON = json?["modified"] as JValue;
            var modified    = modifiedJSON?.Value switch {
                                  null              => (DateTimeOffset?) null,
                                  DateTime time     => new DateTimeOffset(DateTime.SpecifyKind(time, time.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : time.Kind)),
                                  DateTimeOffset at => at,
                                  String text when ParseModified(text) is DateTimeOffset at => at,
                                  _                 => DateTimeOffset.MinValue
                              };

            Int64? length   = lengthJSON?.Value switch {
                                  null                  => null,
                                  Int64 value when value >= 0  => value,
                                  _                     => -1
                              };

            if (pathText is null || length == -1 || (sha256 is not null && (sha256.Length != 64 || !sha256.All(Char.IsAsciiHexDigitLower))) || modified == DateTimeOffset.MinValue)
                return Error(Request, HTTPStatusCode.BadRequest, "BadRequest", "Begin an upload with {\"path\": \"/...\", \"length\": bytes or null, \"sha256\": \"64 hex digits\" or null, \"modified\": an ISO 8601 time or null}.");

            var path         = VirtualPath.Parse(pathText);
            var view         = FileSystem.For(Who.Account);
            var existing     = await TryStat(view, path, Request.CancellationToken).ConfigureAwait(false);
            var overwrite    = Request.IfNoneMatch?.Trim() != "*";
            var precondition = PreconditionOf(Request, path.ToString());

            if (!overwrite && existing is not null)
                return Error(Request, HTTPStatusCode.PreconditionFailed, "AlreadyExists", $"'{path}' exists already.");

            if (precondition?.Invoke(existing) is String why)
                return Error(Request, HTTPStatusCode.PreconditionFailed, "PreconditionFailed", why);

            if (Uploads.CountOf(Who.Account.Login) >= Options.MaxUploadsPerLogin)
                return Error(Request, HTTPStatusCode.TooManyRequests, "TooManyUploads",
                             $"'{Who.Account.Login}' has {Options.MaxUploadsPerLogin} uploads going on already: finish or give up one of them first.");

            var staged       = await view.OpenWriteAsync(path, KeepContent: false, Request.CancellationToken).ConfigureAwait(false);

            try
            {
                if (length is Int64 bytes)
                    await staged.EnsureRoomAsync(bytes, Request.CancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await staged.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            var upload       = Uploads.Add(Who.Account.Login, path, staged, length, sha256, precondition, overwrite, modified);

            Options.Logger.Log(LogLevel.Info, $"'{Who.Account.Login}' began an upload of {path}{(length is Int64 l ? $" ({l} bytes)" : "")}.");

            return JSONResponse(Request,
                                HTTPStatusCode.Created,
                                UploadJSON(upload),
                                response => {
                                    response.Set("Location", UploadLocation(upload));
                                    UploadHeaders(response, upload);
                                });

        }

        #endregion

        #region (private) UploadStatus(Request, Who)

        private Task<HTTPResponse> UploadStatus(HTTPRequest    Request,
                                                Authenticated  Who)
        {

            if (FindUpload(Request, Who) is not Upload upload)
                return Task.FromResult(NoSuchUpload(Request));

            upload.Touch();

            if (Request.HTTPMethod == HTTPMethod.HEAD)
                return Task.FromResult(NoContent(Request, response => UploadHeaders(response, upload)));

            return Task.FromResult(JSONResponse(Request, HTTPStatusCode.OK, UploadJSON(upload), response => UploadHeaders(response, upload)));

        }

        #endregion

        #region (private) AppendUpload(Request, Who)

        /// <summary>
        /// The next piece of an upload, appended where the last one ended - as
        /// much of it as arrives: a connection that breaks halfway leaves what
        /// came, and HEAD tells where to go on.
        /// </summary>
        private async Task<HTTPResponse> AppendUpload(HTTPRequest    Request,
                                                      Authenticated  Who)
        {

            if (FindUpload(Request, Who) is not Upload upload)
                return NoSuchUpload(Request);

            return await AppendTo(Request, upload, () => FinishUpload(Request, Who, upload)).ConfigureAwait(false);

        }

        /// <summary>
        /// The piece, appended to the upload - and with the last one, what
        /// makes it the file.
        /// </summary>
        private async Task<HTTPResponse> AppendTo(HTTPRequest               Request,
                                                  Upload                    upload,
                                                  Func<Task<HTTPResponse>>  Finish)
        {

            if (!Int64.TryParse(Request.GetHeaderField("Upload-Offset")?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var offset))
                return Error(Request, HTTPStatusCode.BadRequest, "BadRequest", "A piece of an upload says where it goes: Upload-Offset, as HEAD gives it.");

            var complete = Request.GetHeaderField("Upload-Complete")?.Trim() switch {
                               "?1"         => (Boolean?) true,
                               "?0" or null => false,
                               _            => null
                           };

            if (complete is null)
                return Error(Request, HTTPStatusCode.BadRequest, "BadRequest", "Upload-Complete is ?1 for the last piece, and ?0 or none for the others.");

            // One piece at a time. A client that lost its connection and comes
            // back at once may find the old piece still being read; it waits a
            // little for it to end.
            if (!await upload.Busy.WaitAsync(TimeSpan.FromSeconds(10), Request.CancellationToken).ConfigureAwait(false))
                return Error(Request, HTTPStatusCode.Conflict, "UploadBusy", "Another piece of this upload is still arriving.",
                             response => UploadHeaders(response, upload));

            try
            {

                if (upload.Done)
                    return NoSuchUpload(Request);

                if (offset != upload.Offset)
                    return Error(Request, HTTPStatusCode.Conflict, "OffsetMismatch",
                                 $"{upload.Offset} bytes of '{upload.Shown}' arrived so far, so the next piece begins there, not at {offset}.",
                                 response => UploadHeaders(response, upload));

                var contentLength = (Int64?) Request.ContentLength;

                if (upload.Length is Int64 length && offset + (contentLength ?? 0) > length)
                    return Error(Request, HTTPStatusCode.BadRequest, "BadRequest",
                                 $"'{upload.Shown}' was to have {length} bytes; this piece would make it {offset + contentLength}.",
                                 response => UploadHeaders(response, upload));

                if (contentLength is Int64 coming)
                {
                    try
                    {
                        await upload.Staged.EnsureRoomAsync(offset + coming, Request.CancellationToken).ConfigureAwait(false);
                    }
                    catch (VirtualFileSystemException e)
                    {
                        return UploadRefused(Request, upload, e);
                    }
                }

                #region The piece, appended as it arrives

                var content  = upload.Staged.Content;
                var buffer   = new Byte[81920];
                var body     = Request.HTTPBodyStream ?? Stream.Null;
                var room     = upload.Offset;

                content.Position = upload.Offset;

                try
                {

                    while (true)
                    {

                        var read = await body.ReadAsync(buffer, Request.CancellationToken).ConfigureAwait(false);

                        if (read == 0)
                            break;

                        if (upload.Length is Int64 limit && upload.Offset + read > limit)
                            throw new VirtualFileSystemException(VirtualFileSystemError.InvalidPath,
                                                                 $"'{upload.Shown}' was to have {limit} bytes; more arrived.");

                        if (upload.Offset + read > room)
                        {
                            await upload.Staged.EnsureRoomAsync(upload.Offset + read, Request.CancellationToken).ConfigureAwait(false);
                            room = upload.Offset + read + 1024 * 1024;
                        }

                        await content.WriteAsync(buffer.AsMemory(0, read), Request.CancellationToken).ConfigureAwait(false);

                        upload.Appended(buffer.AsSpan(0, read));

                    }

                }
                catch (Exception e) when (e is IOException or OperationCanceledException or VirtualFileSystemException)
                {

                    // What arrived whole stays; a write that failed halfway is
                    // cut off, so that the file and its hash agree.
                    content.SetLength(upload.Offset);
                    await upload.Staged.FlushAsync(CancellationToken.None).ConfigureAwait(false);

                    upload.Touch();

                    if (e is VirtualFileSystemException refused)
                        return refused.Error == VirtualFileSystemError.InvalidPath
                                   ? Error(Request, HTTPStatusCode.BadRequest, "BadRequest", refused.Message, response => UploadHeaders(response, upload))
                                   : UploadRefused(Request, upload, refused);

                    // Most likely nobody is there to read this any more; who
                    // is, learns where to go on.
                    return Error(Request, HTTPStatusCode.BadRequest, "Interrupted",
                                 $"The piece broke off; {upload.Offset} bytes of '{upload.Shown}' are there: go on from Upload-Offset.",
                                 response => UploadHeaders(response, upload));

                }

                await upload.Staged.FlushAsync(Request.CancellationToken).ConfigureAwait(false);
                upload.Touch();

                #endregion

                if (complete != true)
                    return NoContent(Request, response => UploadHeaders(response, upload));

                return await Finish().ConfigureAwait(false);

            }
            finally
            {
                upload.Busy.Release();
            }

        }

        #endregion

        #region (private) FinishUpload(Request, Who, Upload)

        /// <summary>
        /// The upload, complete: checked, and made the file - or, where it is
        /// not what was said, given up.
        /// </summary>
        private async Task<HTTPResponse> FinishUpload(HTTPRequest    Request,
                                                      Authenticated  Who,
                                                      Upload         Upload)
        {

            if (Upload.Length is Int64 length && Upload.Offset != length)
                return Error(Request, HTTPStatusCode.BadRequest, "BadRequest",
                             $"'{Upload.Path}' was to have {length} bytes, and has {Upload.Offset}: send the rest before Upload-Complete: ?1.",
                             response => UploadHeaders(response, Upload));

            var sha256 = Upload.Finish();

            if (Upload.Sha256 is String expected && expected != sha256)
            {

                await Uploads.Remove(Upload).ConfigureAwait(false);

                Options.Logger.Log(LogLevel.Warning, $"'{Who.Account.Login}' uploaded {Upload.Path} with another SHA-256 than it said; the upload was given up.");

                return Error(Request, HTTPStatusCode.BadRequest, VirtualFileSystemError.DigestMismatch.ToString(),
                             $"What arrived for '{Upload.Path}' has the SHA-256 {sha256}, not {expected} as was said; it was not written, and the upload is given up.");

            }

            FileEntry written;

            try
            {
                written = await Upload.Staged.CommitAsync(Upload.Overwrite, Upload.Precondition, sha256, Upload.Modified, Request.CancellationToken).ConfigureAwait(false);
            }
            catch (VirtualFileSystemException e)
            {

                // Refused for good - somebody changed the file meanwhile, it no
                // longer fits, it is locked: the upload is over, and says why.
                await Uploads.Remove(Upload).ConfigureAwait(false);

                if (e.Error == VirtualFileSystemError.AlreadyExists && !Upload.Overwrite)
                    return Error(Request, HTTPStatusCode.PreconditionFailed, "AlreadyExists", $"'{Upload.Path}' exists already.");

                throw;

            }

            await Uploads.Remove(Upload).ConfigureAwait(false);

            Options.Logger.Log(LogLevel.Info, $"'{Who.Account.Login}' uploaded {Upload.Path} in pieces ({written.Length} bytes).");

            return JSONResponse(Request,
                                HTTPStatusCode.OK,
                                WithVersion(EntryJSON(written), await SyncFeed.RecordedAsync(Options.Replication, FileSystem.For(Who.Account), Upload.Path, written.Sha256, Request.CancellationToken).ConfigureAwait(false)),
                                response => {
                                    response.ETag = written.ETag;
                                    response.Set("Upload-Offset",    Upload.Offset.ToString(CultureInfo.InvariantCulture));
                                    response.Set("Upload-Complete",  "?1");
                                    response.Set("Repr-Digest",      FileHTTP.ReprDigest(sha256));
                                });

        }

        #endregion

        #region (private) CancelUpload(Request, Who)

        private async Task<HTTPResponse> CancelUpload(HTTPRequest    Request,
                                                      Authenticated  Who)
        {

            if (FindUpload(Request, Who) is not Upload upload)
                return NoSuchUpload(Request);

            if (!await upload.Busy.WaitAsync(TimeSpan.FromSeconds(10), Request.CancellationToken).ConfigureAwait(false))
                return Error(Request, HTTPStatusCode.Conflict, "UploadBusy", "A piece of this upload is still arriving.");

            try
            {
                await Uploads.Remove(upload).ConfigureAwait(false);
            }
            finally
            {
                upload.Busy.Release();
            }

            Options.Logger.Log(LogLevel.Info, $"'{Who.Account.Login}' gave up the upload of {upload.Path}.");

            return NoContent(Request);

        }

        #endregion


        #region (private) FindUpload(Request, Who) / NoSuchUpload(Request)

        /// <summary>
        /// The upload the request names, where it is one of this login's.
        /// </summary>
        private Upload? FindUpload(HTTPRequest    Request,
                                   Authenticated  Who)

            => Uploads.Find(Uri.UnescapeDataString(Segments(Request, "v1/uploads").FirstOrDefault() ?? "")) is Upload upload &&
               upload.Drop is null &&
               upload.Login == Who.Account.Login
                   ? upload
                   : null;

        private static HTTPResponse NoSuchUpload(HTTPRequest Request)

            => Error(Request,
                     HTTPStatusCode.NotFound,
                     "NotFound",
                     "There is no such upload of yours: it was finished, given up, or left alone for too long.");

        #endregion

        #region (private) UploadRefused(Request, Upload, Exception)

        /// <summary>
        /// A piece the file system refused - to a visitor of a letter box in
        /// words that say nothing of what is behind it.
        /// </summary>
        private static HTTPResponse UploadRefused(HTTPRequest                 Request,
                                                  Upload                      Upload,
                                                  VirtualFileSystemException  Exception)

            => Upload.Drop is null
                   ? FileSystemError(Request, Exception, response => UploadHeaders(response, Upload))
                   : DropError      (Request, Exception, response => UploadHeaders(response, Upload));

        #endregion

        #region (private static) UploadLocation(Upload) / UploadJSON(Upload) / UploadHeaders(Response, Upload)

        private static String UploadLocation(Upload Upload)

            => $"{APIRoot}/v1/uploads/{Upload.Id}";

        private static JObject UploadJSON(Upload Upload)
        {

            var json = new JObject(
                           new JProperty("id",        Upload.Id),
                           new JProperty("location",  UploadLocation(Upload)),
                           new JProperty("path",      Upload.Path.ToString()),
                           new JProperty("offset",    Upload.Offset),
                           new JProperty("length",    Upload.Length is Int64 length ? length : null),
                           new JProperty("expires",   Upload.Expires.ToString("o"))
                       );

            if (Upload.Sha256 is String sha256)
                json["sha256"] = sha256;

            return json;

        }

        private static void UploadHeaders(HTTPResponse.Builder  Response,
                                          Upload                Upload)
        {

            Response.Set("Upload-Offset",    Upload.Offset.ToString(CultureInfo.InvariantCulture));
            Response.Set("Upload-Complete",  "?0");

            if (Upload.Length is Int64 length)
                Response.Set("Upload-Length", length.ToString(CultureInfo.InvariantCulture));

            Response.CacheControl = "no-store";

        }

        #endregion

        #region (private static) ParseModified(Text)

        /// <summary>
        /// A time of change as a sync client gives it - ISO 8601, with as many
        /// digits of the second as it has: "2026-12-14T08:00:00.1234567Z" -
        /// or null where it is none.
        /// </summary>
        internal static DateTimeOffset? ParseModified(String? Text)

            => Text is not null &&
               DateTimeOffset.TryParseExact(Text.Trim(),
                                            ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"],
                                            CultureInfo.InvariantCulture,
                                            DateTimeStyles.AssumeUniversal,
                                            out var time) &&
               time.Year is >= 1980 and <= 9999
                   ? time
                   : null;

        #endregion

        #region (private static) Query(Request, Name)

        /// <summary>
        /// The value of a query parameter, percent-decoded - without turning a
        /// '+' into a space - or null where there is none.
        /// </summary>
        private static String? Query(HTTPRequest  Request,
                                     String       Name)
        {

            var target  = Request.OriginFormTarget;
            var start   = target.IndexOf('?');

            if (start < 0)
                return null;

            foreach (var pair in target[(start + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {

                var equals = pair.IndexOf('=');

                if (Uri.UnescapeDataString(equals < 0 ? pair : pair[..equals]) == Name)
                    return equals < 0 ? "" : Uri.UnescapeDataString(pair[(equals + 1)..]);

            }

            return null;

        }

        #endregion

    }

}
