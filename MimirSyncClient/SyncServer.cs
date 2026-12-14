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


namespace org.GraphDefined.Vanaheimr.Mimir.SyncClient
{

    /// <summary>
    /// One of the servers a client may go to: over HTTPS, or over the sync
    /// subsystem of its SSH.
    /// </summary>
    /// <param name="Url">Where it is: http(s)://host:port/, or ssh://host:port/.</param>
    /// <param name="Certificate">Over HTTPS, for a certificate of its own, which nobody vouches for: its SHA-256, as 64 hex digits, to trust exactly that one. Over SSH, the SHA-256 fingerprint of its host key, as ssh shows it: "SHA256:..." - the one key it is taken with.</param>
    /// <param name="Name">What it is called among the servers.</param>
    public sealed record SyncServer(Uri      Url,
                                    String?  Certificate  = null,
                                    String?  Name         = null)
    {

        /// <summary>
        /// The port of SSH where an ssh:// URL names none.
        /// </summary>
        public const Int32 DefaultSshPort = 22;

        /// <summary>
        /// Its URL, ending in '/', so that what is relative to it stays below it.
        /// </summary>
        public Uri Url { get; } = Normalize(Url);

        /// <summary>
        /// Whether it is reached over SSH, by its sync subsystem.
        /// </summary>
        public Boolean IsSsh
            => Url.Scheme == "ssh";

        /// <summary>
        /// Over HTTPS, the SHA-256 of its certificate, in lower case; over SSH,
        /// the fingerprint of its host key: "SHA256:...".
        /// </summary>
        public String? Certificate { get; } = Pin(Normalize(Url), Certificate);

        /// <summary>
        /// The SHA-256 fingerprint of its host key, where it is reached over
        /// SSH and the key is known: "SHA256:...".
        /// </summary>
        public String? HostKey
            => IsSsh ? Certificate : null;

        /// <summary>
        /// The host it is reached at.
        /// </summary>
        public String  Host
            => Url.IdnHost;

        /// <summary>
        /// The port it is reached at.
        /// </summary>
        public Int32   Port
            => Url.IsDefaultPort || Url.Port < 0
                   ? IsSsh ? DefaultSshPort : Url.Port
                   : Url.Port;

        private static Uri Normalize(Uri Url)
        {

            if (!Url.IsAbsoluteUri || (Url.Scheme != Uri.UriSchemeHttps && Url.Scheme != Uri.UriSchemeHttp && Url.Scheme != "ssh"))
                throw new ArgumentException($"'{Url}' is no http(s) or ssh URL of a server.", nameof(Url));

            if (Url.Scheme == "ssh")
            {

                if (Url.UserInfo.Length > 0 || Url.AbsolutePath.Trim('/').Length > 0 || Url.Query.Length > 0)
                    throw new ArgumentException($"'{Url}' is no ssh URL of a server: ssh://host:port - without a login, a path or a query.", nameof(Url));

                return new Uri($"ssh://{Url.Authority}/");

            }

            var text = Url.GetLeftPart(UriPartial.Path);

            return new Uri(text.EndsWith('/') ? text : text + "/");

        }

        private static String? Pin(Uri      Url,
                                   String?  Certificate)
        {

            var text = Certificate?.Trim();

            if (String.IsNullOrEmpty(text))
                return null;

            if (Url.Scheme == "ssh")
            {

                if (text.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase) &&
                    text.Length == 7 + 43 &&
                    text[7..].All(c => Char.IsAsciiLetterOrDigit(c) || c is '+' or '/'))
                    return "SHA256:" + text[7..];

                throw new ArgumentException($"'{Certificate}' is no fingerprint of a host key: SHA256:... as ssh shows it, 43 characters after the colon.", nameof(Certificate));

            }

            var pin = text.Replace(":", "").ToLowerInvariant();

            return pin.Length == 64 && pin.All(Char.IsAsciiHexDigitLower)
                       ? pin
                       : throw new ArgumentException($"'{Certificate}' is no SHA-256 of a certificate: 64 hex digits.", nameof(Certificate));

        }

        /// <summary>
        /// Whether it is the server at that URL.
        /// </summary>
        public Boolean IsAt(Uri Other)
            => Url == Normalize(Other);

        public override String ToString()
            => Name is not null ? $"{Name} ({Url})" : Url.ToString();

    }

}
