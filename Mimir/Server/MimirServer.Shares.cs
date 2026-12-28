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
using System.Buffers.Text;
using System.Security.Cryptography;

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Hermod.HTTP;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// The links for people without a login.
    /// </summary>
    /// <remarks>
    /// <list type="table">
    ///   <item><term>GET /api/v1/shares</term><description>the shares of the login signed in</description></item>
    ///   <item><term>POST /api/v1/shares</term><description>{"path", "expires", "password"}: a new one, with the token of its link - shown this once; with "kind": "drop", "label" and "maxBytes" a letter box, see MimirServer.Drops.cs</description></item>
    ///   <item><term>DELETE /api/v1/shares/{id}</term><description>one of them gone</description></item>
    ///   <item><term>GET /api/v1/shared/{token}</term><description>what the link is: its name and type, or only that it asks for a password</description></item>
    ///   <item><term>POST /api/v1/shared/{token}/unlock</term><description>{"password"}: a cookie that opens it, for this browser</description></item>
    ///   <item><term>GET /api/v1/shared/{token}/list/{path}</term><description>what is in a shared directory</description></item>
    ///   <item><term>GET, HEAD /api/v1/shared/{token}/files/{path}</term><description>a file of it - the shared file itself at no path</description></item>
    /// </list>
    /// <para>
    /// Below a link every path is relative to what it shares, and every
    /// answer speaks of those paths only: nothing tells the visitor where the
    /// file is on the server, or whose it is. A link that never was, one that
    /// has expired, and one whose login or file is gone are the same 404.
    /// </para>
    /// </remarks>
    public sealed partial class MimirServer
    {

        #region Data

        /// <summary>
        /// The key of the cookies that open shares with a password: made anew
        /// at every start, which closes them all again.
        /// </summary>
        private readonly Byte[] shareCookieKey = RandomNumberGenerator.GetBytes(32);

        private const String SharedRoute = "v1/shared";

        #endregion

        #region Properties

        /// <summary>
        /// The links for people without a login.
        /// </summary>
        public Shares Shares
            => Options.Shares;

        #endregion


        #region (private) MapShares(API)

        private void MapShares(HTTPAPI API)
        {

            API.AddHandler(HTTPPath.Root + "v1/shares",       Protected(ListShares,  Changes: false),  HTTPMethod.GET);
            API.AddHandler(HTTPPath.Root + "v1/shares",       Protected(CreateShare, Changes: true),   HTTPMethod.POST);
            API.AddHandler(HTTPPath.Root + "v1/shares/{id}",  Protected(RemoveShare, Changes: true),   HTTPMethod.DELETE);

            API.AddHandler(HTTPPath.Root + SharedRoute + "/{token}",         Shared(SharedInfo, MustBeOpen: false),  HTTPMethod.GET);
            API.AddHandler(HTTPPath.Root + SharedRoute + "/{token}/unlock",  UnlockShare,                            HTTPMethod.POST);

            foreach (var route in new[] { "/{token}/list", "/{token}/list/{path..}" })
                API.AddHandler(HTTPPath.Root + SharedRoute + route,  Shared(SharedList, For: ShareKind.Read),  HTTPMethod.GET);

            foreach (var route in new[] { "/{token}/files", "/{token}/files/{path..}" })
            {
                API.AddHandler(HTTPPath.Root + SharedRoute + route,  Shared(SharedDownload, For: ShareKind.Read),  HTTPMethod.GET);
                API.AddHandler(HTTPPath.Root + SharedRoute + route,  Shared(SharedDownload, For: ShareKind.Read),  HTTPMethod.HEAD);
            }

        }

        #endregion


        #region (private) ListShares(Request, Who)

        private Task<HTTPResponse> ListShares(HTTPRequest    Request,
                                              Authenticated  Who)

            => Task.FromResult(JSONResponse(Request,
                                            HTTPStatusCode.OK,
                                            new JObject(
                                                new JProperty("shares", new JArray(Shares.Of(Who.Account.Login).Select(ShareJSON)))
                                            )));

        #endregion

        #region (private) CreateShare(Request, Who)

        /// <summary>
        /// A new link to a file or directory the login may change - who may
        /// only read it may not give it away.
        /// </summary>
        private async Task<HTTPResponse> CreateShare(HTTPRequest    Request,
                                                     Authenticated  Who)
        {

            var json      = await ReadJSON(Request).ConfigureAwait(false);
            var pathText  = (json?["path"]     as JValue)?.Value as String;
            var expires   = (json?["expires"]  as JValue)?.Value;
            var password  = (json?["password"] as JValue)?.Value;
            var kindText  = (json?["kind"]     as JValue)?.Value;
            var label     = (json?["label"]    as JValue)?.Value;
            var maxBytes  = (json?["maxBytes"] as JValue)?.Value;
            var isDrop    = kindText is "drop";

            if (kindText is not null and not "read" and not "drop" ||
                (label    is not null && (!isDrop || label is not String { Length: <= Shares.MaxLabelLength })) ||
                (maxBytes is not null && (!isDrop || maxBytes is not Int64 or <= 0L)))
                return Error(Request, HTTPStatusCode.BadRequest, "BadRequest",
                             $"A letter box is {{\"kind\": \"drop\", \"label\": \"{Shares.MaxLabelLength} characters at most\" or null, \"maxBytes\": how much may arrive, or null}} besides the rest.");

            if (pathText is null ||
                (expires  is not null and not String and not DateTime and not DateTimeOffset) ||
                (password is not null and not String))
                return Error(Request, HTTPStatusCode.BadRequest, "BadRequest", "Share with {\"path\": \"/...\", \"expires\": \"2026-12-31T00:00:00Z\" or null, \"password\": \"...\" or null}.");

            DateTimeOffset? until = null;

            switch (expires)
            {

                case DateTimeOffset offset:
                    until = offset;
                    break;

                case DateTime dateTime:
                    until = new DateTimeOffset(DateTime.SpecifyKind(dateTime, dateTime.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : dateTime.Kind));
                    break;

                case String text when text.Length > 0:
                    if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                        return Error(Request, HTTPStatusCode.BadRequest, "BadRequest", $"'{text}' is no date and time - an ISO 8601 one is.");
                    until = parsed;
                    break;

            }

            if (until is DateTimeOffset end && end <= Now)
                return Error(Request, HTTPStatusCode.BadRequest, "BadRequest", $"{end.ToUniversalTime():u} has passed already.");

            var path   = VirtualPath.Parse(pathText);
            var entry  = await FileSystem.For(Who.Account).StatAsync(path, Request.CancellationToken).ConfigureAwait(false);

            if (entry.Kind == FileEntryKind.Virtual)
                throw new VirtualFileSystemException(VirtualFileSystemError.AccessDenied, $"'{path}' is a directory of Mimir's own, and cannot be shared.");

            if (!entry.CanWrite)
                throw new VirtualFileSystemException(VirtualFileSystemError.AccessDenied, $"You may read '{path}', and not share it.");

            if (isDrop && !entry.IsDirectory)
                throw new VirtualFileSystemException(VirtualFileSystemError.NotADirectory, $"'{path}' is a file: a letter box is a directory.");

            var (share, token) = Shares.Create(Who.Account.Login,
                                               path,
                                               until,
                                               password as String,
                                               isDrop ? ShareKind.Drop : ShareKind.Read,
                                               label as String,
                                               // Not said at all, unlike null, is not without a limit.
                                               isDrop && json!["maxBytes"] is null ? DefaultDropBytes : maxBytes as Int64?);

            Options.Logger.Log(LogLevel.Info, $"'{Who.Account.Login}' {(isDrop ? "made a letter box of" : "shared")} {path} as {share.Id}" +
                                              $"{(share.Expires is DateTimeOffset expiresAt ? $", until {expiresAt.ToUniversalTime():u}" : "")}" +
                                              $"{(share.HasPassword ? ", with a password" : "")}.");

            var answer = ShareJSON(share);
            answer["token"]  = token;
            answer["link"]   = $"/s/{token}";

            return JSONResponse(Request, HTTPStatusCode.Created, answer);

        }

        #endregion

        #region (private) RemoveShare(Request, Who)

        private Task<HTTPResponse> RemoveShare(HTTPRequest    Request,
                                               Authenticated  Who)
        {

            var id = Uri.UnescapeDataString(Segments(Request, "v1/shares").FirstOrDefault() ?? "");

            if (Shares.Get(id) is not Share share || share.Login != Who.Account.Login)
                return Task.FromResult(Error(Request, HTTPStatusCode.NotFound, "NotFound", $"There is no share '{Printable(id)}' of yours."));

            Shares.Remove(share.Id);

            Options.Logger.Log(LogLevel.Info, $"'{Who.Account.Login}' removed the share {share.Id} of {share.Path}.");

            return Task.FromResult(NoContent(Request));

        }

        #endregion


        #region (private) Shared(Handler, MustBeOpen = true, For = null)

        /// <summary>
        /// A handler for a link: the share it names, the view of the login
        /// whose share it is, and the path below what it shares - or the 404
        /// for a link that does not work, and the 401 for one that asks for its
        /// password. What the file system refuses is answered in the link's
        /// own paths.
        /// </summary>
        private HTTPDelegate Shared(Func<HTTPRequest, Share, FileSystemView, VirtualPath, Task<HTTPResponse>>  Handler,
                                    Boolean                                                                   MustBeOpen = true,
                                    ShareKind?                                                                For        = null)

            => async request => {

                   var segments  = Segments(request, SharedRoute);
                   var relative  = VirtualPath.Root;

                   try
                   {
                       foreach (var segment in segments.Skip(2))
                           relative = relative.Combine(Uri.UnescapeDataString(segment));
                   }
                   catch (VirtualFileSystemException e)
                   {
                       return FileSystemError(request, e);
                   }

                   if (Shares.Find(segments.FirstOrDefault()) is not Share share ||
                       FileSystem.Accounts.Find(share.Login) is not Account account)
                       return NoSuchShare(request);

                   if (MustBeOpen && !IsOpen(request, share))
                       return PasswordRequired(request);

                   if (For is ShareKind kind && kind != share.Kind)
                       return Error(request, HTTPStatusCode.Forbidden, VirtualFileSystemError.AccessDenied.ToString(),
                                    share.Kind == ShareKind.Drop
                                        ? "This link is for sending files: what is behind it is not shown."
                                        : "This link is for reading: nothing can be sent through it.");

                   var view = FileSystem.For(account);

                   // The same rule as when it was made, at every use: what the
                   // login may no longer change - or see, or find at all - it
                   // no longer gives away.
                   if (!await MayStillShare(view, share, request.CancellationToken).ConfigureAwait(false))
                       return NoSuchShare(request);

                   try
                   {
                       return await Handler(request, share, view, relative).ConfigureAwait(false);
                   }
                   catch (VirtualFileSystemException e)
                   {
                       return SharedError(request, e, relative);
                   }

               };

        #endregion

        #region (private) SharedInfo(Request, Share, View, Relative)

        /// <summary>
        /// What the link is - before its password only that it asks for one.
        /// </summary>
        private async Task<HTTPResponse> SharedInfo(HTTPRequest     Request,
                                                    Share           Share,
                                                    FileSystemView  View,
                                                    VirtualPath     Relative)
        {

            var json = new JObject(
                           new JProperty("locked",   Share.HasPassword && !IsOpen(Request, Share)),
                           new JProperty("expires",  Share.Expires?.ToUniversalTime().ToString("o"))
                       );

            if (json["locked"]!.Value<Boolean>())
                return JSONResponse(Request, HTTPStatusCode.OK, json);

            json["kind"] = KindName(Share.Kind);

            // Not the name of the directory, nor how much is in it: what
            // whoever made it wants visitors to read, and nothing else.
            if (Share.Kind == ShareKind.Drop)
            {
                json["label"] = Share.Label;
                return JSONResponse(Request, HTTPStatusCode.OK, json);
            }

            json["entry"] = SharedEntryJSON(await View.StatAsync(Share.Path, Request.CancellationToken).ConfigureAwait(false), VirtualPath.Root);

            return JSONResponse(Request, HTTPStatusCode.OK, json);

        }

        #endregion

        #region (private) UnlockShare(Request)

        /// <summary>
        /// The password of a link: a cookie that opens it in this browser - as
        /// long as a session lasts unused, or until the server starts again.
        /// </summary>
        private async Task<HTTPResponse> UnlockShare(HTTPRequest Request)
        {

            if (IsCrossSite(Request))
                return CrossSite(Request);

            var address = RemoteAddress(Request);

            if (throttle.IsBlocked(address, out var retryAfter))
                return TooManyAttempts(Request, retryAfter);

            if (Shares.Find(Segments(Request, SharedRoute).FirstOrDefault()) is not Share share ||
                FileSystem.Accounts.Find(share.Login) is null)
                return NoSuchShare(Request);

            if (share.Password is not SecurePassword expected)
                return NoContent(Request);

            var json      = await ReadJSON(Request).ConfigureAwait(false);
            var password  = (json?["password"] as JValue)?.Value as String;

            if (password is null)
                return Error(Request, HTTPStatusCode.BadRequest, "BadRequest", "Open it with {\"password\": \"...\"}.");

            if (password.Length == 0 || !expected.Verify(password))
            {

                throttle.Failed(address);
                Options.Logger.Log(LogLevel.Warning, $"Wrong password for the share {share.Id} from {address}.");

                return PasswordRequired(Request, "Wrong password.");

            }

            var until = Now + Options.SessionIdleTimeout;

            return NoContent(Request,
                             response => response.SetCookie = HTTPCookies.Create(ShareCookie(share, ShareCookieValue(share, until), Options.SessionIdleTimeout)));

        }

        #endregion

        #region (private) SharedList(Request, Share, View, Relative)

        private async Task<HTTPResponse> SharedList(HTTPRequest     Request,
                                                    Share           Share,
                                                    FileSystemView  View,
                                                    VirtualPath     Relative)
        {

            var path   = Share.Path.Append(Relative);
            var entry  = await StatShared(View, Share, Relative, Request.CancellationToken).ConfigureAwait(false);

            var json   = new JObject(
                             new JProperty("path",   Relative.ToString()),
                             new JProperty("entry",  SharedEntryJSON(entry, Relative))
                         );

            if (entry.IsDirectory)
                json["entries"] = new JArray((await View.ListAsync(path, Request.CancellationToken).ConfigureAwait(false)).
                                                 Select(child => SharedEntryJSON(child, Relative.Combine(child.Name))));

            return JSONResponse(Request, HTTPStatusCode.OK, json);

        }

        #endregion

        #region (private) SharedDownload(Request, Share, View, Relative)

        private async Task<HTTPResponse> SharedDownload(HTTPRequest     Request,
                                                        Share           Share,
                                                        FileSystemView  View,
                                                        VirtualPath     Relative)
        {

            var entry = await StatShared(View, Share, Relative, Request.CancellationToken).ConfigureAwait(false);

            if (entry.IsDirectory)
                throw new VirtualFileSystemException(VirtualFileSystemError.IsADirectory, "");

            if (Request.HTTPMethod == HTTPMethod.GET && Request.Range is null)
                Options.Logger.Log(LogLevel.Info, $"The share {Share.Id} of '{Share.Login}' handed out {Share.Path.Append(Relative)} to {RemoteAddress(Request)}.");

            return await SendFile(Request, View, Share.Path.Append(Relative), entry, Relative.IsRoot ? entry.Name : Relative.ToString()).ConfigureAwait(false);

        }

        #endregion


        #region (private static) MayStillShare(View, Share, CancellationToken)

        /// <summary>
        /// Whether the login could make the share now: what it shares is
        /// there, and the login may change it.
        /// </summary>
        private static async Task<Boolean> MayStillShare(FileSystemView     View,
                                                         Share              Share,
                                                         CancellationToken  CancellationToken)
        {

            try
            {

                var entry = await View.StatAsync(Share.Path, CancellationToken).ConfigureAwait(false);

                return entry.CanWrite && entry.Kind != FileEntryKind.Virtual;

            }
            catch (VirtualFileSystemException)
            {
                return false;
            }

        }

        #endregion

        #region (private static) StatShared(View, Share, Relative, CancellationToken)

        /// <summary>
        /// What is at the path below the share: below a shared file there is nothing.
        /// </summary>
        private static async Task<FileEntry> StatShared(FileSystemView     View,
                                                        Share              Share,
                                                        VirtualPath        Relative,
                                                        CancellationToken  CancellationToken)
        {

            if (!Relative.IsRoot)
            {

                var shared = await View.StatAsync(Share.Path, CancellationToken).ConfigureAwait(false);

                if (!shared.IsDirectory)
                    throw new VirtualFileSystemException(VirtualFileSystemError.NotFound, "");

            }

            return await View.StatAsync(Share.Path.Append(Relative), CancellationToken).ConfigureAwait(false);

        }

        #endregion

        #region (private) IsOpen(Request, Share) / ShareCookie(...) / ShareCookieValue(...)

        /// <summary>
        /// Whether the share asks for no password, or the browser brings the
        /// cookie its password gave it - for this share, with this password,
        /// not expired.
        /// </summary>
        private Boolean IsOpen(HTTPRequest  Request,
                               Share        Share)
        {

            if (!Share.HasPassword)
                return true;

            var value = Request.Cookies.Get(HTTPCookieName.Parse(ShareCookieName(Share)))?.Value;

            if (value?.Split('.') is not [ var secondsText, _ ] ||
                !Int64.TryParse(secondsText, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
                return false;

            var until = DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(seconds, 0, 253_402_300_799));

            return until > Now &&
                   CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(value),
                                                           Encoding.ASCII.GetBytes(ShareCookieValue(Share, until)));

        }

        private String ShareCookieName(Share Share)

            => $"{(UsesTLS ? "__Host-" : "")}mimir-share-{Share.Id}";

        private HTTPCookie ShareCookie(Share     Share,
                                       String    Value,
                                       TimeSpan  MaxAge)

            => HTTPCookie.Create(HTTPCookieName.Parse(ShareCookieName(Share)),
                                 Value,
                                 MaxAge:    (Int64) MaxAge.TotalSeconds,
                                 Path:      "/",
                                 Secure:    UsesTLS,
                                 HTTPOnly:  true,
                                 SameSite:  "Strict");

        /// <summary>
        /// "until.mac": a MAC over the share, its password hash and the time,
        /// with the key of this start - so a new password, a new share of the
        /// same id or a restart each make it worthless.
        /// </summary>
        private String ShareCookieValue(Share           Share,
                                        DateTimeOffset  Until)
        {

            var seconds  = Until.ToUnixTimeSeconds();
            var mac      = HMACSHA256.HashData(shareCookieKey, Encoding.UTF8.GetBytes($"{Share.TokenHash}\n{Share.Password}\n{seconds}"));

            return $"{seconds.ToString(CultureInfo.InvariantCulture)}.{Base64Url.EncodeToString(mac)}";

        }

        #endregion

        #region (private) Now

        private DateTimeOffset Now
            => (Options.Clock ?? TimeProvider.System).GetUtcNow();

        #endregion

        #region (private static) ShareJSON(Share) / SharedEntryJSON(Entry, Relative)

        /// <summary>
        /// A share, as its login sees it.
        /// </summary>
        private static JObject ShareJSON(Share Share)
        {

            var json = new JObject(
                           new JProperty("id",        Share.Id),
                           new JProperty("path",      Share.Path.ToString()),
                           new JProperty("created",   Share.Created.ToUniversalTime().ToString("o")),
                           new JProperty("expires",   Share.Expires?.ToUniversalTime().ToString("o")),
                           new JProperty("password",  Share.HasPassword),
                           new JProperty("kind",      KindName(Share.Kind))
                       );

            if (Share.Kind == ShareKind.Drop)
            {
                json["label"]     = Share.Label;
                json["maxBytes"]  = Share.MaxBytes;
                json["received"]  = Share.Received;
            }

            return json;

        }

        private static String KindName(ShareKind Kind)

            => Kind == ShareKind.Drop ? "drop" : "read";

        /// <summary>
        /// A file or directory below a link: its path relative to what is
        /// shared, and nothing of what the login may do with it.
        /// </summary>
        private static JObject SharedEntryJSON(FileEntry    Entry,
                                               VirtualPath  Relative)
        {

            var json = new JObject(
                           new JProperty("name",      Entry.Name),
                           new JProperty("path",      Relative.ToString()),
                           new JProperty("type",      Entry.IsDirectory ? "directory" : "file"),
                           new JProperty("modified",  Entry.LastModified.ToString("o"))
                       );

            if (!Entry.IsDirectory)
            {
                json["size"]  = Entry.Length;
                json["etag"]  = Entry.ETag;
            }

            return json;

        }

        #endregion

        #region (private static) Segments(Request, Route)

        /// <summary>
        /// The segments of the request-target after the route, as sent.
        /// </summary>
        private static String[] Segments(HTTPRequest  Request,
                                         String       Route)
        {

            var target  = Request.OriginFormTarget;
            var end     = target.IndexOfAny([ '?', '#' ]);

            if (end >= 0)
                target = target[..end];

            var prefix  = $"{APIRoot}/{Route}/";

            return target.StartsWith(prefix, StringComparison.Ordinal)
                       ? target[prefix.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries)
                       : [];

        }

        #endregion

        #region (private) NoSuchShare / PasswordRequired / SharedError

        private static HTTPResponse NoSuchShare(HTTPRequest Request)

            => Error(Request,
                     HTTPStatusCode.NotFound,
                     "NoSuchShare",
                     "This link does not work: it never did, it has expired, or it was taken back.");

        /// <summary>
        /// 401, with a challenge of a scheme of Mimir's own - for which no
        /// browser shows a dialog - as RFC 9110 wants one in every 401.
        /// </summary>
        private HTTPResponse PasswordRequired(HTTPRequest  Request,
                                              String       Message = "This link asks for a password: POST it to unlock.")

            => Error(Request,
                     HTTPStatusCode.Unauthorized,
                     "PasswordRequired",
                     Message,
                     response => response.Set("WWW-Authenticate", $"MimirShare realm=\"{Options.ServerName.Replace("\\", "").Replace("\"", "")}\""));

        /// <summary>
        /// What the file system refused below a link, in words of the link's
        /// own paths: its messages name the login's.
        /// </summary>
        private static HTTPResponse SharedError(HTTPRequest                 Request,
                                                VirtualFileSystemException  Exception,
                                                VirtualPath                 Relative)
        {

            var (status, message) = Exception.Error switch {
                VirtualFileSystemError.NotFound       => (HTTPStatusCode.NotFound,            $"There is nothing at '{Relative}'."),
                VirtualFileSystemError.IsADirectory   => (HTTPStatusCode.Conflict,            $"'{Relative}' is a directory: list it."),
                VirtualFileSystemError.NotADirectory  => (HTTPStatusCode.Conflict,            $"'{Relative}' is a file, not a directory."),
                VirtualFileSystemError.InvalidPath    => (HTTPStatusCode.BadRequest,          $"'{Relative}' is no path."),
                VirtualFileSystemError.Unavailable    => (HTTPStatusCode.ServiceUnavailable,  $"'{Relative}' cannot be read right now."),
                _                                     => (HTTPStatusCode.NotFound,            $"There is nothing at '{Relative}'.")
            };

            return Error(Request,
                         status,
                         status == HTTPStatusCode.NotFound ? VirtualFileSystemError.NotFound.ToString() : Exception.Error.ToString(),
                         message);

        }

        #endregion

    }

}
