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

using System.Security.Cryptography;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.SSH;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// The one-time password configurations of the logins: the shared secret
    /// a client makes its time-based one-time passwords of - Hermod's TOTP,
    /// 12 Base62 characters, HMAC-SHA256, good for 30 seconds - one JSON file
    /// per login, named after it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A login with one signs in to the API with "Authorization: TOTP" on
    /// every request, and over SSH with keyboard-interactive or the method
    /// totp@open.charging.cloud, which binds the token to the connection. What
    /// crosses the network is good for a minute and a half at most; the
    /// secret stays where it is kept.
    /// </para>
    /// <para>
    /// The secret is a key, not a hash of one, so the files are readable by
    /// the server's user alone. A file is read again at every sign-in.
    /// </para>
    /// </remarks>
    public sealed class TotpSecrets
    {

        #region Data

        /// <summary>
        /// The characters a generated secret is made of.
        /// </summary>
        public const String SecretAlphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

        /// <summary>
        /// How long a generated secret is: 32 Base62 characters, 190 bits.
        /// </summary>
        public const Int32  SecretLength   = 32;

        private readonly Lock padlock = new();

        #endregion

        #region Properties

        /// <summary>
        /// Where the files are; null for none - nobody signs in with a
        /// one-time password.
        /// </summary>
        public String?  Directory  { get; }

        #endregion

        #region Events

        /// <summary>
        /// A login was given a secret or lost it, through this: its name.
        /// </summary>
        public event Action<String>?  Changed;

        #endregion

        #region Constructor(s)

        /// <summary>
        /// The configurations in the given directory.
        /// </summary>
        /// <param name="Directory">Where the files are; null for none.</param>
        public TotpSecrets(String? Directory)
        {

            this.Directory = Directory is not null
                                 ? Path.GetFullPath(Directory)
                                 : null;

        }

        #endregion


        #region Of(Login)

        /// <summary>
        /// The configuration of the given login; null where it has none, or its
        /// file cannot be read as one.
        /// </summary>
        public TOTPConfig? Of(String Login)
        {

            if (DocumentOf(Login) is not String document)
                return null;

            try
            {
                return TOTPConfig.TryParse(JObject.Parse(document), out var config, out _)
                           ? config
                           : null;
            }
            catch (JsonException)
            {
                return null;
            }

        }

        #endregion

        #region LoginsWithSecrets()

        /// <summary>
        /// The logins that have a configuration, by name.
        /// </summary>
        public IReadOnlyList<String> LoginsWithSecrets()

            => Directory is not null && System.IO.Directory.Exists(Directory)
                   ? [ .. System.IO.Directory.EnumerateFiles(Directory, "*.json").
                                              Select(Path.GetFileNameWithoutExtension).
                                              OfType<String>().
                                              Where (login => Accounts.IsName(login, out _)).
                                              Order (StringComparer.Ordinal) ]
                   : [];

        #endregion

        #region Generate(Login)

        /// <summary>
        /// A new random secret for the login, in place of the one it had - with
        /// Hermod's defaults for everything else.
        /// </summary>
        public TOTPConfig Generate(String Login)
        {

            if (Directory is null)
                throw new InvalidOperationException("This server keeps no one-time password secrets.");

            if (!Accounts.IsName(Login, out var problem))
                throw new ArgumentException(problem, nameof(Login));

            var config = new TOTPConfig(RandomNumberGenerator.GetString(SecretAlphabet, SecretLength));

            PutDocument(Login, config.ToJSON().ToString(Formatting.Indented));

            return config;

        }

        #endregion

        #region Remove(Login)

        /// <summary>
        /// The login's configuration gone; whether it had one.
        /// </summary>
        public Boolean Remove(String Login)
        {

            if (FileOf(Login) is not String file || !File.Exists(file))
                return false;

            PutDocument(Login, null);

            return true;

        }

        #endregion

        #region Verify(Login, Totp)

        /// <summary>
        /// Whether the one-time password is the login's, now or a slot before
        /// or after - unbound, as over HTTP and keyboard-interactive.
        /// </summary>
        public Boolean Verify(String  Login,
                              String  Totp)

            => Of(Login) is TOTPConfig config &&
               config.TLSChannelBinding != true &&
               HermodTotpKeyboardInteractive.Verify(config, Totp);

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
        /// Readable by the server's user alone.
        /// </summary>
        internal void PutDocument(String   Login,
                                  String?  Document)
        {

            if (FileOf(Login) is not String file)
                return;

            lock (padlock)
            {

                if (Document is null)
                {
                    if (File.Exists(file))
                        File.Delete(file);
                }

                else
                {

                    System.IO.Directory.CreateDirectory(Directory!);

                    var temporary = file + ".tmp";

                    using (new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None)) { }

                    SshPrivateKeyFile.RestrictToOwner(temporary);
                    File.WriteAllText(temporary, Document);
                    File.Move(temporary, file, overwrite: true);

                }

            }

            try
            {
                Changed?.Invoke(Login);
            }
            catch
            {
                // Written; a handler that failed is its own problem.
            }

        }

        #endregion

        #region (private) FileOf(Login)

        private String? FileOf(String Login)

            => Directory is not null && Accounts.IsName(Login, out _)
                   ? Path.Combine(Directory, Login + ".json")
                   : null;

        #endregion

    }

}
