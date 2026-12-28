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

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Hermod.HTTP;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// Letter boxes: links through which people without a login put files into
    /// a directory, and see nothing of what is in it.
    /// </summary>
    /// <remarks>
    /// <list type="table">
    ///   <item><term>POST /api/v1/shared/{token}/uploads</term><description>{"name", "length", "sha256"}: a file to be sent in pieces</description></item>
    ///   <item><term>HEAD, GET /api/v1/shared/{token}/uploads/{id}</term><description>how much of it arrived: Upload-Offset</description></item>
    ///   <item><term>PATCH /api/v1/shared/{token}/uploads/{id}</term><description>the next piece, at Upload-Offset; with Upload-Complete: ?1 the last one</description></item>
    ///   <item><term>DELETE /api/v1/shared/{token}/uploads/{id}</term><description>the upload given up</description></item>
    /// </list>
    /// <para>
    /// The pieces are those of a login's uploads. What is different is what a
    /// visitor learns: a file of a name that is taken gets another one, and the
    /// answer does not say so; no answer speaks of the directory, of what is in
    /// it or of whose it is; and what arrived cannot be had back, replaced or
    /// removed. How much may arrive is said when the link is made, and a disk
    /// that runs full takes nothing from strangers.
    /// </para>
    /// </remarks>
    public sealed partial class MimirServer
    {

        #region Data

        /// <summary>
        /// Whether there is room, and what a file is to be called: asked and
        /// answered for one file at a time.
        /// </summary>
        private readonly SemaphoreSlim dropGate = new (1, 1);

        /// <summary>
        /// How much may arrive through a letter box, where whoever made it did not say: 10 GiB.
        /// </summary>
        public const Int64 DefaultDropBytes = 10L * 1024 * 1024 * 1024;

        #endregion


        #region (private) MapDrops(API)

        private void MapDrops(HTTPAPI API)
        {

            var uploads  = HTTPPath.Root + SharedRoute + "/{token}/uploads";
            var upload   = HTTPPath.Root + SharedRoute + "/{token}/uploads/{id}";

            API.AddHandler(uploads,  Shared(BeginDrop,   For: ShareKind.Drop),  HTTPMethod.POST);
            API.AddHandler(upload,   Shared(DropStatus,  For: ShareKind.Drop),  HTTPMethod.GET);
            API.AddHandler(upload,   Shared(DropStatus,  For: ShareKind.Drop),  HTTPMethod.HEAD);
            API.AddHandler(upload,   Shared(AppendDrop,  For: ShareKind.Drop),  HTTPMethod.PATCH);
            API.AddHandler(upload,   Shared(CancelDrop,  For: ShareKind.Drop),  HTTPMethod.DELETE);

        }

        #endregion


        #region (private) BeginDrop(Request, Share, View, Relative)

        private async Task<HTTPResponse> BeginDrop(HTTPRequest     Request,
                                                   Share           Share,
                                                   FileSystemView  View,
                                                   VirtualPath     Relative)
        {

            if (IsCrossSite(Request))
                return CrossSite(Request);

            var json    = await ReadJSON(Request).ConfigureAwait(false);
            var name    = (json?["name"]   as JValue)?.Value as String;
            var length  = (json?["length"] as JValue)?.Value is Int64 bytes && bytes >= 0 ? bytes : (Int64?) null;
            var sha256  = ((json?["sha256"] as JValue)?.Value as String)?.Trim().ToLowerInvariant();

            if (name is null || length is null || (sha256 is not null && (sha256.Length != 64 || !sha256.All(Char.IsAsciiHexDigitLower))))
                return Error(Request, HTTPStatusCode.BadRequest, "BadRequest", "Begin with {\"name\": \"...\", \"length\": bytes, \"sha256\": \"64 hex digits\" or null}.");

            // One name, and one the file system takes: its message speaks of that name alone.
            if (!VirtualPath.TryParse($"/{name}", out var asPath, out _) || asPath.Segments.Count() != 1)
                return Error(Request, HTTPStatusCode.BadRequest, VirtualFileSystemError.InvalidPath.ToString(), $"'{Printable(name)}' is no name a file can have here.");

            await dropGate.WaitAsync(Request.CancellationToken).ConfigureAwait(false);

            try
            {

                var pending = Uploads.Through(Share.Id);

                if (pending.Count >= Options.MaxUploadsPerLogin)
                    return Error(Request, HTTPStatusCode.TooManyRequests, "TooManyUploads", "Too many files are arriving here at once: try again later.",
                                 response => response.Set("Retry-After", "60"));

                // As the link is now: what arrived a moment ago counts.
                var received  = Shares.Get(Share.Id)?.Received ?? Share.Received;
                var coming    = pending.Sum(upload => upload.Length ?? 0) + length.Value;

                if ((Share.MaxBytes is Int64 most && received > most - coming) || !HasRoomFor(View, Share.Path, coming))
                    return NoRoom(Request);

                var path      = await FreeName(View, Share.Path, asPath.Name, Request.CancellationToken).ConfigureAwait(false);
                var staged    = await View.OpenWriteAsync(path, KeepContent: false, Request.CancellationToken).ConfigureAwait(false);

                try
                {
                    await staged.EnsureRoomAsync(length.Value, Request.CancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    await staged.DisposeAsync().ConfigureAwait(false);
                    throw;
                }

                var upload    = Uploads.Add(Share.Login, path, staged, length, sha256, null, Overwrite: false, Drop: Share.Id, Shown: asPath.Name);

                Options.Logger.Log(LogLevel.Info, $"{RemoteAddress(Request)} began to put {path} ({length} bytes) into the letter box {Share.Id} of '{Share.Login}'.");

                return JSONResponse(Request, HTTPStatusCode.Created, DropJSON(upload), response => UploadHeaders(response, upload));

            }
            catch (VirtualFileSystemException e)
            {
                return DropError(Request, e);
            }
            finally
            {
                dropGate.Release();
            }

        }

        #endregion

        #region (private) DropStatus(Request, Share, View, Relative)

        private Task<HTTPResponse> DropStatus(HTTPRequest     Request,
                                              Share           Share,
                                              FileSystemView  View,
                                              VirtualPath     Relative)
        {

            if (FindDrop(Share, Relative) is not Upload upload)
                return Task.FromResult(NoSuchUpload(Request));

            upload.Touch();

            return Task.FromResult(Request.HTTPMethod == HTTPMethod.HEAD
                                       ? NoContent   (Request,                                        response => UploadHeaders(response, upload))
                                       : JSONResponse(Request, HTTPStatusCode.OK, DropJSON(upload),   response => UploadHeaders(response, upload)));

        }

        #endregion

        #region (private) AppendDrop(Request, Share, View, Relative)

        private async Task<HTTPResponse> AppendDrop(HTTPRequest     Request,
                                                    Share           Share,
                                                    FileSystemView  View,
                                                    VirtualPath     Relative)
        {

            if (IsCrossSite(Request))
                return CrossSite(Request);

            if (FindDrop(Share, Relative) is not Upload upload)
                return NoSuchUpload(Request);

            return await AppendTo(Request, upload, () => FinishDrop(Request, Share, View, upload)).ConfigureAwait(false);

        }

        #endregion

        #region (private) CancelDrop(Request, Share, View, Relative)

        private async Task<HTTPResponse> CancelDrop(HTTPRequest     Request,
                                                    Share           Share,
                                                    FileSystemView  View,
                                                    VirtualPath     Relative)
        {

            if (IsCrossSite(Request))
                return CrossSite(Request);

            if (FindDrop(Share, Relative) is not Upload upload)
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

            return NoContent(Request);

        }

        #endregion

        #region (private) FinishDrop(Request, Share, View, Upload)

        private async Task<HTTPResponse> FinishDrop(HTTPRequest     Request,
                                                    Share           Share,
                                                    FileSystemView  View,
                                                    Upload          Upload)
        {

            if (Upload.Offset != Upload.Length)
                return Error(Request, HTTPStatusCode.BadRequest, "BadRequest",
                             $"'{Upload.Shown}' was to have {Upload.Length} bytes, and has {Upload.Offset}: send the rest before Upload-Complete: ?1.",
                             response => UploadHeaders(response, Upload));

            var sha256 = Upload.Finish();

            try
            {

                if (Upload.Sha256 is String expected && expected != sha256)
                    return Error(Request, HTTPStatusCode.BadRequest, VirtualFileSystemError.DigestMismatch.ToString(),
                                 $"What arrived for '{Upload.Shown}' has the SHA-256 {sha256}, not {expected} as was said; it was not kept.");

                FileEntry written;

                try
                {
                    written = await Upload.Staged.CommitAsync(Overwrite: false, null, sha256, null, Request.CancellationToken).ConfigureAwait(false);
                }
                catch (VirtualFileSystemException e) when (e.Error == VirtualFileSystemError.AlreadyExists)
                {

                    // Somebody put a file of that name there meanwhile: this one
                    // gets another. The visitor sent it all, and is not to know.
                    await dropGate.WaitAsync(Request.CancellationToken).ConfigureAwait(false);

                    try
                    {

                        var path = await FreeName(View, Share.Path, Upload.Shown, Request.CancellationToken).ConfigureAwait(false);

                        Upload.Staged.Content.Position = 0;

                        written  = await View.WriteAsync(path, Upload.Staged.Content, new WriteConditions { Overwrite = false, Sha256 = sha256 }, Request.CancellationToken).ConfigureAwait(false);

                    }
                    finally
                    {
                        dropGate.Release();
                    }

                }

                Shares.Arrived(Share.Id, written.Length);

                Options.Logger.Log(LogLevel.Info, $"{RemoteAddress(Request)} put {written.Path} ({written.Length} bytes) into the letter box {Share.Id} of '{Share.Login}'.");

                return JSONResponse(Request,
                                    HTTPStatusCode.OK,
                                    new JObject(
                                        new JProperty("name",    Upload.Shown),
                                        new JProperty("size",    written.Length),
                                        new JProperty("sha256",  sha256)
                                    ),
                                    response => {
                                        response.Set("Upload-Offset",    Upload.Offset.ToString(CultureInfo.InvariantCulture));
                                        response.Set("Upload-Complete",  "?1");
                                    });

            }
            catch (VirtualFileSystemException e)
            {
                return DropError(Request, e);
            }
            finally
            {
                await Uploads.Remove(Upload).ConfigureAwait(false);
            }

        }

        #endregion


        #region (private) FindDrop(Share, Relative)

        /// <summary>
        /// The upload the request names, where it comes through this letter
        /// box: who knows the id began it.
        /// </summary>
        private Upload? FindDrop(Share        Share,
                                 VirtualPath  Relative)

            => !Relative.IsRoot && Uploads.Find(Relative.Name) is Upload upload && upload.Drop == Share.Id
                   ? upload
                   : null;

        #endregion

        #region (private) FreeName(View, Directory, Name, ...)

        /// <summary>
        /// The name, or one beside it - "plan (2).pdf" - where there is
        /// something of that name, or something on its way there.
        /// </summary>
        private async Task<VirtualPath> FreeName(FileSystemView     View,
                                                 VirtualPath        Directory,
                                                 String             Name,
                                                 CancellationToken  CancellationToken)
        {

            var dot        = Name.LastIndexOf('.');
            var extension  = dot > 0 ? Name[dot..] : "";
            var stem       = Name[..^extension.Length];

            for (var number = 1; number < 10_000; number++)
            {

                var path = Directory.Combine(number == 1 ? Name : $"{stem} ({number}){extension}");

                if (!Uploads.IsTaken(path) && await TryStat(View, path, CancellationToken).ConfigureAwait(false) is null)
                    return path;

            }

            throw new VirtualFileSystemException(VirtualFileSystemError.Unavailable, "There are too many files of that name.");

        }

        #endregion

        #region (private static) HasRoomFor(View, Directory, Bytes)

        /// <summary>
        /// Whether the disk takes this much from strangers: a twentieth of it,
        /// or 10 GiB, stays for those with a login.
        /// </summary>
        private static Boolean HasRoomFor(FileSystemView  View,
                                          VirtualPath     Directory,
                                          Int64           Bytes)

            => View.DiskSpaceAt(Directory) is not (Int64 free, Int64 total) ||
               free - Bytes >= Math.Min(total / 20, 10L * 1024 * 1024 * 1024);

        #endregion

        #region (private static) DropJSON(Upload) / NoRoom(Request) / DropError(Request, Exception)

        private static JObject DropJSON(Upload Upload)

            => new (
                   new JProperty("id",       Upload.Id),
                   new JProperty("name",     Upload.Shown),
                   new JProperty("offset",   Upload.Offset),
                   new JProperty("length",   Upload.Length),
                   new JProperty("expires",  Upload.Expires.ToString("o"))
               );

        private static HTTPResponse NoRoom(HTTPRequest                    Request,
                                           Action<HTTPResponse.Builder>?  Decorate   = null)

            => Error(Request, HTTPStatusCode.InsufficientStorage, VirtualFileSystemError.QuotaExceeded.ToString(), "There is no room for this file here.", Decorate);

        /// <summary>
        /// What the file system refused, without what it says about it: its
        /// messages name the directory, and what is in it.
        /// </summary>
        private static HTTPResponse DropError(HTTPRequest                    Request,
                                              VirtualFileSystemException     Exception,
                                              Action<HTTPResponse.Builder>?  Decorate   = null)

            => Exception.Error == VirtualFileSystemError.QuotaExceeded
                   ? NoRoom(Request, Decorate)
                   : Error (Request, HTTPStatusCode.ServiceUnavailable, VirtualFileSystemError.Unavailable.ToString(), "No files can be taken here right now: try again later.", Decorate);

        #endregion

    }

}
