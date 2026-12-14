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

using System.Net;
using System.Text;
using System.Text.Json;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir.SyncClient
{

    #region Records

    /// <summary>
    /// The state of a file or directory, as the feed of a server gives it.
    /// </summary>
    /// <param name="Path">Where it is, as the login sees it: "/home/notes.txt".</param>
    /// <param name="IsDirectory">Whether it is a directory.</param>
    /// <param name="Deleted">Whether it was removed: the state is its tombstone.</param>
    /// <param name="Size">Its length in bytes.</param>
    /// <param name="Modified">The time of its last change.</param>
    /// <param name="Sha256">The SHA-256 of a file's content.</param>
    /// <param name="ETag">The ETag of a file, for If-Match.</param>
    /// <param name="Version">Its version.</param>
    public sealed record RemoteState(String           Path,
                                     Boolean          IsDirectory,
                                     Boolean          Deleted,
                                     Int64            Size,
                                     DateTimeOffset?  Modified,
                                     String?          Sha256,
                                     String?          ETag,
                                     SyncVersion      Version);

    /// <summary>
    /// A place where the login sees files: its private directory, a mount.
    /// </summary>
    public sealed record RemotePlace(String   Path,
                                     Boolean  CanWrite);

    /// <summary>
    /// A page of the feed.
    /// </summary>
    /// <param name="Server">The server that gave it.</param>
    /// <param name="Node">That server's id.</param>
    /// <param name="Cursor">Where to go on from, on that server.</param>
    /// <param name="Reset">Whether it begins anew, with the state of everything - the cursor was none, of another server, or of another view.</param>
    /// <param name="More">Whether there is more right away.</param>
    /// <param name="Places">Where the login sees files, and where it may write.</param>
    /// <param name="States">What changed.</param>
    public sealed record FeedPage(SyncServer                  Server,
                                  String                      Node,
                                  String                      Cursor,
                                  Boolean                     Reset,
                                  Boolean                     More,
                                  IReadOnlyList<RemotePlace>  Places,
                                  IReadOnlyList<RemoteState>  States);

    /// <summary>
    /// A file or directory as it is on the server now.
    /// </summary>
    public sealed record RemoteEntry(String          Path,
                                     Boolean         IsDirectory,
                                     Int64           Size,
                                     DateTimeOffset  Modified,
                                     String?         ETag,
                                     String?         Sha256);

    /// <summary>
    /// A file that came down.
    /// </summary>
    /// <param name="Server">From where.</param>
    /// <param name="Length">How many bytes.</param>
    /// <param name="Sha256">The SHA-256 of what came.</param>
    /// <param name="ETag">Its ETag on the server.</param>
    public sealed record Downloaded(SyncServer  Server,
                                    Int64       Length,
                                    String      Sha256,
                                    String?     ETag);

    #endregion


    /// <summary>
    /// Mimir's HTTP API, as far as a sync client needs it - each request to
    /// the first server of the pool that is up.
    /// </summary>
    public sealed class MimirApi(ServerPool Servers)
    {

        #region Data

        internal const String TimeFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";

        #endregion

        #region Properties

        /// <summary>
        /// The servers.
        /// </summary>
        public ServerPool  Servers     { get; } = Servers;

        /// <summary>
        /// From how many bytes on a file goes up in pieces, of which a broken
        /// connection throws away the last one only.
        /// </summary>
        public Int64       PiecesFrom  { get; init; } = 32 * 1024 * 1024;

        /// <summary>
        /// How big a piece is.
        /// </summary>
        public Int64       PieceSize   { get; init; } = 8 * 1024 * 1024;

        #endregion


        #region GetFeedAsync(CursorOf, Path, Wait, Max, CancellationToken)

        /// <summary>
        /// The next page of the feed, from the first server that is up.
        /// </summary>
        /// <param name="CursorOf">The cursor the client has for a server, null for none.</param>
        /// <param name="Path">Only what is at or below this path.</param>
        /// <param name="Wait">How long the server is to wait for a change, where there is none yet.</param>
        /// <param name="Max">About how many states at most.</param>
        public async Task<FeedPage> GetFeedAsync(Func<SyncServer, String?>  CursorOf,
                                                 String?                    Path               = null,
                                                 TimeSpan                   Wait               = default,
                                                 Int32                      Max                = 1000,
                                                 CancellationToken          CancellationToken  = default)
        {

            var (server, response) = await Servers.SendAsync(server => {

                                                                 var query = new List<String> { $"max={Max}" };

                                                                 if (CursorOf(server) is String cursor)
                                                                     query.Add("since=" + Uri.EscapeDataString(cursor));

                                                                 if (Path is not null)
                                                                     query.Add("path=" + Uri.EscapeDataString(Path));

                                                                 if (Wait > TimeSpan.Zero)
                                                                     query.Add($"wait={(Int32) Math.Ceiling(Wait.TotalSeconds)}");

                                                                 return new HttpRequestMessage(HttpMethod.Get, "api/v1/sync?" + String.Join("&", query));

                                                             },
                                                             Wait:               Wait,
                                                             CancellationToken:  CancellationToken).ConfigureAwait(false);

            using var json = await ReadJSONAsync(server, response, CancellationToken).ConfigureAwait(false);

            var root = json.RootElement;

            return new FeedPage(server,
                                root.GetProperty("node").GetString()!,
                                root.GetProperty("cursor").GetString()!,
                                root.GetProperty("reset").GetBoolean(),
                                root.GetProperty("more").GetBoolean(),
                                [ .. root.GetProperty("places").EnumerateArray().Select(place => new RemotePlace(place.GetProperty("path").GetString()!,
                                                                                                                  place.GetProperty("canWrite").GetBoolean())) ],
                                [ .. root.GetProperty("states").EnumerateArray().Select(StateOf) ]);

        }

        #endregion

        #region GetStateAsync(Path, CancellationToken)

        /// <summary>
        /// The state of one file or directory, from the first server that is
        /// up - null where its journal knows nothing of it.
        /// </summary>
        public async Task<(SyncServer Server, RemoteState? State)> GetStateAsync(String             Path,
                                                                                 CancellationToken  CancellationToken = default)
        {

            var (server, response) = await Servers.SendAsync(_ => new HttpRequestMessage(HttpMethod.Get, Route("sync/state", Path)),
                                                             CancellationToken: CancellationToken).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                response.Dispose();
                return (server, null);
            }

            using var json = await ReadJSONAsync(server, response, CancellationToken).ConfigureAwait(false);

            return (server, StateOf(json.RootElement.GetProperty("state")));

        }

        #endregion

        #region GetServersAsync(CancellationToken)

        /// <summary>
        /// The other servers that keep alike with the one that answers.
        /// </summary>
        public async Task<IReadOnlyList<SyncServer>> GetServersAsync(CancellationToken CancellationToken = default)
        {

            var (server, response) = await Servers.SendAsync(_ => new HttpRequestMessage(HttpMethod.Get, "api/v1/sync/servers"),
                                                             CancellationToken: CancellationToken).ConfigureAwait(false);

            using var json = await ReadJSONAsync(server, response, CancellationToken).ConfigureAwait(false);

            var servers = new List<SyncServer>();

            foreach (var item in json.RootElement.GetProperty("servers").EnumerateArray())
            {
                try
                {
                    servers.Add(new SyncServer(new Uri(item.GetProperty("url").GetString()!),
                                               item.TryGetProperty("certificate", out var certificate) ? certificate.GetString() : null,
                                               item.TryGetProperty("name",        out var name)        ? name.GetString()        : null));
                }
                catch (Exception e) when (e is ArgumentException or UriFormatException)
                {
                    // A server no client can go to: passed over.
                }
            }

            return servers;

        }

        #endregion


        #region DownloadAsync(Path, Target, CancellationToken)

        /// <summary>
        /// The file, written into the target file - which is made anew - and
        /// what came.
        /// </summary>
        public async Task<Downloaded> DownloadAsync(String             Path,
                                                    String             Target,
                                                    CancellationToken  CancellationToken = default)
        {

            var (server, response) = await Servers.SendAsync(_ => new HttpRequestMessage(HttpMethod.Get, Route("files", Path)),
                                                             HttpCompletionOption.ResponseHeadersRead,
                                                             CancellationToken: CancellationToken).ConfigureAwait(false);

            using (response)
            {

                await EnsureAsync(server, response, CancellationToken).ConfigureAwait(false);

                using var hash  = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var length      = 0L;

                await using var target = new FileStream(Target, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);

                try
                {

                    await using var source = await response.Content.ReadAsStreamAsync(CancellationToken).ConfigureAwait(false);

                    var buffer = new Byte[81920];
                    Int32 read;

                    while (true)
                    {

                        read = await source.ReadAsync(buffer, CancellationToken).ConfigureAwait(false);

                        if (read == 0)
                            break;

                        hash.AppendData(buffer, 0, read);
                        await target.WriteAsync(buffer.AsMemory(0, read), CancellationToken).ConfigureAwait(false);
                        length += read;

                    }

                }
                catch (Exception e) when (e is HttpRequestException or HttpIOException ||
                                          (e is IOException && e.InnerException is System.Net.Sockets.SocketException))
                {
                    Servers.Failed(server, e.Message);
                    throw new ServerFailedException(server, $"The download of '{Path}' broke off: {e.Message}", e);
                }

                return new Downloaded(server, length, Convert.ToHexStringLower(hash.GetHashAndReset()), response.Headers.ETag?.ToString());

            }

        }

        #endregion

        #region UploadAsync(Path, Source, Length, Sha256, Modified, IfMatch, OnlyIfNew, CancellationToken)

        /// <summary>
        /// The file, uploaded from the source file - in pieces where it is big -
        /// with the given time of its last change; only over the version the
        /// ETag names, or only where there is nothing yet.
        /// </summary>
        /// <param name="Path">Where, as the login sees it.</param>
        /// <param name="Source">The local file.</param>
        /// <param name="Length">Its length.</param>
        /// <param name="Sha256">Its SHA-256: what arrives with another is not written.</param>
        /// <param name="Modified">The time of its last change.</param>
        /// <param name="IfMatch">The ETag of the version it replaces.</param>
        /// <param name="OnlyIfNew">Only where nothing is yet.</param>
        public async Task<(SyncServer Server, RemoteEntry Entry)> UploadAsync(String             Path,
                                                                              String             Source,
                                                                              Int64              Length,
                                                                              String             Sha256,
                                                                              DateTimeOffset     Modified,
                                                                              String?            IfMatch,
                                                                              Boolean            OnlyIfNew,
                                                                              CancellationToken  CancellationToken = default)
        {

            if (Length >= PiecesFrom)
                return await UploadInPiecesAsync(Path, Source, Length, Sha256, Modified, IfMatch, OnlyIfNew, CancellationToken).ConfigureAwait(false);

            var (server, response) = await Servers.SendAsync(_ => {

                                                                 var request = new HttpRequestMessage(HttpMethod.Put, Route("files", Path)) {
                                                                                   Content = new StreamContent(new PieceStream(Source, 0, Length))
                                                                               };

                                                                 request.Content.Headers.ContentLength  = Length;
                                                                 request.Content.Headers.ContentType    = new MediaTypeHeaderValue("application/octet-stream");
                                                                 request.Headers.TryAddWithoutValidation("Repr-Digest",     ReprDigest(Sha256));
                                                                 request.Headers.TryAddWithoutValidation("Mimir-Modified",  Time(Modified));
                                                                 Preconditions(request, IfMatch, OnlyIfNew);

                                                                 return request;

                                                             },
                                                             CancellationToken: CancellationToken).ConfigureAwait(false);

            using var json = await ReadJSONAsync(server, response, CancellationToken).ConfigureAwait(false);

            return (server, EntryOf(json.RootElement));

        }

        /// <summary>
        /// A big file, in pieces: all of them to the server that began it - an
        /// upload in pieces is that server's alone. One that goes away on the
        /// way ends it: it is begun anew, there or on another server.
        /// </summary>
        private async Task<(SyncServer Server, RemoteEntry Entry)> UploadInPiecesAsync(String             Path,
                                                                                       String             Source,
                                                                                       Int64              Length,
                                                                                       String             Sha256,
                                                                                       DateTimeOffset     Modified,
                                                                                       String?            IfMatch,
                                                                                       Boolean            OnlyIfNew,
                                                                                       CancellationToken  CancellationToken)
        {

            var begin = JsonSerializer.Serialize(new Dictionary<String, Object?> {
                                                     ["path"]      = Path,
                                                     ["length"]    = Length,
                                                     ["sha256"]    = Sha256,
                                                     ["modified"]  = Time(Modified)
                                                 });

            var (server, response) = await Servers.SendAsync(_ => {
                                                                 var request = new HttpRequestMessage(HttpMethod.Post, "api/v1/uploads") {
                                                                                   Content = new StringContent(begin, Encoding.UTF8, "application/json")
                                                                               };
                                                                 Preconditions(request, IfMatch, OnlyIfNew);
                                                                 return request;
                                                             },
                                                             CancellationToken: CancellationToken).ConfigureAwait(false);

            String location;

            using (var json = await ReadJSONAsync(server, response, CancellationToken).ConfigureAwait(false))
                location = json.RootElement.GetProperty("location").GetString()!.TrimStart('/');

            var offset  = 0L;
            var retries = 0;

            while (true)
            {

                var piece    = Math.Min(PieceSize, Length - offset);
                var last     = offset + piece >= Length;

                var request  = new HttpRequestMessage(HttpMethod.Patch, location) {
                                   Content = new StreamContent(new PieceStream(Source, offset, piece))
                               };

                request.Content.Headers.ContentLength  = piece;
                request.Content.Headers.ContentType    = new MediaTypeHeaderValue("application/offset+octet-stream");
                request.Headers.TryAddWithoutValidation("Upload-Offset",   offset.ToString(CultureInfo.InvariantCulture));
                request.Headers.TryAddWithoutValidation("Upload-Complete", last ? "?1" : "?0");

                var answer   = await Servers.SendToAsync(server, request, CancellationToken: CancellationToken).ConfigureAwait(false);

                // Not where the server is: go on from where it is.
                if (answer.StatusCode == HttpStatusCode.Conflict &&
                    answer.Headers.TryGetValues("Upload-Offset", out var values) &&
                    Int64.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var there) &&
                    retries++ < 10)
                {
                    answer.Dispose();
                    offset = there;
                    continue;
                }

                if (!last)
                {
                    using (answer)
                        await EnsureAsync(server, answer, CancellationToken).ConfigureAwait(false);
                    offset += piece;
                    continue;
                }

                using var done = await ReadJSONAsync(server, answer, CancellationToken).ConfigureAwait(false);

                return (server, EntryOf(done.RootElement));

            }

        }

        private static void Preconditions(HttpRequestMessage  Request,
                                          String?             IfMatch,
                                          Boolean             OnlyIfNew)
        {

            if (IfMatch is not null)
                Request.Headers.TryAddWithoutValidation("If-Match", IfMatch);

            if (OnlyIfNew)
                Request.Headers.TryAddWithoutValidation("If-None-Match", "*");

        }

        private static String ReprDigest(String Sha256)
            => $"sha-256=:{Convert.ToBase64String(Convert.FromHexString(Sha256))}:";

        internal static String Time(DateTimeOffset Time)
            => Time.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);

        #endregion

        #region CreateFolderAsync(Path, CancellationToken)

        /// <summary>
        /// A new directory: true where it was made, false where one was there.
        /// </summary>
        public async Task<Boolean> CreateFolderAsync(String             Path,
                                                     CancellationToken  CancellationToken = default)
        {

            var (server, response) = await Servers.SendAsync(_ => new HttpRequestMessage(HttpMethod.Post, Route("folders", Path)),
                                                             CancellationToken: CancellationToken).ConfigureAwait(false);

            using (response)
            {

                if (response.StatusCode == HttpStatusCode.Conflict && await ErrorOf(response, CancellationToken).ConfigureAwait(false) is ("AlreadyExists", _))
                    return false;

                await EnsureAsync(server, response, CancellationToken).ConfigureAwait(false);

                return true;

            }

        }

        #endregion

        #region DeleteAsync(Path, IfMatch, CancellationToken)

        /// <summary>
        /// The file or empty directory removed - only the version the ETag
        /// names: true where it was, false where nothing was there.
        /// </summary>
        public async Task<Boolean> DeleteAsync(String             Path,
                                               String?            IfMatch,
                                               CancellationToken  CancellationToken = default)
        {

            var (server, response) = await Servers.SendAsync(_ => {
                                                                 var request = new HttpRequestMessage(HttpMethod.Delete, Route("files", Path));
                                                                 Preconditions(request, IfMatch, OnlyIfNew: false);
                                                                 return request;
                                                             },
                                                             CancellationToken: CancellationToken).ConfigureAwait(false);

            using (response)
            {

                if (response.StatusCode == HttpStatusCode.NotFound)
                    return false;

                await EnsureAsync(server, response, CancellationToken).ConfigureAwait(false);

                return true;

            }

        }

        #endregion

        #region MoveAsync(From, To, IfMatch, CancellationToken)

        /// <summary>
        /// The file or directory moved, or renamed - only the version the ETag
        /// names, and only where nothing is at the new place.
        /// </summary>
        public async Task<RemoteEntry> MoveAsync(String             From,
                                                 String             To,
                                                 String?            IfMatch,
                                                 CancellationToken  CancellationToken = default)
        {

            var body = JsonSerializer.Serialize(new Dictionary<String, Object> { ["from"] = From, ["to"] = To, ["overwrite"] = false });

            var (server, response) = await Servers.SendAsync(_ => {
                                                                 var request = new HttpRequestMessage(HttpMethod.Post, "api/v1/move") {
                                                                                   Content = new StringContent(body, Encoding.UTF8, "application/json")
                                                                               };
                                                                 Preconditions(request, IfMatch, OnlyIfNew: false);
                                                                 return request;
                                                             },
                                                             CancellationToken: CancellationToken).ConfigureAwait(false);

            using var json = await ReadJSONAsync(server, response, CancellationToken).ConfigureAwait(false);

            return EntryOf(json.RootElement);

        }

        #endregion


        #region (static) Route(Route, Path)

        /// <summary>
        /// The URL of a path below a route of the API, relative to a server:
        /// every segment percent-encoded on its own.
        /// </summary>
        public static String Route(String  Route,
                                   String  Path)

            => $"api/v1/{Route}" + String.Concat(Path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(segment => "/" + Uri.EscapeDataString(segment)));

        #endregion

        #region (private static) StateOf(JSON) / EntryOf(JSON) / ParseTime(Text)

        private static RemoteState StateOf(JsonElement JSON)

            => new (JSON.GetProperty("path").GetString()!,
                    JSON.GetProperty("type").GetString() == "directory",
                    JSON.GetProperty("deleted").GetBoolean(),
                    JSON.TryGetProperty("size",      out var size)      ? size.GetInt64()                 : 0,
                    JSON.TryGetProperty("modified",  out var modified)  ? ParseTime(modified.GetString()) : null,
                    JSON.TryGetProperty("sha256",    out var sha256)    ? sha256.GetString()              : null,
                    JSON.TryGetProperty("etag",      out var etag)      ? etag.GetString()                : null,
                    JSON.TryGetProperty("version",   out var version)   ? SyncVersion.Parse(version)      : SyncVersion.Empty);

        private static RemoteEntry EntryOf(JsonElement JSON)

            => new (JSON.GetProperty("path").GetString()!,
                    JSON.GetProperty("type").GetString() is not "file",
                    JSON.TryGetProperty("size",    out var size)    ? size.GetInt64()    : 0,
                    ParseTime(JSON.GetProperty("modified").GetString()) ?? DateTimeOffset.MinValue,
                    JSON.TryGetProperty("etag",    out var etag)    ? etag.GetString()   : null,
                    JSON.TryGetProperty("sha256",  out var sha256)  ? sha256.GetString() : null);

        internal static DateTimeOffset? ParseTime(String? Text)

            => DateTimeOffset.TryParse(Text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time)
                   ? time
                   : null;

        #endregion

        #region (private) ReadJSONAsync(...) / EnsureAsync(...) / ErrorOf(...)

        /// <summary>
        /// The JSON of a successful answer; a <see cref="MimirApiException"/>
        /// for an error, a <see cref="ServerFailedException"/> where the
        /// answer broke off.
        /// </summary>
        private async Task<JsonDocument> ReadJSONAsync(SyncServer           Server,
                                                       HttpResponseMessage  Response,
                                                       CancellationToken    CancellationToken)
        {

            using (Response)
            {

                await EnsureAsync(Server, Response, CancellationToken).ConfigureAwait(false);

                Byte[] body;

                try
                {
                    body = await Response.Content.ReadAsByteArrayAsync(CancellationToken).ConfigureAwait(false);
                }
                catch (Exception e) when (e is HttpRequestException or IOException)
                {
                    Servers.Failed(Server, e.Message);
                    throw new ServerFailedException(Server, $"The answer broke off: {e.Message}", e);
                }

                return JsonDocument.Parse(body);

            }

        }

        private static async Task EnsureAsync(SyncServer           Server,
                                              HttpResponseMessage  Response,
                                              CancellationToken    CancellationToken)
        {

            if (Response.IsSuccessStatusCode)
                return;

            var (error, message) = await ErrorOf(Response, CancellationToken).ConfigureAwait(false);

            throw new MimirApiException(Response.StatusCode,
                                        error,
                                        message ?? $"{Server} answered {(Int32) Response.StatusCode} {Response.ReasonPhrase}.");

        }

        private static async Task<(String? Error, String? Message)> ErrorOf(HttpResponseMessage  Response,
                                                                            CancellationToken    CancellationToken)
        {

            try
            {

                using var json = JsonDocument.Parse(await Response.Content.ReadAsByteArrayAsync(CancellationToken).ConfigureAwait(false));

                return (json.RootElement.TryGetProperty("error",   out var error)   ? error.GetString()   : null,
                        json.RootElement.TryGetProperty("message", out var message) ? message.GetString() : null);

            }
            catch (Exception e) when (e is JsonException or HttpRequestException or IOException or InvalidOperationException)
            {
                return (null, null);
            }

        }

        #endregion

    }


    /// <summary>
    /// A piece of a file, read once from its beginning to its end - and
    /// opened only once it is read, so that a request made and not sent
    /// holds no file open.
    /// </summary>
    internal sealed class PieceStream(String  File,
                                      Int64   Offset,
                                      Int64   Count) : Stream
    {

        private readonly Int64  count = Count;
        private FileStream?     file;
        private Int64           left  = Count;

        private FileStream Open()
        {

            if (file is null)
            {
                file = new FileStream(File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                file.Position = Offset;
            }

            return file;

        }

        public override Boolean  CanRead   => true;
        public override Boolean  CanSeek   => false;
        public override Boolean  CanWrite  => false;
        public override Int64    Length    => count;
        public override Int64    Position  { get => count - left; set => throw new NotSupportedException(); }

        public override Int32 Read(Byte[] Buffer, Int32 BufferOffset, Int32 BufferCount)
        {

            if (left <= 0)
                return 0;

            var read = Open().Read(Buffer, BufferOffset, (Int32) Math.Min(BufferCount, left));
            left -= read;
            return read;

        }

        public override async ValueTask<Int32> ReadAsync(Memory<Byte> Buffer, CancellationToken CancellationToken = default)
        {

            if (left <= 0)
                return 0;

            var read = await Open().ReadAsync(Buffer[..(Int32) Math.Min(Buffer.Length, left)], CancellationToken).ConfigureAwait(false);
            left -= read;
            return read;

        }

        public override void   Flush() { }
        public override Int64  Seek(Int64 SeekOffset, SeekOrigin Origin)              => throw new NotSupportedException();
        public override void   SetLength(Int64 Value)                                  => throw new NotSupportedException();
        public override void   Write(Byte[] Buffer, Int32 BufferOffset, Int32 BufferCount) => throw new NotSupportedException();

        protected override void Dispose(Boolean Disposing)
        {

            if (Disposing)
                file?.Dispose();

            base.Dispose(Disposing);

        }

    }

}
