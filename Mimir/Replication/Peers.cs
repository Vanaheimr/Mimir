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
using System.Buffers.Text;
using System.Security.Cryptography;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// Another Mimir server this one replicates with.
    /// </summary>
    /// <param name="Name">What it is called here: a name as logins have.</param>
    /// <param name="Url">Where it answers: "https://files-b.example.org:8443/".</param>
    /// <param name="Secret">What both servers show each other: the same on both, made up by the one that was told of the other first.</param>
    /// <param name="Certificate">The SHA-256 of its TLS certificate, in hex, where it has one nobody vouches for; null to trust what the system trusts.</param>
    public sealed record ReplicationPeer(String   Name,
                                         Uri      Url,
                                         String   Secret,
                                         String?  Certificate);


    /// <summary>
    /// The servers this one replicates with, kept in peers.json.
    /// </summary>
    /// <remarks>
    /// The file holds the secrets every pair of servers shares, and is to be
    /// kept as users.json is: readable by the server alone, in no repository.
    /// </remarks>
    public sealed class Peers
    {

        #region (private records) The file

        private sealed record PeersFile(List<PeerRecord> Peers);

        private sealed record PeerRecord(String   Name,
                                         String   Url,
                                         String   Secret,
                                         String?  Certificate);

        #endregion

        #region Data

        private readonly Lock                            padlock = new();
        private          IReadOnlyList<ReplicationPeer>  peers;

        #endregion

        #region Properties

        /// <summary>
        /// The file; null for peers in memory only.
        /// </summary>
        public String?                         FilePath    { get; }

        /// <summary>
        /// Every peer, by name.
        /// </summary>
        public IReadOnlyList<ReplicationPeer>  All
            => peers;

        #endregion

        #region Events

        /// <summary>
        /// A peer was added or removed: its name.
        /// </summary>
        public event Action<String>? Changed;

        #endregion

        #region Constructor(s)

        /// <summary>
        /// The peers in the given file - none where there is none.
        /// </summary>
        public Peers(String? FilePath)
        {

            this.FilePath = FilePath is not null ? Path.GetFullPath(FilePath) : null;

            var file = this.FilePath is not null ? JsonFile.Read<PeersFile>(this.FilePath) : null;

            peers = [ .. (file?.Peers ?? []).Select(record => {

                          if (!Accounts.IsName(record.Name, out var problem))
                              throw new InvalidDataException($"'{FilePath}': {problem}");

                          if (!Uri.TryCreate(record.Url, UriKind.Absolute, out var url) || (url.Scheme != "https" && url.Scheme != "http"))
                              throw new InvalidDataException($"'{FilePath}': '{record.Url}' of '{record.Name}' is no http(s) URL.");

                          if (!IsSecret(record.Secret))
                              throw new InvalidDataException($"'{FilePath}': the secret of '{record.Name}' is too short.");

                          return new ReplicationPeer(record.Name, Normalized(url), record.Secret, record.Certificate?.ToLowerInvariant());

                      }).OrderBy(peer => peer.Name, StringComparer.Ordinal) ];

        }

        #endregion


        #region Find(Name) / Authenticate(Secret)

        /// <summary>
        /// The peer of the given name, or null.
        /// </summary>
        public ReplicationPeer? Find(String Name)

            => peers.FirstOrDefault(peer => peer.Name == Name);

        /// <summary>
        /// The peer that shares the given secret with this server, or null -
        /// compared in the same time, whatever the secret.
        /// </summary>
        public ReplicationPeer? Authenticate(String? Secret)
        {

            if (String.IsNullOrEmpty(Secret))
                return null;

            var given  = SHA256.HashData(Encoding.UTF8.GetBytes(Secret));
            ReplicationPeer? found = null;

            foreach (var peer in peers)
                if (CryptographicOperations.FixedTimeEquals(given, SHA256.HashData(Encoding.UTF8.GetBytes(peer.Secret))))
                    found = peer;

            return found;

        }

        #endregion

        #region Add(Name, Url, Secret, Certificate) / Remove(Name)

        /// <summary>
        /// A new peer - or one replaced, of the same name.
        /// </summary>
        public ReplicationPeer Add(String   Name,
                                   Uri      Url,
                                   String   Secret,
                                   String?  Certificate)
        {

            if (!Accounts.IsName(Name, out var problem))
                throw new ArgumentException(problem, nameof(Name));

            if (!Url.IsAbsoluteUri || (Url.Scheme != "https" && Url.Scheme != "http"))
                throw new ArgumentException($"'{Url}' is no http(s) URL.", nameof(Url));

            if (!IsSecret(Secret))
                throw new ArgumentException("A secret has 32 characters at least: the one the other server showed.", nameof(Secret));

            if (Certificate is not null && (Certificate.Length != 64 || !Certificate.All(Char.IsAsciiHexDigit)))
                throw new ArgumentException($"'{Certificate}' is no SHA-256 in hex.", nameof(Certificate));

            var peer = new ReplicationPeer(Name, Normalized(Url), Secret, Certificate?.ToLowerInvariant());

            lock (padlock)
            {
                Replace([ .. peers.Where(other => other.Name != Name), peer ]);
            }

            Changed?.Invoke(Name);

            return peer;

        }

        /// <summary>
        /// The peer gone; false where there was none of that name.
        /// </summary>
        public Boolean Remove(String Name)
        {

            lock (padlock)
            {

                if (Find(Name) is null)
                    return false;

                Replace(peers.Where(peer => peer.Name != Name));

            }

            Changed?.Invoke(Name);

            return true;

        }

        #endregion

        #region (static) NewSecret() / IsSecret(Text)

        /// <summary>
        /// A new secret: 32 random bytes, in Base64url.
        /// </summary>
        public static String NewSecret()

            => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

        /// <summary>
        /// Whether the text may be a secret: 32 to 256 printable ASCII characters, no spaces.
        /// </summary>
        public static Boolean IsSecret(String? Text)

            => Text is { Length: >= 32 and <= 256 } && Text.All(c => c is > ' ' and < (Char) 127);

        #endregion

        #region (private) Replace(Peers) / Normalized(Url)

        private void Replace(IEnumerable<ReplicationPeer> Peers)
        {

            var sorted = Peers.OrderBy(peer => peer.Name, StringComparer.Ordinal).ToArray();

            if (FilePath is not null)
                JsonFile.Write(FilePath, new PeersFile([ .. sorted.Select(peer => new PeerRecord(peer.Name, peer.Url.ToString(), peer.Secret, peer.Certificate)) ]));

            peers = sorted;

        }

        /// <summary>
        /// The URL with a '/' at its end, so that "api/v1/..." can be put after it.
        /// </summary>
        private static Uri Normalized(Uri Url)

            => Url.AbsolutePath.EndsWith('/')
                   ? Url
                   : new Uri(Url.ToString() + "/");

        #endregion

    }

}
