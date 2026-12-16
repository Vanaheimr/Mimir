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

using System.Diagnostics.CodeAnalysis;

using org.GraphDefined.Vanaheimr.Hermod.HTTP;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// One login: its name, its password as a hash, the groups it is in, and
    /// how much it may keep.
    /// </summary>
    /// <param name="Login">Its name - also the name of its private directory.</param>
    /// <param name="Password">Its password, as PBKDF2 hash; null for a login that cannot sign in with one.</param>
    /// <param name="Groups">The groups it is in, without the '@'.</param>
    /// <param name="Created">When it was made.</param>
    /// <param name="Quota">How many bytes it may keep in its private directory; null for as many as the disk holds.</param>
    public sealed record Account(String                 Login,
                                 SecurePassword?        Password,
                                 IReadOnlyList<String>  Groups,
                                 DateTimeOffset         Created,
                                 Int64?                 Quota   = null)
    {

        /// <summary>
        /// Whether the login is in the given group.
        /// </summary>
        public Boolean IsIn(String Group)

            => Groups.Contains(Group, StringComparer.Ordinal);

    }


    /// <summary>
    /// The logins of a Mimir server, kept in a JSON file - users.json - that is
    /// written anew after every change.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The file is read once, when this is made; what is in memory is what
    /// counts from then on, and every change goes through here. A file edited
    /// by hand while the server runs is overwritten at the next change.
    /// </para>
    /// <para>
    /// Passwords are stored as Hermod's <see cref="SecurePassword"/> - PBKDF2
    /// with HMAC-SHA256 and 600,000 iterations, in PHC notation - and never
    /// anywhere as they were typed.
    /// </para>
    /// </remarks>
    public sealed class Accounts
    {

        #region (private records) The file

        private sealed record AccountsFile(List<AccountRecord> Accounts);

        private sealed record AccountRecord(String         Login,
                                            String?        Password,
                                            List<String>?  Groups,
                                            DateTimeOffset Created,
                                            Int64?         Quota   = null);

        #endregion

        #region Data

        /// <summary>
        /// The longest login and group name.
        /// </summary>
        public const Int32 MaxNameLength = 32;

        /// <summary>
        /// The fewest characters a password has: twelve. A server on the
        /// Internet is guessed at by everybody, and its brake on guessing only
        /// slows one address down - against many it is the length.
        /// </summary>
        public const Int32 MinPasswordLength = 12;

        /// <summary>
        /// A hash to verify against when there is no login of the given name,
        /// so that an unknown name takes as long to refuse as a wrong password.
        /// </summary>
        private static readonly Lazy<SecurePassword> nobody = new (() => SecurePassword.Create(Guid.NewGuid().ToString()));

        private readonly Lock                        padlock   = new();
        private          IReadOnlyList<Account>      accounts;

        #endregion

        #region Properties

        /// <summary>
        /// The file the logins are kept in; null for logins only in memory.
        /// </summary>
        public String?                 FilePath    { get; }

        /// <summary>
        /// Every login, sorted by name.
        /// </summary>
        public IReadOnlyList<Account>  All
            => accounts;

        /// <summary>
        /// The number of logins.
        /// </summary>
        public Int32                   Count
            => accounts.Count;

        #endregion

        #region Events

        /// <summary>
        /// A login was added, changed - its password, its groups - or removed:
        /// its name, once the change is saved. Raised outside the lock, so that
        /// a handler may ask this again; what it finds is the state after the
        /// change. Whoever keeps a login signed in for longer than one request
        /// - a session over SSH - checks it again here.
        /// </summary>
        public event Action<String>?   Changed;

        #endregion

        #region Constructor(s)

        /// <summary>
        /// The logins in the given file - none, where there is no file yet.
        /// </summary>
        /// <param name="FilePath">The file; null to keep the logins in memory only.</param>
        public Accounts(String? FilePath)
        {

            this.FilePath = FilePath is not null
                                ? Path.GetFullPath(FilePath)
                                : null;

            var file = this.FilePath is not null
                           ? JsonFile.Read<AccountsFile>(this.FilePath)
                           : null;

            accounts = Sorted((file?.Accounts ?? []).Select(record => {

                           if (!IsName(record.Login, out var problem))
                               throw new InvalidDataException($"'{FilePath}': {problem}");

                           SecurePassword? password = record.Password is not null
                                                          ? SecurePassword.TryParse(record.Password)
                                                                ?? throw new InvalidDataException($"'{FilePath}': the password of '{record.Login}' is no PHC hash.")
                                                          : null;

                           if (record.Quota is < 0)
                               throw new InvalidDataException($"'{FilePath}': the quota of '{record.Login}' is less than nothing.");

                           return new Account(record.Login, password, record.Groups ?? [], record.Created, record.Quota);

                       }));

        }

        #endregion


        #region (static) IsName(Name, out Problem)

        /// <summary>
        /// Whether a login or a group may have the given name: 1 to 32 of the
        /// lower-case letters a to z, the digits, '.', '-' and '_', beginning
        /// with a letter or a digit.
        /// </summary>
        /// <remarks>
        /// Narrow on purpose: a login is the name of a directory on the server's
        /// disk, a part of URLs and of SFTP user names, and appears in logs, and
        /// in all of those a name that needs no quoting is one less thing to get
        /// wrong.
        /// </remarks>
        public static Boolean IsName(String?                           Name,
                                     [NotNullWhen(false)] out String?  Problem)
        {

            Problem = Name switch {

                null or ""
                    => "A name cannot be empty.",

                { Length: > MaxNameLength }
                    => $"'{Name}' is longer than {MaxNameLength} characters.",

                _ when !Char.IsAsciiLetterLower(Name[0]) && !Char.IsAsciiDigit(Name[0])
                    => $"'{Name}' has to begin with a lower-case letter or a digit.",

                _ when Name.Any(c => !Char.IsAsciiLetterLower(c) && !Char.IsAsciiDigit(c) && c is not '.' and not '-' and not '_')
                    => $"'{Name}' may only have lower-case letters a-z, digits, '.', '-' and '_' in it.",

                _   => null

            };

            return Problem is null;

        }

        #endregion


        #region Find(Login)

        /// <summary>
        /// The login of the given name, or null.
        /// </summary>
        public Account? Find(String Login)

            => accounts.FirstOrDefault(account => account.Login == Login);

        #endregion

        #region Authenticate(Login, Password)

        /// <summary>
        /// The login, where the password is its password; null otherwise -
        /// after as long as it takes to check a password either way.
        /// </summary>
        public Account? Authenticate(String  Login,
                                     String  Password)
        {

            var account = Find(Login);

            if (account?.Password is not SecurePassword password || Password.Length == 0)
            {
                nobody.Value.Verify(Password.Length > 0 ? Password : "-");
                return null;
            }

            return password.Verify(Password)
                       ? account
                       : null;

        }

        #endregion

        #region Add(Login, Password, Groups)

        /// <summary>
        /// A new login.
        /// </summary>
        /// <param name="Login">Its name.</param>
        /// <param name="Password">Its password, of <see cref="MinPasswordLength"/> characters at least; null for one that cannot sign in with a password.</param>
        /// <param name="Groups">The groups it is in.</param>
        public Account Add(String                Login,
                           String?               Password,
                           IEnumerable<String>?  Groups = null)
        {

            if (!IsName(Login, out var problem))
                throw new ArgumentException(problem, nameof(Login));

            if (Password is not null && !IsPassword(Password, out var tooShort))
                throw new ArgumentException(tooShort, nameof(Password));

            var groups = CheckedGroups(Groups);

            Account account;

            lock (padlock)
            {

                if (Find(Login) is not null)
                    throw new ArgumentException($"There is a login '{Login}' already.", nameof(Login));

                account = new Account(Login,
                                          Password is not null ? SecurePassword.Create(Password) : (SecurePassword?) null,
                                          groups,
                                          DateTimeOffset.UtcNow);

                Replace([ .. accounts, account ]);

            }

            Raise(Login);

            return account;

        }

        #endregion

        #region SetPassword(Login, Password)

        /// <summary>
        /// A new password for the login; null for none.
        /// </summary>
        public Account SetPassword(String   Login,
                                   String?  Password)
        {

            if (Password is not null && !IsPassword(Password, out var tooShort))
                throw new ArgumentException(tooShort, nameof(Password));

            return Change(Login, account => account with {
                                                Password = Password is not null ? SecurePassword.Create(Password) : (SecurePassword?) null
                                            });

        }

        #endregion

        #region (static) IsPassword(Password, out Problem)

        /// <summary>
        /// Whether the text may be a new password: <see cref="MinPasswordLength"/>
        /// characters at least, counted as people count them - an emoji is one.
        /// What a login has already is not asked again.
        /// </summary>
        /// <param name="Password">The password.</param>
        /// <param name="Problem">Why not, without the password itself.</param>
        public static Boolean IsPassword(String                                           Password,
                                         [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out String?  Problem)
        {

            var length = new System.Globalization.StringInfo(Password).LengthInTextElements;

            Problem = length < MinPasswordLength
                          ? $"A password has {MinPasswordLength} characters at least; this one has {length}."
                          : null;

            return Problem is null;

        }

        #endregion

        #region SetGroups(Login, Groups)

        /// <summary>
        /// The groups the login is in, from now on.
        /// </summary>
        public Account SetGroups(String               Login,
                                 IEnumerable<String>  Groups)
        {

            var groups = CheckedGroups(Groups);

            return Change(Login, account => account with { Groups = groups });

        }

        #endregion

        #region SetQuota(Login, Quota)

        /// <summary>
        /// How many bytes the login may keep in its private directory from now
        /// on; null for as many as the disk holds. What it keeps already stays,
        /// also where it is more: only what would add to it is refused.
        /// </summary>
        public Account SetQuota(String  Login,
                                Int64?  Quota)
        {

            if (Quota is < 0)
                throw new ArgumentOutOfRangeException(nameof(Quota), "A quota cannot be less than nothing.");

            return Change(Login, account => account with { Quota = Quota });

        }

        #endregion

        #region Remove(Login)

        /// <summary>
        /// The login gone; whether there was one. Its private directory stays
        /// on the disk.
        /// </summary>
        public Boolean Remove(String Login)
        {

            lock (padlock)
            {

                if (Find(Login) is null)
                    return false;

                Replace([ .. accounts.Where(account => account.Login != Login) ]);

            }

            Raise(Login);

            return true;

        }

        #endregion


        #region (internal) DocumentOf(Login) / PutDocument(Login, Document)

        /// <summary>
        /// The login as the JSON the replication sends to the other servers -
        /// its password as the hash it is kept as - or null where there is none.
        /// </summary>
        internal String? DocumentOf(String Login)

            => Find(Login) is Account account
                   ? System.Text.Json.JsonSerializer.Serialize(RecordOf(account), JsonFile.Compact)
                   : null;

        /// <summary>
        /// The login as another server has it now - or, with null, removed.
        /// </summary>
        internal void PutDocument(String   Login,
                                  String?  Document)
        {

            if (!IsName(Login, out var problem))
                throw new InvalidDataException(problem);

            Account? account = null;

            if (Document is not null)
            {

                var record = System.Text.Json.JsonSerializer.Deserialize<AccountRecord>(Document, JsonFile.Compact)
                                 ?? throw new InvalidDataException($"No login in '{Document}'.");

                if (record.Login != Login)
                    throw new InvalidDataException($"The document of '{Login}' is the one of '{record.Login}'.");

                account = new Account(Login,
                                      record.Password is not null
                                          ? SecurePassword.TryParse(record.Password) ?? throw new InvalidDataException($"The password of '{Login}' is no PHC hash.")
                                          : null,
                                      CheckedGroups(record.Groups),
                                      record.Created,
                                      record.Quota is >= 0 ? record.Quota : null);

            }

            lock (padlock)
            {
                Replace([ .. accounts.Where(other => other.Login != Login), .. account is not null ? [ account ] : Array.Empty<Account>() ]);
            }

            Raise(Login);

        }

        private static AccountRecord RecordOf(Account Account)

            => new (Account.Login,
                    Account.Password?.ToString(),
                    [ .. Account.Groups ],
                    Account.Created,
                    Account.Quota);

        #endregion


        #region (private) Change(Login, Changed)

        private Account Change(String                 Login,
                               Func<Account, Account> Changed)
        {

            Account changed;

            lock (padlock)
            {

                var account = Find(Login) ?? throw new ArgumentException($"There is no login '{Login}'.", nameof(Login));

                changed = Changed(account);

                Replace([ .. accounts.Where(other => other.Login != Login), changed ]);

            }

            Raise(Login);

            return changed;

        }

        #endregion

        #region (private) Raise(Login)

        /// <summary>
        /// Tell every handler of <see cref="Changed"/>; one that throws keeps
        /// neither the change nor the other handlers from happening.
        /// </summary>
        private void Raise(String Login)
        {

            foreach (var handler in Changed?.GetInvocationList().Cast<Action<String>>() ?? [])
            {
                try
                {
                    handler(Login);
                }
                catch
                {
                    // The change is made and saved; a handler that failed is its own problem.
                }
            }

        }

        #endregion

        #region (private) Replace(Accounts)

        /// <summary>
        /// The file first, then memory: a change that cannot be saved is not made.
        /// </summary>
        private void Replace(IEnumerable<Account> Accounts)
        {

            var sorted = Sorted(Accounts);

            if (FilePath is not null)
                JsonFile.Write(FilePath,
                               new AccountsFile([ .. sorted.Select(RecordOf) ]));

            accounts = sorted;

        }

        #endregion

        #region (private static) Sorted(Accounts) / CheckedGroups(Groups)

        private static IReadOnlyList<Account> Sorted(IEnumerable<Account> Accounts)

            => [ .. Accounts.OrderBy(account => account.Login, StringComparer.Ordinal) ];

        private static IReadOnlyList<String> CheckedGroups(IEnumerable<String>? Groups)
        {

            var groups = (Groups ?? []).Select(group => group.TrimStart('@')).
                                        Distinct(StringComparer.Ordinal).
                                        Order(StringComparer.Ordinal).
                                        ToArray();

            foreach (var group in groups)
            {
                if (!IsName(group, out var problem))
                    throw new ArgumentException(problem, nameof(Groups));
            }

            return groups;

        }

        #endregion

    }

}
