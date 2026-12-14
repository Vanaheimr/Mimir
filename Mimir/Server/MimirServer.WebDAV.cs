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
using System.Xml;
using System.Text;
using System.Xml.Linq;
using System.Globalization;

using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Mimir.WebDAV;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// WebDAV (RFC 4918), class 1 and 2, below "/dav": the virtual file system
    /// as a network drive - for Windows Explorer, the macOS Finder, Linux
    /// file managers, and every program that speaks it.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    ///   <item>Signing in is HTTP Basic, with the same throttle as everywhere.</item>
    ///   <item>PROPFIND to Depth 0 or 1; Depth: infinity is refused (propfind-finite-depth).</item>
    ///   <item>Live properties only: no dead properties are kept. PROPPATCH sets the time of change
    ///         through Windows' Win32LastModifiedTime, accepts and forgets Windows' other Win32 ones,
    ///         and refuses everything else.</item>
    ///   <item>COPY goes anywhere; MOVE within a mount or the private directory, and answers a move
    ///         into another with 502, as RFC 4918 has it for another repository: copy, then delete.</item>
    ///   <item>Locks are the virtual file system's (see <see cref="LockTable"/>): they hold for the
    ///         JSON API and every other protocol too.</item>
    ///   <item>PUT takes X-OC-Mtime, as ownCloud and Nextcloud clients send it, for the time of change.</item>
    /// </list>
    /// </remarks>
    public sealed partial class MimirServer
    {

        #region Data

        /// <summary>
        /// Where WebDAV is.
        /// </summary>
        public static readonly HTTPPath  WebDAVRoot   = HTTPPath.Parse("/dav");

        private static readonly XNamespace  DAV       = "DAV:";
        private static readonly XNamespace  Microsoft = "urn:schemas-microsoft-com:";
        private static readonly XNamespace  Own       = "urn:vanaheimr:mimir";

        /// <summary>
        /// The largest XML body read - of PROPFIND, PROPPATCH, LOCK.
        /// </summary>
        private const Int32 MaxXMLBody = 1 << 20;

        private static readonly XName[] liveProperties = [
            DAV + "resourcetype",
            DAV + "displayname",
            DAV + "getcontentlength",
            DAV + "getcontenttype",
            DAV + "getetag",
            DAV + "getlastmodified",
            DAV + "creationdate",
            DAV + "supportedlock",
            DAV + "lockdiscovery"
        ];

        private const String allowed = "OPTIONS, PROPFIND, PROPPATCH, MKCOL, GET, HEAD, PUT, DELETE, COPY, MOVE, LOCK, UNLOCK";

        #endregion

        #region (private records) DAVRequest / DAVRefusal

        /// <summary>
        /// A WebDAV request that passed signing in and the If header.
        /// </summary>
        private sealed record DAVRequest(HTTPRequest     HTTP,
                                         Account         Account,
                                         FileSystemView  View,
                                         VirtualPath     Path,
                                         IfHeader?       If);

        /// <summary>
        /// A request refused, with what RFC 4918 says about it.
        /// </summary>
        private sealed class DAVRefusal(HTTPStatusCode  Status,
                                        String          Message,
                                        XElement?       Condition = null) : Exception(Message)
        {
            public HTTPStatusCode  Status     { get; } = Status;
            public XElement?       Condition  { get; } = Condition;
        }

        #endregion


        #region (private) MapWebDAV()

        private void MapWebDAV()
        {

            var dav = HTTPServer.AddHTTPAPI(WebDAVRoot);

            foreach (var route in new[] { HTTPPath.Root, HTTPPath.Root + "{path..}" })
            {

                dav.AddHandler(route, DAVOptions,                    HTTPMethod.OPTIONS);
                dav.AddHandler(route, Dav(PropFind),                 HTTPMethod.PROPFIND);
                dav.AddHandler(route, Dav(PropPatch),                HTTPMethod.PROPPATCH);
                dav.AddHandler(route, Dav(MakeCollection),           HTTPMethod.MKCOL);
                dav.AddHandler(route, Dav(DAVGet),                   HTTPMethod.GET);
                dav.AddHandler(route, Dav(DAVGet),                   HTTPMethod.HEAD);
                dav.AddHandler(route, Dav(DAVPut),                   HTTPMethod.PUT);
                dav.AddHandler(route, Dav(DAVDelete),                HTTPMethod.DELETE);
                dav.AddHandler(route, Dav(request => CopyOrMove(request, Move: false)), HTTPMethod.COPY);
                dav.AddHandler(route, Dav(request => CopyOrMove(request, Move: true)),  HTTPMethod.MOVE);
                dav.AddHandler(route, Dav(DAVLock),                  HTTPMethod.LOCK);
                dav.AddHandler(route, Dav(DAVUnlock),                HTTPMethod.UNLOCK);

            }

        }

        #endregion

        #region (private) Dav(Handler)

        /// <summary>
        /// A WebDAV handler, behind HTTP Basic and the If header, with what
        /// the virtual file system refuses answered as RFC 4918 wants it.
        /// </summary>
        private HTTPDelegate Dav(Func<DAVRequest, Task<HTTPResponse>> Handler)

            => async request => {

                   if (request.Authorization is not HTTPBasicAuthentication basic)
                       return DAVUnauthorized(request, "Sign in with HTTP Basic, as a login of this server.");

                   if (SignInBasic(request, basic, DAVUnauthorized, out var account) is HTTPResponse refused)
                       return refused;

                   try
                   {

                       var path  = DAVPath(request.OriginFormTarget);
                       var view  = FileSystem.For(account!);

                       IfHeader? ifHeader = null;

                       if (request.GetHeaderField("If") is String ifText && ifText.Trim().Length > 0)
                       {

                           try
                           {
                               ifHeader = IfHeader.Parse(ifText);
                           }
                           catch (FormatException e)
                           {
                               throw new DAVRefusal(HTTPStatusCode.BadRequest, e.Message);
                           }

                           view = view.WithLockTokens(ifHeader.Tokens);

                           if (!await IfHolds(ifHeader, request, view, path).ConfigureAwait(false))
                               throw new DAVRefusal(HTTPStatusCode.PreconditionFailed, $"The If header does not hold for '{path}'.");

                       }

                       return await Handler(new DAVRequest(request, account!, view, path, ifHeader)).ConfigureAwait(false);

                   }
                   catch (DAVRefusal e)
                   {
                       return DAVError(request, e.Status, e.Message, e.Condition);
                   }
                   catch (VirtualFileSystemException e)
                   {
                       return DAVError(request, e);
                   }

               };

        #endregion


        #region (private) DAVOptions(Request)

        /// <summary>
        /// What is supported - also without signing in: clients ask before
        /// they sign in, and the answer tells nothing about anybody's files.
        /// </summary>
        private Task<HTTPResponse> DAVOptions(HTTPRequest Request)
        {

            var response = new HTTPResponse.Builder(Request) {
                               HTTPStatusCode  = HTTPStatusCode.OK,
                               ContentLength   = 0,
                               CacheControl    = "no-store"
                           };

            response.Set("DAV",            "1, 2");
            response.Set("Allow",          allowed);
            response.Set("MS-Author-Via",  "DAV");

            return Task.FromResult(response.AsImmutable);

        }

        #endregion

        #region (private) PropFind(Request)

        private async Task<HTTPResponse> PropFind(DAVRequest Request)
        {

            var depth = Request.HTTP.Depth?.Trim().ToLowerInvariant() ?? "infinity";

            if (depth == "infinity")
                throw new DAVRefusal(HTTPStatusCode.Forbidden,
                                     "PROPFIND goes to Depth 0 or 1 here, not to Depth: infinity.",
                                     new XElement(DAV + "propfind-finite-depth"));

            if (depth is not ("0" or "1"))
                throw new DAVRefusal(HTTPStatusCode.BadRequest, $"Depth: '{depth}' is neither 0 nor 1.");

            var body       = await ReadXML(Request.HTTP).ConfigureAwait(false);
            var names      = (IReadOnlyList<XName>?) null;
            var nameOnly   = false;

            if (body is not null)
            {

                if (body.Name != DAV + "propfind")
                    throw new DAVRefusal(HTTPStatusCode.BadRequest, "A PROPFIND has a DAV:propfind, if anything.");

                if (body.Element(DAV + "propname") is not null)
                    nameOnly = true;

                else if (body.Element(DAV + "prop") is XElement prop)
                    names = [ .. prop.Elements().Select(element => element.Name) ];

                else if (body.Element(DAV + "allprop") is null)
                    throw new DAVRefusal(HTTPStatusCode.BadRequest, "A DAV:propfind has DAV:prop, DAV:allprop or DAV:propname.");

            }

            var entry    = await Request.View.StatAsync(Request.Path, Request.HTTP.CancellationToken).ConfigureAwait(false);
            var entries  = new List<FileEntry> { entry };

            if (depth == "1" && entry.IsDirectory)
                entries.AddRange(await Request.View.ListAsync(Request.Path, Request.HTTP.CancellationToken).ConfigureAwait(false));

            var multistatus = new XElement(DAV + "multistatus",
                                  new XAttribute(XNamespace.Xmlns + "d", DAV.NamespaceName));

            foreach (var item in entries)
            {

                var locks     = Request.View.LocksOn(item.Path);
                var found     = new List<XElement>();
                var notFound  = new List<XElement>();

                if (nameOnly)
                    found.AddRange(liveProperties.Where(name => Property(name, item, locks, Request.Account) is not null).
                                                  Select(name => new XElement(name)));

                else
                    foreach (var name in names ?? liveProperties)
                    {

                        if (Property(name, item, locks, Request.Account) is XElement value)
                            found.Add(value);

                        else if (names is not null)
                            notFound.Add(new XElement(name));

                    }

                var response = new XElement(DAV + "response",
                                   new XElement(DAV + "href", Href(item.Path, item.IsDirectory)));

                if (found.Count > 0 || notFound.Count == 0)
                    response.Add(PropStat(found, HTTPStatusCode.OK));

                if (notFound.Count > 0)
                    response.Add(PropStat(notFound, HTTPStatusCode.NotFound));

                multistatus.Add(response);

            }

            return MultiStatus(Request.HTTP, multistatus);

        }

        #endregion

        #region (private) PropPatch(Request)

        /// <summary>
        /// Properties changed - all of them, or none (RFC 4918, Section 9.2).
        /// </summary>
        private async Task<HTTPResponse> PropPatch(DAVRequest Request)
        {

            var body = await ReadXML(Request.HTTP).ConfigureAwait(false);

            if (body is null || body.Name != DAV + "propertyupdate")
                throw new DAVRefusal(HTTPStatusCode.BadRequest, "A PROPPATCH has a DAV:propertyupdate.");

            var entry = await Request.View.StatAsync(Request.Path, Request.HTTP.CancellationToken).ConfigureAwait(false);

            String? refusedAll = null;

            try
            {
                Request.View.CheckMayChange(Request.Path);
            }
            catch (VirtualFileSystemException e) when (e.Error == VirtualFileSystemError.AccessDenied)
            {
                refusedAll = e.Message;
            }

            var results   = new List<(XName Name, HTTPStatusCode Status)>();
            var modified  = (DateTimeOffset?) null;

            foreach (var instruction in body.Elements())
            {

                var setting = instruction.Name == DAV + "set";

                if (!setting && instruction.Name != DAV + "remove")
                    throw new DAVRefusal(HTTPStatusCode.BadRequest, $"A DAV:propertyupdate holds DAV:set and DAV:remove, not {instruction.Name}.");

                foreach (var property in instruction.Elements(DAV + "prop").Elements())
                {

                    var status = HTTPStatusCode.Forbidden;

                    if (refusedAll is null)
                    {

                        if (property.Name == Microsoft + "Win32LastModifiedTime" && setting)
                        {
                            if (DateTimeOffset.TryParseExact(property.Value.Trim(), "r", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
                            {
                                modified  = time;
                                status    = HTTPStatusCode.OK;
                            }
                            else
                                status    = HTTPStatusCode.Conflict;
                        }

                        // Windows sets them after every upload, and takes a
                        // refusal for a failed upload. They are not kept.
                        else if (property.Name.Namespace == Microsoft && property.Name.LocalName.StartsWith("Win32", StringComparison.Ordinal))
                            status = HTTPStatusCode.OK;

                    }

                    results.Add((property.Name, status));

                }

            }

            var failed = results.Any(result => result.Status != HTTPStatusCode.OK);

            if (!failed && modified is DateTimeOffset newTime)
            {
                await Request.View.SetLastModifiedAsync(Request.Path, newTime, Request.HTTP.CancellationToken).ConfigureAwait(false);
                Options.Logger.Log(LogLevel.Debug, $"'{Request.Account.Login}' set the time of change of {Request.Path} to {newTime:u} over WebDAV.");
            }

            var response = new XElement(DAV + "response",
                               new XElement(DAV + "href", Href(entry.Path, entry.IsDirectory)));

            foreach (var group in results.Select(result => (result.Name, Status: failed && result.Status == HTTPStatusCode.OK ? HTTPStatusCode.FailedDependency : result.Status)).
                                          GroupBy(result => result.Status))
                response.Add(PropStat([ .. group.Select(result => new XElement(result.Name)) ],
                                      group.Key,
                                      group.Key == HTTPStatusCode.Forbidden ? refusedAll ?? "Mimir keeps no properties but its own; this one cannot be set." : null));

            return MultiStatus(Request.HTTP,
                               new XElement(DAV + "multistatus",
                                   new XAttribute(XNamespace.Xmlns + "d", DAV.NamespaceName),
                                   response));

        }

        #endregion

        #region (private) MakeCollection(Request)

        private async Task<HTTPResponse> MakeCollection(DAVRequest Request)
        {

            if (await HasBody(Request.HTTP).ConfigureAwait(false))
                throw new DAVRefusal(HTTPStatusCode.UnsupportedMediaType, "MKCOL takes no body here.");

            try
            {
                await Request.View.CreateDirectoryAsync(Request.Path, Request.HTTP.CancellationToken).ConfigureAwait(false);
            }
            catch (VirtualFileSystemException e) when (e.Error == VirtualFileSystemError.AlreadyExists)
            {
                throw new DAVRefusal(HTTPStatusCode.MethodNotAllowed, e.Message);
            }

            Options.Logger.Log(LogLevel.Info, $"'{Request.Account.Login}' made the directory {Request.Path} over WebDAV.");

            return Created(Request.HTTP, Href(Request.Path, true));

        }

        #endregion

        #region (private) DAVGet(Request)

        /// <summary>
        /// A file, as the API sends it - with ranges and preconditions; for a
        /// directory a page with what is in it, for a browser.
        /// </summary>
        private async Task<HTTPResponse> DAVGet(DAVRequest Request)
        {

            var entry = await Request.View.StatAsync(Request.Path, Request.HTTP.CancellationToken).ConfigureAwait(false);

            if (!entry.IsDirectory)
                return await SendFile(Request.HTTP, Request.View, Request.Path, entry, Request.Path.ToString()).ConfigureAwait(false);

            var entries  = await Request.View.ListAsync(Request.Path, Request.HTTP.CancellationToken).ConfigureAwait(false);
            var title    = WebUtility.HtmlEncode(Request.Path.ToString());
            var page     = new StringBuilder();

            page.Append($"<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>{title}</title></head><body><h1>{title}</h1><ul>");

            if (!Request.Path.IsRoot)
                page.Append($"<li><a href=\"{Href(Request.Path.Parent, true)}\">..</a></li>");

            foreach (var item in entries)
                page.Append($"<li><a href=\"{Href(item.Path, item.IsDirectory)}\">{WebUtility.HtmlEncode(item.Name)}{(item.IsDirectory ? "/" : "")}</a></li>");

            page.Append("</ul></body></html>");

            var response = new HTTPResponse.Builder(Request.HTTP) {
                               HTTPStatusCode  = HTTPStatusCode.OK,
                               ContentType     = HTTPContentType.Text.HTML_UTF8,
                               Content         = Encoding.UTF8.GetBytes(page.ToString()),
                               CacheControl    = "no-store"
                           };

            response.Set("Content-Security-Policy",  "sandbox; default-src 'none'");
            response.Set("X-Content-Type-Options",   "nosniff");

            return response.AsImmutable;

        }

        #endregion

        #region (private) DAVPut(Request)

        private async Task<HTTPResponse> DAVPut(DAVRequest Request)
        {

            var http = Request.HTTP;

            // RFC 9110, Section 9.3.4: a PUT with Content-Range would be taken
            // for the whole file, and so is refused.
            if (http.GetHeaderField("Content-Range") is not null)
                throw new DAVRefusal(HTTPStatusCode.BadRequest, "A PUT writes a whole file here; Content-Range is not taken.");

            var existing   = await TryStat(Request.View, Request.Path, http.CancellationToken).ConfigureAwait(false);
            var overwrite  = true;

            if (existing is { IsDirectory: true })
                throw new DAVRefusal(HTTPStatusCode.MethodNotAllowed, $"'{Request.Path}' is a directory, not a file.");

            #region Preconditions, in the order of RFC 9110, Section 13.2.2

            if (http.IfMatch is String ifMatch)
            {
                if (existing?.ETag is not String version || !FileHTTP.Matches(ifMatch, version, Weak: false))
                    throw new DAVRefusal(HTTPStatusCode.PreconditionFailed, $"'{Request.Path}' is not the version If-Match names.");
            }
            else if (existing is not null &&
                     FileHTTP.ParseDate(http.IfUnmodifiedSince) is DateTimeOffset unmodifiedSince &&
                     FileHTTP.Seconds(existing.LastModified) > unmodifiedSince)
                throw new DAVRefusal(HTTPStatusCode.PreconditionFailed, $"'{Request.Path}' changed since {unmodifiedSince:r}.");

            if (http.IfNoneMatch is String ifNoneMatch)
            {

                if (ifNoneMatch.Trim() == "*")
                {

                    if (existing is not null)
                        throw new DAVRefusal(HTTPStatusCode.PreconditionFailed, $"'{Request.Path}' exists already.");

                    overwrite = false;

                }

                else if (existing?.ETag is String current && FileHTTP.Matches(ifNoneMatch, current, Weak: true))
                    throw new DAVRefusal(HTTPStatusCode.PreconditionFailed, $"'{Request.Path}' is the version If-None-Match names.");

            }

            #endregion

            FileEntry written;

            try
            {
                // The preconditions once more, right before the file is
                // replaced, with nobody else changing it in between.
                written = await Request.View.WriteAsync(Request.Path,
                                                        http.HTTPBodyStream ?? Stream.Null,
                                                        new WriteConditions {
                                                            Overwrite     = overwrite,
                                                            Precondition  = PreconditionOf(http, Request.Path.ToString()),
                                                            Length        = (Int64?) http.ContentLength
                                                        },
                                                        http.CancellationToken).ConfigureAwait(false);
            }
            catch (VirtualFileSystemException e) when (e.Error == VirtualFileSystemError.AlreadyExists && !overwrite)
            {
                throw new DAVRefusal(HTTPStatusCode.PreconditionFailed, $"'{Request.Path}' exists already.");
            }

            // ownCloud's and Nextcloud's clients: the time of change the file
            // has where it comes from, in seconds since 1970.
            var mtimeAccepted = false;

            if (http.GetHeaderField("X-OC-Mtime") is String mtime &&
                Double.TryParse(mtime.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
                seconds is > 0 and < 253402300800)
            {
                written        = await Request.View.SetLastModifiedAsync(Request.Path, DateTimeOffset.FromUnixTimeMilliseconds((Int64) (seconds * 1000)), http.CancellationToken).ConfigureAwait(false);
                mtimeAccepted  = true;
            }

            Options.Logger.Log(LogLevel.Info, $"'{Request.Account.Login}' {(existing is null ? "uploaded" : "replaced")} {Request.Path} over WebDAV ({written.Length} bytes).");

            var response = new HTTPResponse.Builder(http) {
                               HTTPStatusCode  = existing is null ? HTTPStatusCode.Created : HTTPStatusCode.NoContent,
                               ETag            = written.ETag,
                               CacheControl    = "no-store"
                           };

            if (existing is null)
                response.Set("Location", Href(Request.Path, false));

            if (mtimeAccepted)
                response.Set("X-OC-MTime", "accepted");

            return response.AsImmutable;

        }

        #endregion

        #region (private) DAVDelete(Request)

        private async Task<HTTPResponse> DAVDelete(DAVRequest Request)
        {

            if (Request.HTTP.Depth?.Trim().ToLowerInvariant() is String depth && depth != "infinity")
                throw new DAVRefusal(HTTPStatusCode.BadRequest, "DELETE removes everything below as well: Depth: infinity, or none.");

            await Request.View.DeleteAsync(Request.Path, Recursive: true, Request.HTTP.CancellationToken).ConfigureAwait(false);

            Options.Logger.Log(LogLevel.Info, $"'{Request.Account.Login}' removed {Request.Path} over WebDAV.");

            return NoContent(Request.HTTP);

        }

        #endregion

        #region (private) CopyOrMove(Request, Move)

        private async Task<HTTPResponse> CopyOrMove(DAVRequest  Request,
                                                    Boolean     Move)
        {

            var http         = Request.HTTP;
            var destination  = DestinationOf(http);
            var overwrite    = (http.Overwrite?.Trim().ToUpperInvariant() ?? "T") switch {
                                   "T" => true,
                                   "F" => false,
                                   var other => throw new DAVRefusal(HTTPStatusCode.BadRequest, $"Overwrite: '{other}' is neither T nor F.")
                               };
            var depth        = http.Depth?.Trim().ToLowerInvariant() ?? "infinity";

            if (depth is not ("infinity" or "0") || (Move && depth != "infinity"))
                throw new DAVRefusal(HTTPStatusCode.BadRequest,
                                     Move
                                         ? "MOVE moves everything below as well: Depth: infinity, or none."
                                         : "COPY goes to Depth 0 or infinity.");

            if (destination == Request.Path)
                throw new DAVRefusal(HTTPStatusCode.Forbidden, $"'{Request.Path}' is its own destination.");

            var existed = await TryStat(Request.View, destination, http.CancellationToken).ConfigureAwait(false) is not null;

            if (existed && !overwrite)
                throw new DAVRefusal(HTTPStatusCode.PreconditionFailed, $"There is something at '{destination}' already, and Overwrite is F.");

            try
            {

                if (Move)
                {

                    if (existed)
                        await Request.View.MoveOverAsync(Request.Path, destination, http.CancellationToken).ConfigureAwait(false);
                    else
                        await Request.View.MoveAsync(Request.Path, destination, Overwrite: false, http.CancellationToken).ConfigureAwait(false);

                }

                else
                    await Request.View.CopyAsync(Request.Path, destination, overwrite, Recursive: depth == "infinity", http.CancellationToken).ConfigureAwait(false);

            }
            catch (VirtualFileSystemException e) when (e.Error == VirtualFileSystemError.CrossMount)
            {
                throw new DAVRefusal(HTTPStatusCode.BadGateway, e.Message);
            }
            catch (VirtualFileSystemException e) when (e.Error == VirtualFileSystemError.AlreadyExists)
            {
                throw new DAVRefusal(HTTPStatusCode.PreconditionFailed, e.Message);
            }
            catch (VirtualFileSystemException e) when (e.Error == VirtualFileSystemError.InvalidPath)
            {
                throw new DAVRefusal(HTTPStatusCode.Forbidden, e.Message);
            }

            Options.Logger.Log(LogLevel.Info, $"'{Request.Account.Login}' {(Move ? "moved" : "copied")} {Request.Path} to {destination} over WebDAV.");

            return existed
                       ? NoContent(http)
                       : Created(http, Href(destination, false));

        }

        #endregion

        #region (private) DAVLock(Request)

        private async Task<HTTPResponse> DAVLock(DAVRequest Request)
        {

            var http     = Request.HTTP;
            var timeout  = TimeoutOf(http.GetHeaderField("Timeout"));
            var body     = await ReadXML(http).ConfigureAwait(false);

            #region Without a body: the locks the If header names, refreshed

            if (body is null)
            {

                var refreshed = (Request.If?.Tokens ?? []).Select (token => Request.View.RefreshLock(Request.Path, token, timeout)).
                                                            OfType<ResourceLock>().
                                                            FirstOrDefault()
                                    ?? throw new DAVRefusal(HTTPStatusCode.PreconditionFailed,
                                                            $"A LOCK without a body refreshes a lock of yours on '{Request.Path}', named in the If header.",
                                                            new XElement(DAV + "lock-token-submitted"));

                return LockAnswer(http, HTTPStatusCode.OK, refreshed, Request.Account);

            }

            #endregion

            if (body.Name != DAV + "lockinfo")
                throw new DAVRefusal(HTTPStatusCode.BadRequest, "A LOCK has a DAV:lockinfo.");

            var scope = body.Element(DAV + "lockscope")?.Elements().FirstOrDefault()?.Name;

            if (scope != DAV + "exclusive" && scope != DAV + "shared")
                throw new DAVRefusal(HTTPStatusCode.BadRequest, "A DAV:lockinfo has a DAV:lockscope: DAV:exclusive or DAV:shared.");

            if (body.Element(DAV + "locktype")?.Element(DAV + "write") is null)
                throw new DAVRefusal(HTTPStatusCode.BadRequest, "A DAV:lockinfo has the DAV:locktype DAV:write - the only one there is.");

            var depth = http.Depth?.Trim().ToLowerInvariant() ?? "infinity";

            if (depth is not ("0" or "infinity"))
                throw new DAVRefusal(HTTPStatusCode.BadRequest, "A LOCK goes to Depth 0 or infinity.");

            var owner = body.Element(DAV + "owner")?.ToString(SaveOptions.DisableFormatting);

            if (owner?.Length > 4096)
                owner = null;

            ResourceLock taken;
            Boolean      created;

            try
            {
                (taken, created) = await Request.View.LockAsync(Request.Path,
                                                                Exclusive:  scope == DAV + "exclusive",
                                                                Infinite:   depth == "infinity",
                                                                owner,
                                                                timeout,
                                                                http.CancellationToken).ConfigureAwait(false);
            }
            catch (VirtualFileSystemException e) when (e.Error == VirtualFileSystemError.Locked)
            {
                throw new DAVRefusal(HTTPStatusCode.Locked, e.Message, new XElement(DAV + "no-conflicting-lock"));
            }

            Options.Logger.Log(LogLevel.Debug, $"'{Request.Account.Login}' locked {Request.Path} over WebDAV ({(taken.Exclusive ? "exclusive" : "shared")}, Depth {depth}, {(Int64) taken.Timeout.TotalSeconds} seconds).");

            return LockAnswer(http, created ? HTTPStatusCode.Created : HTTPStatusCode.OK, taken, Request.Account, LockToken: true);

        }

        #endregion

        #region (private) DAVUnlock(Request)

        private Task<HTTPResponse> DAVUnlock(DAVRequest Request)
        {

            var token = Request.HTTP.LockToken?.Trim();

            if (token is null || token.Length < 3 || token[0] != '<' || token[^1] != '>')
                throw new DAVRefusal(HTTPStatusCode.BadRequest, "UNLOCK names the lock in a Lock-Token header: <urn:uuid:...>.");

            try
            {
                Request.View.Unlock(Request.Path, token[1..^1]);
            }
            catch (VirtualFileSystemException e) when (e.Error == VirtualFileSystemError.NotFound)
            {
                throw new DAVRefusal(HTTPStatusCode.Conflict, e.Message, new XElement(DAV + "lock-token-matches-request-uri"));
            }

            Options.Logger.Log(LogLevel.Debug, $"'{Request.Account.Login}' unlocked {Request.Path} over WebDAV.");

            return Task.FromResult(NoContent(Request.HTTP));

        }

        #endregion


        #region (private) IfHolds(IfHeader, Request, View, Path)

        /// <summary>
        /// Whether the If header holds: for every resource it names - the
        /// request's own for its untagged lists - one of the lists has all its
        /// conditions met (RFC 4918, Section 10.4).
        /// </summary>
        private async Task<Boolean> IfHolds(IfHeader        IfHeader,
                                            HTTPRequest     Request,
                                            FileSystemView  View,
                                            VirtualPath     Path)
        {

            foreach (var resource in IfHeader.Lists.GroupBy(list => list.Resource))
            {

                VirtualPath target;

                try
                {
                    target = resource.Key is String tag
                                 ? DAVPath(TargetOf(Request, tag) ?? throw new DAVRefusal(HTTPStatusCode.PreconditionFailed, $"The If header names '{tag}', which is not here."))
                                 : Path;
                }
                catch (VirtualFileSystemException)
                {
                    return false;
                }

                var entry  = await TryStat(View, target, Request.CancellationToken).ConfigureAwait(false);
                var locks  = View.LocksOn(target);

                var holds  = resource.Any(list => list.Conditions.All(condition => {

                                 var met = condition.Token is String token
                                               ? token != IfHeader.NoLock && locks.Any(held => held.Token == token)
                                               : entry?.ETag is String etag && condition.ETag == etag;

                                 return met != condition.Not;

                             }));

                if (!holds)
                    return false;

            }

            return true;

        }

        #endregion

        #region (private) Property(Name, Entry, Locks, Viewer)

        /// <summary>
        /// A live property of the entry, or null where it has none of that name.
        /// </summary>
        private XElement? Property(XName                        Name,
                                   FileEntry                    Entry,
                                   IReadOnlyList<ResourceLock>  Locks,
                                   Account                      Viewer)
        {

            if (Name.Namespace != DAV)
                return null;

            return Name.LocalName switch {

                "resourcetype"      => new XElement(Name, Entry.IsDirectory ? new XElement(DAV + "collection") : null),
                "displayname"       => new XElement(Name, Entry.Path.IsRoot ? Options.ServerName : Entry.Name),
                "getcontentlength"  => Entry.IsDirectory ? null : new XElement(Name, Entry.Length),
                "getcontenttype"    => Entry.IsDirectory ? null : new XElement(Name, FileHTTP.MediaTypeOf(Entry.Name).Type.ToString()),
                "getetag"           => Entry.ETag is String etag ? new XElement(Name, etag) : null,
                "getlastmodified"   => new XElement(Name, FileHTTP.Seconds(Entry.LastModified).ToString("r", CultureInfo.InvariantCulture)),
                "creationdate"      => new XElement(Name, FileHTTP.Seconds(Entry.LastModified).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)),

                "supportedlock"     => new XElement(Name,
                                           new XElement(DAV + "lockentry",
                                               new XElement(DAV + "lockscope", new XElement(DAV + "exclusive")),
                                               new XElement(DAV + "locktype",  new XElement(DAV + "write"))),
                                           new XElement(DAV + "lockentry",
                                               new XElement(DAV + "lockscope", new XElement(DAV + "shared")),
                                               new XElement(DAV + "locktype",  new XElement(DAV + "write")))),

                "lockdiscovery"     => new XElement(Name, Locks.Select(held => ActiveLock(held, Viewer))),

                _                   => null

            };

        }

        #endregion

        #region (private) ActiveLock(Lock, Viewer)

        /// <summary>
        /// A lock as DAV:lockdiscovery shows it - with its token only to the
        /// login that holds it.
        /// </summary>
        private XElement ActiveLock(ResourceLock  Lock,
                                    Account       Viewer)
        {

            var left = Lock.Expires - (Options.Clock ?? TimeProvider.System).GetUtcNow();

            XElement? owner = null;

            if (Lock.Owner is String ownerXML)
            {
                try
                {
                    owner = XElement.Parse(ownerXML);
                }
                catch (XmlException)
                { }
            }

            return new XElement(DAV + "activelock",
                       new XElement(DAV + "locktype",  new XElement(DAV + "write")),
                       new XElement(DAV + "lockscope", new XElement(DAV + (Lock.Exclusive ? "exclusive" : "shared"))),
                       new XElement(DAV + "depth",     Lock.Infinite ? "infinity" : "0"),
                       owner,
                       new XElement(DAV + "timeout",   $"Second-{Math.Max(0, (Int64) left.TotalSeconds)}"),
                       Lock.Login == Viewer.Login
                           ? new XElement(DAV + "locktoken", new XElement(DAV + "href", Lock.Token))
                           : null,
                       new XElement(DAV + "lockroot",  new XElement(DAV + "href", Href(Lock.Root, false))));

        }

        #endregion

        #region (private) LockAnswer(Request, Status, Lock, Viewer, LockToken = false)

        private HTTPResponse LockAnswer(HTTPRequest     Request,
                                        HTTPStatusCode  Status,
                                        ResourceLock    Lock,
                                        Account         Viewer,
                                        Boolean         LockToken = false)
        {

            var response = XMLResponse(Request,
                                       Status,
                                       new XElement(DAV + "prop",
                                           new XAttribute(XNamespace.Xmlns + "d", DAV.NamespaceName),
                                           new XElement(DAV + "lockdiscovery", ActiveLock(Lock, Viewer))));

            if (LockToken)
                response.Set("Lock-Token", $"<{Lock.Token}>");

            return response.AsImmutable;

        }

        #endregion


        #region (private) DestinationOf(Request) / TargetOf(Request, Reference)

        /// <summary>
        /// Where COPY and MOVE go: the Destination header, below "/dav" of this
        /// server - 502 for anywhere else, as RFC 4918 has it.
        /// </summary>
        private static VirtualPath DestinationOf(HTTPRequest Request)
        {

            var text    = Request.Destination?.Trim()
                              ?? throw new DAVRefusal(HTTPStatusCode.BadRequest, "COPY and MOVE need a Destination.");

            var target  = TargetOf(Request, text)
                              ?? throw new DAVRefusal(HTTPStatusCode.BadGateway, $"'{text}' is on another server.");

            try
            {
                return DAVPath(target);
            }
            catch (VirtualFileSystemException e) when (e.Error == VirtualFileSystemError.InvalidPath && !IsBelow(target, WebDAVRoot.ToString()))
            {
                throw new DAVRefusal(HTTPStatusCode.BadGateway, $"'{text}' is not served over WebDAV here.");
            }

        }

        /// <summary>
        /// The request-target of a URL - absolute, or a path - where it is one
        /// of this server; null otherwise.
        /// </summary>
        private static String? TargetOf(HTTPRequest  Request,
                                        String       Reference)
        {

            if (Reference.StartsWith('/'))
                return Reference;

            if (!Uri.TryCreate(Reference, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                return null;

            var host = Request.GetHeaderField("Host")?.Trim();

            if (host is null || !String.Equals(uri.Authority, host, StringComparison.OrdinalIgnoreCase))
                return null;

            return uri.AbsolutePath;

        }

        #endregion

        #region (private static) DAVPath(Target) / IsBelow(Target, Prefix) / Href(Path, Collection)

        /// <summary>
        /// The virtual path of a request-target below "/dav", each segment
        /// percent-decoded on its own and checked as a name.
        /// </summary>
        private static VirtualPath DAVPath(String Target)
        {

            var end = Target.IndexOfAny([ '?', '#' ]);

            if (end >= 0)
                Target = Target[..end];

            var prefix = WebDAVRoot.ToString();

            if (!IsBelow(Target, prefix))
                throw new VirtualFileSystemException(VirtualFileSystemError.InvalidPath, $"'{Target}' is not below {prefix}.");

            var path = VirtualPath.Root;

            foreach (var segment in Target[prefix.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries))
                path = path.Combine(Uri.UnescapeDataString(segment));

            return path;

        }

        private static Boolean IsBelow(String  Target,
                                       String  Prefix)

            => Target.StartsWith(Prefix, StringComparison.Ordinal) &&
               (Target.Length == Prefix.Length || Target[Prefix.Length] == '/');

        /// <summary>
        /// Where a path is over WebDAV: every segment percent-encoded, and a
        /// directory with a '/' at its end.
        /// </summary>
        private static String Href(VirtualPath  Path,
                                   Boolean      Collection)
        {

            var href = new StringBuilder(WebDAVRoot.ToString());

            foreach (var segment in Path.Segments)
                href.Append('/').Append(Uri.EscapeDataString(segment));

            if (Collection || Path.IsRoot)
                href.Append('/');

            return href.ToString();

        }

        #endregion

        #region (private static) TimeoutOf(Header)

        /// <summary>
        /// The first timeout of a Timeout header that is one: "Second-600",
        /// "Infinite"; zero - the default - for none. LockTable keeps it to its
        /// longest.
        /// </summary>
        private static TimeSpan TimeoutOf(String? Header)
        {

            foreach (var part in (Header ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {

                if (part.Equals("Infinite", StringComparison.OrdinalIgnoreCase))
                    return LockTable.MaxTimeout;

                if (part.StartsWith("Second-", StringComparison.OrdinalIgnoreCase) &&
                    UInt32.TryParse(part[7..], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
                    return TimeSpan.FromSeconds(seconds);

            }

            return TimeSpan.Zero;

        }

        #endregion

        #region (private static) ReadXML(Request) / HasBody(Request)

        /// <summary>
        /// The XML of the request's body, or null for none: at most a MiB of
        /// it, and no DTD - nothing in it reaches out to anywhere.
        /// </summary>
        private static async Task<XElement?> ReadXML(HTTPRequest Request)
        {

            var body = await ReadBody(Request).ConfigureAwait(false);

            if (body.Length == 0)
                return null;

            try
            {

                using var reader = XmlReader.Create(new MemoryStream(body),
                                                    new XmlReaderSettings {
                                                        DtdProcessing            = DtdProcessing.Prohibit,
                                                        XmlResolver              = null,
                                                        MaxCharactersInDocument  = MaxXMLBody,
                                                        IgnoreComments           = true,
                                                        IgnoreWhitespace         = true
                                                    });

                return XDocument.Load(reader).Root;

            }
            catch (XmlException e)
            {
                throw new DAVRefusal(HTTPStatusCode.BadRequest, $"The body is no XML: {e.Message}");
            }

        }

        private static async Task<Boolean> HasBody(HTTPRequest Request)

            => (await ReadBody(Request).ConfigureAwait(false)).Length > 0;

        private static async Task<Byte[]> ReadBody(HTTPRequest Request)
        {

            if (Request.HTTPBodyStream is not Stream stream)
                return Request.HTTPBody?.ToArray() ?? [];

            using var buffer  = new MemoryStream();
            var       chunk   = new Byte[16384];

            while (true)
            {

                var read = await stream.ReadAsync(chunk, Request.CancellationToken).ConfigureAwait(false);

                if (read == 0)
                    break;

                if (buffer.Length + read > MaxXMLBody)
                    throw new DAVRefusal(HTTPStatusCode.RequestEntityTooLarge, $"A body of more than {MaxXMLBody} bytes is not read here.");

                buffer.Write(chunk, 0, read);

            }

            return buffer.ToArray();

        }

        #endregion


        #region (private static) PropStat(Properties, Status, Description = null)

        private static XElement PropStat(IReadOnlyList<XElement>  Properties,
                                         HTTPStatusCode           Status,
                                         String?                  Description = null)

            => new (DAV + "propstat",
                    new XElement(DAV + "prop", Properties),
                    new XElement(DAV + "status", $"HTTP/1.1 {Status.Code} {Status.Name}"),
                    Description is not null
                        ? new XElement(DAV + "responsedescription", Description)
                        : null);

        #endregion

        #region (private static) MultiStatus(Request, XML) / XMLResponse(Request, Status, XML)

        private static HTTPResponse MultiStatus(HTTPRequest  Request,
                                                XElement     XML)

            => XMLResponse(Request, HTTPStatusCode.MultiStatus, XML).AsImmutable;

        private static HTTPResponse.Builder XMLResponse(HTTPRequest     Request,
                                                        HTTPStatusCode  Status,
                                                        XElement        XML)
        {

            using var buffer = new MemoryStream();

            using (var writer = XmlWriter.Create(buffer, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = false }))
                new XDocument(new XDeclaration("1.0", "utf-8", null), XML).Save(writer);

            return new HTTPResponse.Builder(Request) {
                       HTTPStatusCode  = Status,
                       ContentType     = HTTPContentType.Application.XML_UTF8,
                       Content         = buffer.ToArray(),
                       CacheControl    = "no-store"
                   };

        }

        #endregion

        #region (private static) Created(Request, Location)

        private static HTTPResponse Created(HTTPRequest  Request,
                                            String       Location)
        {

            var response = new HTTPResponse.Builder(Request) {
                               HTTPStatusCode  = HTTPStatusCode.Created,
                               ContentLength   = 0,
                               CacheControl    = "no-store"
                           };

            response.Set("Location", Location);

            return response.AsImmutable;

        }

        #endregion

        #region (private) DAVUnauthorized(Request, Message)

        /// <summary>
        /// 401, with a challenge for HTTP Basic - for every client, browsers
        /// too: below "/dav" a browser has no other way to sign in.
        /// </summary>
        private HTTPResponse DAVUnauthorized(HTTPRequest  Request,
                                             String       Message)
        {

            var response = XMLResponse(Request,
                                       HTTPStatusCode.Unauthorized,
                                       ErrorXML(Message, null));

            response.Set("WWW-Authenticate", $"Basic realm=\"{Options.ServerName}\", charset=\"UTF-8\"");

            return response.AsImmutable;

        }

        #endregion

        #region (private static) DAVError(Request, ...) / ErrorXML(Message, Condition)

        /// <summary>
        /// What the virtual file system refused, with the status code WebDAV
        /// has for it.
        /// </summary>
        private static HTTPResponse DAVError(HTTPRequest                 Request,
                                             VirtualFileSystemException  Exception)

            => Exception.Error switch {
                   VirtualFileSystemError.NotFound       => DAVError(Request, HTTPStatusCode.NotFound,            Exception.Message),
                   VirtualFileSystemError.AccessDenied   => DAVError(Request, HTTPStatusCode.Forbidden,           Exception.Message),
                   VirtualFileSystemError.AlreadyExists  => DAVError(Request, HTTPStatusCode.PreconditionFailed,  Exception.Message),
                   VirtualFileSystemError.IsADirectory   => DAVError(Request, HTTPStatusCode.MethodNotAllowed,    Exception.Message),
                   VirtualFileSystemError.CrossMount     => DAVError(Request, HTTPStatusCode.BadGateway,          Exception.Message),
                   VirtualFileSystemError.InvalidPath    => DAVError(Request, HTTPStatusCode.BadRequest,          Exception.Message),
                   VirtualFileSystemError.Unavailable    => DAVError(Request, HTTPStatusCode.ServiceUnavailable,  Exception.Message),
                   VirtualFileSystemError.Locked         => DAVError(Request, HTTPStatusCode.Locked,              Exception.Message, new XElement(DAV + "lock-token-submitted")),
                   VirtualFileSystemError.PreconditionFailed  => DAVError(Request, HTTPStatusCode.PreconditionFailed,  Exception.Message),
                   VirtualFileSystemError.QuotaExceeded  => DAVError(Request, HTTPStatusCode.InsufficientStorage, Exception.Message, new XElement(DAV + "quota-not-exceeded")),
                   VirtualFileSystemError.DigestMismatch => DAVError(Request, HTTPStatusCode.BadRequest,          Exception.Message),
                   _                                     => DAVError(Request, HTTPStatusCode.Conflict,            Exception.Message)
               };

        private static HTTPResponse DAVError(HTTPRequest     Request,
                                             HTTPStatusCode  Status,
                                             String          Message,
                                             XElement?       Condition = null)

            => XMLResponse(Request, Status, ErrorXML(Message, Condition)).AsImmutable;

        private static XElement ErrorXML(String     Message,
                                         XElement?  Condition)

            => new (DAV + "error",
                    new XAttribute(XNamespace.Xmlns + "d", DAV.NamespaceName),
                    new XAttribute(XNamespace.Xmlns + "m", Own.NamespaceName),
                    Condition,
                    new XElement(Own + "message", Message));

        #endregion

    }

}
