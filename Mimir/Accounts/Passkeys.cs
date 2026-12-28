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

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Hermod.Passkeys;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// A passkey of a login.
    /// </summary>
    /// <param name="Passkey">The passkey: its id, its public key, its name.</param>
    /// <param name="Domain">The domain it is for - WebAuthn's relying party id: a browser offers it there and nowhere else.</param>
    public sealed record LoginPasskey(Passkey  Passkey,
                                      String   Domain);


    /// <summary>
    /// The passkeys of the logins, to sign in to the frontend with instead of a
    /// password - one JSON file per login, named after it.
    /// </summary>
    /// <remarks>
    /// Only public keys are kept: the file lets nobody in who reads it, but
    /// whoever could write it would. It is readable by the server's user alone
    /// all the same, and read again at every sign-in.
    /// </remarks>
    public sealed class Passkeys
    {

        #region Data

        /// <summary>
        /// How many passkeys a login may have.
        /// </summary>
        public const Int32 MaxPerLogin = 20;

        private readonly Lock padlock = new();

        #endregion

        #region Properties

        /// <summary>
        /// Where the files are; null for none - nobody signs in with a passkey.
        /// </summary>
        public String?  Directory  { get; }

        #endregion

        #region Events

        /// <summary>
        /// A login was given a passkey, lost or used one: its name.
        /// </summary>
        public event Action<String>?  Changed;

        #endregion

        #region Constructor(s)

        /// <summary>
        /// The passkeys in the given directory.
        /// </summary>
        /// <param name="Directory">Where the files are; null for none.</param>
        public Passkeys(String? Directory)
        {

            this.Directory = Directory is not null
                                 ? Path.GetFullPath(Directory)
                                 : null;

        }

        #endregion


        #region Of(Login) / Find(Login, Id)

        /// <summary>
        /// The passkeys of the login, the oldest first.
        /// </summary>
        public IReadOnlyList<LoginPasskey> Of(String Login)

            => Parse(DocumentOf(Login));

        /// <summary>
        /// The passkey of the login with the given id, or null.
        /// </summary>
        public LoginPasskey? Find(String  Login,
                                  String  Id)

            => Of(Login).FirstOrDefault(passkey => passkey.Passkey.Id == Id);

        #endregion

        #region Add(Login, Passkey) / Remove(Login, Id) / RemoveAll(Login)

        /// <summary>
        /// Another passkey for the login.
        /// </summary>
        public void Add(String        Login,
                        LoginPasskey  Passkey)

            => Change(Login, passkeys => {

                   if (passkeys.Count >= MaxPerLogin)
                       throw new ArgumentException($"'{Login}' has {MaxPerLogin} passkeys already: remove one first.");

                   if (passkeys.Any(other => other.Passkey.Id == Passkey.Passkey.Id))
                       throw new ArgumentException("The login has this passkey already.");

                   return [ .. passkeys, Passkey ];

               });

        /// <summary>
        /// The passkey gone; whether the login had it.
        /// </summary>
        public Boolean Remove(String  Login,
                              String  Id)

            => Change(Login, passkeys => passkeys.Any(passkey => passkey.Passkey.Id == Id)
                                             ? [ .. passkeys.Where(passkey => passkey.Passkey.Id != Id) ]
                                             : null);

        /// <summary>
        /// Every passkey of the login gone: how many there were.
        /// </summary>
        public Int32 RemoveAll(String Login)
        {

            var count = 0;

            Change(Login, passkeys => {
                              count = passkeys.Count;
                              return count > 0 ? [] : null;
                          });

            return count;

        }

        #endregion

        #region (internal) Used(Login, Id, SignCount, BackedUp, Now)

        /// <summary>
        /// The passkey signed the login in. Kept where its counter moved - one
        /// that does not leave the device counts, one that is synced stays at
        /// zero - and otherwise once a day, since every change is one the other
        /// servers are told of.
        /// </summary>
        internal void Used(String          Login,
                           String          Id,
                           UInt32          SignCount,
                           Boolean         BackedUp,
                           DateTimeOffset  Now)

            => Change(Login, passkeys => {

                   var used = passkeys.FirstOrDefault(passkey => passkey.Passkey.Id == Id);

                   if (used is null ||
                       (used.Passkey.SignCount == SignCount && used.Passkey.LastUsedAt?.UtcDateTime.Date == Now.UtcDateTime.Date))
                       return null;

                   return [ .. passkeys.Select(passkey => ReferenceEquals(passkey, used)
                                                              ? used with { Passkey = used.Passkey with { SignCount = SignCount, BackedUp = BackedUp, LastUsedAt = Now } }
                                                              : passkey) ];

               });

        #endregion


        #region (internal) DocumentOf(Login) / PutDocument(Login, Document)

        /// <summary>
        /// The login's file as it is - for the replication - or null where it has none.
        /// </summary>
        internal String? DocumentOf(String Login)
        {

            if (FileOf(Login) is not String file)
                return null;

            lock (padlock)
            {
                try
                {
                    return File.Exists(file)
                               ? File.ReadAllText(file)
                               : null;
                }
                catch (IOException)
                {
                    return null;
                }
            }

        }

        /// <summary>
        /// The login's file as another server has it now - or, with null, gone.
        /// </summary>
        internal void PutDocument(String   Login,
                                  String?  Document)
        {

            if (FileOf(Login) is not String file)
                return;

            lock (padlock)
                Write(file, Document);

            Raise(Login);

        }

        #endregion

        #region (private) Change(Login, Changed) / Write(File, Document) / Raise(Login)

        private Boolean Change(String                                                           Login,
                               Func<IReadOnlyList<LoginPasskey>, IReadOnlyList<LoginPasskey>?>  Changed)
        {

            if (FileOf(Login) is not String file)
                return false;

            lock (padlock)
            {

                if (Changed(Of(Login)) is not IReadOnlyList<LoginPasskey> passkeys)
                    return false;

                Write(file, passkeys.Count == 0
                                ? null
                                : new JObject(new JProperty("passkeys", new JArray(passkeys.Select(passkey => {
                                      var json = passkey.Passkey.ToStorageJSON();
                                      json["domain"] = passkey.Domain;
                                      return json;
                                  })))).ToString(Formatting.Indented));

            }

            Raise(Login);

            return true;

        }

        private void Write(String   File,
                           String?  Document)
        {

            if (Document is null)
            {
                if (System.IO.File.Exists(File))
                    System.IO.File.Delete(File);
            }

            else
            {
                PrivateFiles.CreateDirectory(Directory!);
                PrivateFiles.Write(File, System.Text.Encoding.UTF8.GetBytes(Document));
            }

        }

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
                    // Written; a handler that failed is its own problem.
                }
            }
        }

        #endregion

        #region (private) FileOf(Login) / Parse(Document)

        private String? FileOf(String Login)

            => Directory is not null && Accounts.IsName(Login, out _)
                   ? Path.Combine(Directory, Login + ".json")
                   : null;

        /// <summary>
        /// The passkeys of a file; one that cannot be read as one is none.
        /// </summary>
        private static IReadOnlyList<LoginPasskey> Parse(String? Document)
        {

            if (Document is null)
                return [];

            try
            {

                // Times as they are written, not as the culture of this machine shows them.
                using var reader = new JsonTextReader(new StringReader(Document)) { DateParseHandling = DateParseHandling.None };

                return [ .. (JObject.Load(reader)["passkeys"] as JArray ?? []).
                                OfType<JObject>().
                                Select (json => (Read:   Passkey.TryParse(json, out var passkey, out _),
                                                 Passkey: passkey,
                                                 Domain:  json.Value<String>("domain"))).
                                Where  (entry => entry.Read && entry.Domain is not null).
                                Select (entry => new LoginPasskey(entry.Passkey!, entry.Domain!)).
                                OrderBy(entry => entry.Passkey.CreatedAt) ];

            }
            catch (JsonException)
            {
                return [];
            }

        }

        #endregion

    }

}
