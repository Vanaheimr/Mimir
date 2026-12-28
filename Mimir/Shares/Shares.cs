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

using org.GraphDefined.Vanaheimr.Hermod.HTTP;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// What a link is for.
    /// </summary>
    public enum ShareKind
    {

        /// <summary>
        /// To read: whoever has it sees the file, or what is in the directory.
        /// </summary>
        Read,

        /// <summary>
        /// A letter box: whoever has it puts files into the directory, and sees
        /// nothing of what is in it - not even whether a name is taken.
        /// </summary>
        Drop

    }


    /// <summary>
    /// A link for somebody without a login: a file or a directory of a login,
    /// to read, for anybody who has the link - or a directory to put files into.
    /// </summary>
    /// <param name="Id">Its name, to list and remove it by - not the link, which cannot be had from it.</param>
    /// <param name="Login">The login whose file or directory it is, and as whom it is read.</param>
    /// <param name="Path">What it is, as that login sees it.</param>
    /// <param name="Created">When it was made.</param>
    /// <param name="Expires">When it stops working; null for never.</param>
    /// <param name="Password">The password it asks for, as PBKDF2 hash; null for none.</param>
    /// <param name="TokenHash">The SHA-256 of the token in the link, in hex: the link itself is kept nowhere.</param>
    /// <param name="Kind">What it is for.</param>
    /// <param name="Label">What a letter box says to its visitors, since it does not show the name of the directory; null for nothing.</param>
    /// <param name="MaxBytes">How many bytes may arrive through a letter box, all in all; null for as many as there is room for.</param>
    /// <param name="Received">How many bytes arrived through it, at this server.</param>
    public sealed record Share(String           Id,
                               String           Login,
                               VirtualPath      Path,
                               DateTimeOffset   Created,
                               DateTimeOffset?  Expires,
                               SecurePassword?  Password,
                               String           TokenHash,
                               ShareKind        Kind       = ShareKind.Read,
                               String?          Label      = null,
                               Int64?           MaxBytes   = null,
                               Int64            Received   = 0)
    {

        /// <summary>
        /// Whether it asks for a password.
        /// </summary>
        public Boolean HasPassword
            => Password is not null;

        /// <summary>
        /// Whether it has stopped working at the given time.
        /// </summary>
        public Boolean HasExpired(DateTimeOffset Now)
            => Expires is DateTimeOffset expires && expires <= Now;

    }


    /// <summary>
    /// The links of a Mimir server for people without a login, kept in a JSON
    /// file - shares.json - that is written anew after every change.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A share gives nothing a login does not have: it is read through the
    /// view of the login that made it, at the time it is read. A login that
    /// loses its access to a mount, or is removed, takes its shares of it
    /// along; a file moved away is not found under its share any more.
    /// </para>
    /// <para>
    /// The link carries 256 random bits. Only their SHA-256 is kept, like a
    /// password's hash: the file does not give the links away, and a link is
    /// shown once, when it is made. Its id is a part of that hash - enough to
    /// name it, and nothing to find the link with.
    /// </para>
    /// <para>
    /// Letter boxes are a list of their own in the file, and documents of
    /// their own in the replication: a server from before there were any
    /// would take one for a link to read, and show the directory.
    /// </para>
    /// </remarks>
    public sealed class Shares
    {

        #region (private records) The file

        private sealed record SharesFile(List<ShareRecord>   Shares,
                                         List<ShareRecord>?  Drops   = null);

        private sealed record ShareRecord(String           Id,
                                          String           Login,
                                          String           Path,
                                          DateTimeOffset   Created,
                                          DateTimeOffset?  Expires,
                                          String?          Password,
                                          String           TokenHash,
                                          String?          Label      = null,
                                          Int64?           MaxBytes   = null,
                                          Int64?           Received   = null);

        #endregion

        #region Data

        /// <summary>
        /// The length of an id, in hex digits of the token's hash.
        /// </summary>
        public const Int32 IdLength = 12;

        /// <summary>
        /// The longest text a letter box shows its visitors.
        /// </summary>
        public const Int32 MaxLabelLength = 200;

        private readonly Lock                    padlock  = new();
        private readonly TimeProvider            clock;
        private          IReadOnlyList<Share>    shares;

        #endregion

        #region Properties

        /// <summary>
        /// The file the shares are kept in; null for shares only in memory.
        /// </summary>
        public String?               FilePath    { get; }

        /// <summary>
        /// Every share, the newest first - those that have expired as well,
        /// until the next change takes them away.
        /// </summary>
        public IReadOnlyList<Share>  All
            => shares;

        /// <summary>
        /// The number of shares that work.
        /// </summary>
        public Int32                 Count
            => shares.Count(share => !share.HasExpired(clock.GetUtcNow()));

        #endregion

        #region Events

        /// <summary>
        /// A link was made or taken back: its id, once the change is saved.
        /// Links that expired are dropped at the next change, without a word.
        /// </summary>
        public event Action<String>? Changed;

        #endregion

        #region Constructor(s)

        /// <summary>
        /// The shares in the given file - none, where there is no file yet.
        /// </summary>
        /// <param name="FilePath">The file; null to keep the shares in memory only.</param>
        /// <param name="Clock">What time it is - the system's, but for tests.</param>
        public Shares(String?        FilePath,
                      TimeProvider?  Clock = null)
        {

            this.FilePath  = FilePath is not null
                                 ? System.IO.Path.GetFullPath(FilePath)
                                 : null;

            this.clock     = Clock ?? TimeProvider.System;

            var file       = this.FilePath is not null
                                 ? JsonFile.Read<SharesFile>(this.FilePath)
                                 : null;

            shares         = Sorted((file?.Shares ?? []).Select(record => (Record: record, Kind: ShareKind.Read)).
                             Concat((file?.Drops  ?? []).Select(record => (Record: record, Kind: ShareKind.Drop))).
                             Select(entry => {

                                 var (record, kind) = entry;

                                 if (!Accounts.IsName(record.Login, out var problem))
                                     throw new InvalidDataException($"'{FilePath}': {problem}");

                                 if (!VirtualPath.TryParse(record.Path, out var path, out problem))
                                     throw new InvalidDataException($"'{FilePath}': share {record.Id}: {problem}");

                                 if (record.TokenHash.Length != 64 || !record.TokenHash.All(Char.IsAsciiHexDigitLower))
                                     throw new InvalidDataException($"'{FilePath}': share {record.Id} has no SHA-256 of a token.");

                                 SecurePassword? password = record.Password is not null
                                                                ? SecurePassword.TryParse(record.Password)
                                                                      ?? throw new InvalidDataException($"'{FilePath}': the password of share {record.Id} is no PHC hash.")
                                                                : null;

                                 return new Share(record.TokenHash[..IdLength], record.Login, path, record.Created, record.Expires, password, record.TokenHash,
                                                  kind, record.Label, record.MaxBytes, record.Received ?? 0);

                             }));

        }

        #endregion


        #region Create(Login, Path, Expires = null, Password = null, Kind = Read, Label = null, MaxBytes = null)

        /// <summary>
        /// A new share, and the token of its link - which is not kept, and
        /// cannot be had again.
        /// </summary>
        /// <param name="Login">The login whose file or directory it is.</param>
        /// <param name="Path">What it is, as that login sees it.</param>
        /// <param name="Expires">When it stops working; null for never.</param>
        /// <param name="Password">The password it is to ask for; null or empty for none.</param>
        /// <param name="Kind">What it is for.</param>
        /// <param name="Label">What a letter box says to its visitors.</param>
        /// <param name="MaxBytes">How many bytes may arrive through a letter box, all in all.</param>
        public (Share Share, String Token) Create(String           Login,
                                                  VirtualPath      Path,
                                                  DateTimeOffset?  Expires   = null,
                                                  String?          Password  = null,
                                                  ShareKind        Kind      = ShareKind.Read,
                                                  String?          Label     = null,
                                                  Int64?           MaxBytes  = null)
        {

            if (Kind == ShareKind.Read && (Label is not null || MaxBytes is not null))
                throw new ArgumentException("A text and a limit are for letter boxes.", nameof(Kind));

            if (Label?.Length > MaxLabelLength)
                throw new ArgumentException($"The text has {MaxLabelLength} characters at most.", nameof(Label));

            if (MaxBytes is <= 0)
                throw new ArgumentException("A letter box that takes nothing is none.", nameof(MaxBytes));

            if (!Accounts.IsName(Login, out var problem))
                throw new ArgumentException(problem, nameof(Login));

            var now = clock.GetUtcNow();

            if (Expires is DateTimeOffset expires && expires <= now)
                throw new ArgumentException($"{expires:u} has passed already.", nameof(Expires));

            var token  = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
            var hash   = HashOf(token);

            var share  = new Share(hash[..IdLength],
                                   Login,
                                   Path,
                                   now,
                                   Expires,
                                   String.IsNullOrEmpty(Password) ? null : SecurePassword.Create(Password),
                                   hash,
                                   Kind,
                                   String.IsNullOrWhiteSpace(Label) ? null : Label.Trim(),
                                   MaxBytes);

            lock (padlock)
            {
                Replace([ .. Working(now), share ]);
            }

            Raise(share.Id);

            return (share, token);

        }

        #endregion

        #region Find(Token)

        /// <summary>
        /// The share the token of a link names, where it works; null otherwise -
        /// for a token that never was as for one whose share has expired.
        /// </summary>
        public Share? Find(String? Token)
        {

            if (String.IsNullOrEmpty(Token) || Token.Length > 64)
                return null;

            var hash   = HashOf(Token);
            var share  = shares.FirstOrDefault(share => share.Id == hash[..IdLength]);

            return share is not null &&
                   CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(share.TokenHash), Encoding.ASCII.GetBytes(hash)) &&
                   !share.HasExpired(clock.GetUtcNow())
                       ? share
                       : null;

        }

        #endregion

        #region Get(Id) / Of(Login)

        /// <summary>
        /// The share of the given id, or null.
        /// </summary>
        public Share? Get(String Id)

            => shares.FirstOrDefault(share => share.Id == Id);

        /// <summary>
        /// The shares of the given login, the newest first.
        /// </summary>
        public IReadOnlyList<Share> Of(String Login)

            => [ .. shares.Where(share => share.Login == Login) ];

        #endregion

        #region (internal) Arrived(Id, Bytes)

        /// <summary>
        /// So many bytes arrived through a letter box. Each server counts its
        /// own: the count is no change the others are told of.
        /// </summary>
        internal void Arrived(String  Id,
                              Int64   Bytes)
        {
            lock (padlock)
            {
                if (Get(Id) is Share share)
                    Replace([ .. shares.Where(other => other.Id != Id), share with { Received = share.Received + Bytes } ]);
            }
        }

        #endregion

        #region Remove(Id) / RemoveAll(Login)

        /// <summary>
        /// The share gone; whether there was one.
        /// </summary>
        public Boolean Remove(String Id)
        {

            lock (padlock)
            {

                if (Get(Id) is null)
                    return false;

                Replace(Working(clock.GetUtcNow()).Where(share => share.Id != Id));

            }

            Raise(Id);

            return true;

        }

        /// <summary>
        /// Every share of the login gone - when the login is: the number of them.
        /// </summary>
        public Int32 RemoveAll(String Login)
        {

            String[] removed;

            lock (padlock)
            {

                removed = [ .. shares.Where(share => share.Login == Login).Select(share => share.Id) ];

                if (removed.Length > 0)
                    Replace(Working(clock.GetUtcNow()).Where(share => share.Login != Login));

            }

            foreach (var id in removed)
                Raise(id);

            return removed.Length;

        }

        #endregion


        #region (internal) DocumentOf(Id, Kind) / PutDocument(Id, Document, Kind)

        /// <summary>
        /// The link as the JSON the replication sends to the other servers - or
        /// null where there is none of that kind.
        /// </summary>
        internal String? DocumentOf(String     Id,
                                    ShareKind  Kind)

            => Get(Id) is Share share && share.Kind == Kind
                   ? System.Text.Json.JsonSerializer.Serialize(RecordOf(share) with { Received = null }, JsonFile.Compact)
                   : null;

        /// <summary>
        /// The link as another server has it now - or, with null, taken back.
        /// </summary>
        internal void PutDocument(String     Id,
                                  String?    Document,
                                  ShareKind  Kind)
        {

            Share? share = null;

            if (Document is not null)
            {

                var record = System.Text.Json.JsonSerializer.Deserialize<ShareRecord>(Document, JsonFile.Compact)
                                 ?? throw new InvalidDataException($"No link in '{Document}'.");

                if (record.Id != Id || record.TokenHash.Length != 64 || !record.TokenHash.All(Char.IsAsciiHexDigitLower) || record.TokenHash[..IdLength] != Id ||
                    !Accounts.IsName(record.Login, out _) || !VirtualPath.TryParse(record.Path, out var path, out _))
                    throw new InvalidDataException($"'{Document}' is no link.");

                share = new Share(Id,
                                  record.Login,
                                  path,
                                  record.Created,
                                  record.Expires,
                                  record.Password is not null
                                      ? SecurePassword.TryParse(record.Password) ?? throw new InvalidDataException($"The password of the link {Id} is no PHC hash.")
                                      : null,
                                  record.TokenHash,
                                  Kind,
                                  record.Label is { Length: <= MaxLabelLength } ? record.Label : null,
                                  record.MaxBytes);

            }

            lock (padlock)
            {

                var known = Get(Id);

                if (share is null && known?.Kind != Kind)
                    return;

                Replace([ .. shares.Where(other => other.Id != Id), .. share is not null ? [ share with { Received = known?.Received ?? 0 } ] : Array.Empty<Share>() ]);

            }

            Raise(Id);

        }

        private static ShareRecord RecordOf(Share Share)

            => new (Share.Id,
                    Share.Login,
                    Share.Path.ToString(),
                    Share.Created,
                    Share.Expires,
                    Share.Password?.ToString(),
                    Share.TokenHash,
                    Share.Label,
                    Share.MaxBytes,
                    Share.Received > 0 ? Share.Received : null);

        private void Raise(String Id)
        {
            foreach (var handler in Changed?.GetInvocationList().Cast<Action<String>>() ?? [])
            {
                try
                {
                    handler(Id);
                }
                catch
                {
                    // The change is made and saved; a handler that failed is its own problem.
                }
            }
        }

        #endregion

        #region (private) Working(Now) / Replace(Shares)

        /// <summary>
        /// The shares without those that have expired: every change takes
        /// those along.
        /// </summary>
        private IEnumerable<Share> Working(DateTimeOffset Now)

            => shares.Where(share => !share.HasExpired(Now));

        /// <summary>
        /// The file first, then memory: a change that cannot be saved is not made.
        /// </summary>
        private void Replace(IEnumerable<Share> Shares)
        {

            var sorted = Sorted(Shares);

            if (FilePath is not null)
                JsonFile.Write(FilePath,
                               new SharesFile([ .. sorted.Where(share => share.Kind == ShareKind.Read).Select(RecordOf) ],
                                              sorted.Any(share => share.Kind == ShareKind.Drop)
                                                  ? [ .. sorted.Where(share => share.Kind == ShareKind.Drop).Select(RecordOf) ]
                                                  : null));

            shares = sorted;

        }

        #endregion

        #region (private static) Sorted(Shares) / HashOf(Token)

        private static IReadOnlyList<Share> Sorted(IEnumerable<Share> Shares)

            => [ .. Shares.OrderByDescending(share => share.Created).ThenBy(share => share.Id, StringComparer.Ordinal) ];

        private static String HashOf(String Token)

            => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Token)));

        #endregion

    }

}
