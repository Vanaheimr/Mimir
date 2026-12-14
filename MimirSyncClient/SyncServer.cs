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
    /// One of the servers a client may go to.
    /// </summary>
    /// <param name="Url">Where it is: http(s)://host:port/.</param>
    /// <param name="Certificate">For a certificate of its own, which nobody vouches for: its SHA-256, as 64 hex digits, to trust exactly that one.</param>
    /// <param name="Name">What it is called among the servers.</param>
    public sealed record SyncServer(Uri      Url,
                                    String?  Certificate  = null,
                                    String?  Name         = null)
    {

        /// <summary>
        /// Its URL, ending in '/', so that what is relative to it stays below it.
        /// </summary>
        public Uri Url { get; } = Normalize(Url);

        /// <summary>
        /// The SHA-256 of its certificate, in lower case.
        /// </summary>
        public String? Certificate { get; } = Certificate?.Replace(":", "").Trim().ToLowerInvariant() is { Length: > 0 } pin
                                                  ? pin.Length == 64 && pin.All(Char.IsAsciiHexDigitLower)
                                                        ? pin
                                                        : throw new ArgumentException($"'{Certificate}' is no SHA-256 of a certificate: 64 hex digits.", nameof(Certificate))
                                                  : null;

        private static Uri Normalize(Uri Url)
        {

            if (!Url.IsAbsoluteUri || (Url.Scheme != Uri.UriSchemeHttps && Url.Scheme != Uri.UriSchemeHttp))
                throw new ArgumentException($"'{Url}' is no http(s) URL of a server.", nameof(Url));

            var text = Url.GetLeftPart(UriPartial.Path);

            return new Uri(text.EndsWith('/') ? text : text + "/");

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
