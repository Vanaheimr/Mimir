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

using org.GraphDefined.Vanaheimr.Hermod.SSH;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// The SSH keys of the logins: one file per login, in the format of
    /// OpenSSH's authorized_keys, named after the login.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A file is read again at every sign-in, so a key added or removed by hand
    /// counts at once. Every option OpenSSH has for a line is honoured by
    /// Hermod's parser - from=, no-pty, restrict, expiry-time - or the line is
    /// refused, never half-honoured.
    /// </para>
    /// <para>
    /// A file here lets nobody in on its own: the login has to be one of
    /// <see cref="Accounts"/> as well. A login that is removed and made again
    /// under the same name finds its old keys, unless they went with it -
    /// <see cref="RemoveAll"/>.
    /// </para>
    /// </remarks>
    public sealed class SshKeys
    {

        #region Data

        /// <summary>
        /// One at a time at the files: the replication reads them in the
        /// background, and Windows refuses to write a file that is being read.
        /// </summary>
        private readonly Lock padlock = new();

        #endregion

        #region Properties

        /// <summary>
        /// Where the files are; null for no keys at all - a server that lets
        /// nobody in over SSH.
        /// </summary>
        public String?  Directory    { get; }

        #endregion

        #region Events

        /// <summary>
        /// A login was given a key or lost one, through this: its name. A file
        /// edited by hand is not seen until the next sign-in.
        /// </summary>
        public event Action<String>?  Changed;

        #endregion

        #region Constructor(s)

        /// <summary>
        /// The keys in the given directory.
        /// </summary>
        /// <param name="Directory">Where the files are; null for none.</param>
        public SshKeys(String? Directory)
        {

            this.Directory = Directory is not null
                                 ? Path.GetFullPath(Directory)
                                 : null;

        }

        #endregion


        #region Find(Login, PublicKeyBlob)

        /// <summary>
        /// The line of the login's file that lets the given key in now, or null.
        /// </summary>
        public AuthorizedKey? Find(String              Login,
                                   ReadOnlySpan<Byte>  PublicKeyBlob)
        {

            var now = DateTimeOffset.UtcNow;

            foreach (var entry in Of(Login))
                if (!entry.IsCertAuthority && entry.Matches(PublicKeyBlob) && entry.IsValidAt(now))
                    return entry;

            return null;

        }

        #endregion

        #region Of(Login)

        /// <summary>
        /// The keys of the given login; none for a name that cannot be a login.
        /// </summary>
        public IReadOnlyList<AuthorizedKey> Of(String Login)
        {

            if (FileOf(Login) is not String file || !File.Exists(file))
                return [];

            try
            {
                lock (padlock)
                    return File.Exists(file)
                               ? AuthorizedKeysFile.Parse(File.ReadAllText(file))
                               : [];
            }
            catch
            {
                return [];
            }

        }

        #endregion

        #region LoginsWithKeys()

        /// <summary>
        /// The logins that have at least one key, by name - whether or not they
        /// are logins still.
        /// </summary>
        public IReadOnlyList<String> LoginsWithKeys()

            => Directory is not null && System.IO.Directory.Exists(Directory)
                   ? [ .. System.IO.Directory.EnumerateFiles(Directory).
                                              Select(Path.GetFileName).
                                              OfType<String>().
                                              Where (login => Accounts.IsName(login, out _) && Of(login).Count > 0).
                                              Order (StringComparer.Ordinal) ]
                   : [];

        #endregion

        #region TryAuthorize(Login, Text, out Added, out Refused)

        /// <summary>
        /// Let the given login in with the keys in the given text - lines as an
        /// authorized_keys file has them, or the RFC 4716 block PuTTYgen saves.
        /// A key the login has already is not written twice.
        /// </summary>
        /// <param name="Login">The login.</param>
        /// <param name="Text">The public key(s).</param>
        /// <param name="Added">The fingerprints of the keys that were new.</param>
        /// <param name="Refused">Why not.</param>
        public Boolean TryAuthorize(String                            Login,
                                    String                            Text,
                                    out IReadOnlyList<String>         Added,
                                    [NotNullWhen(false)] out String?  Refused)
        {

            Added = [];

            if (Directory is null)
            {
                Refused = "This server keeps no SSH keys.";
                return false;
            }

            if (!Accounts.IsName(Login, out var problem))
            {
                Refused = problem;
                return false;
            }

            if (!TryRead(Text, out var lines, out Refused))
                return false;

            var known  = Of(Login);
            var added  = new List<String>();
            var write  = new List<String>();

            foreach (var line in lines)
            {

                AuthorizedKeysFile.TryParseLine(line, out var entry);

                if (entry is null || known.Any(key => key.Matches(entry.PublicKey.Blob)) || write.Contains(line))
                    continue;

                write.Add(line);
                added.Add(SshFingerprint.Sha256(entry.PublicKey.Blob));

            }

            if (write.Count > 0)
            {

                System.IO.Directory.CreateDirectory(Directory);

                lock (padlock)
                    File.AppendAllLines(FileOf(Login)!, write);

                Raise(Login);

            }

            Added = added;
            return true;

        }

        #endregion

        #region Remove(Login, Fingerprint)

        /// <summary>
        /// The key of the given SHA-256 fingerprint taken from the login - with
        /// or without the "SHA256:" in front; whether it had it. Comments and
        /// other lines of the file stay as they are.
        /// </summary>
        public Boolean Remove(String  Login,
                              String  Fingerprint)
        {

            if (FileOf(Login) is not String file || !File.Exists(file))
                return false;

            var wanted   = Fingerprint.StartsWith("SHA256:", StringComparison.Ordinal) ? Fingerprint : $"SHA256:{Fingerprint}";

            lock (padlock)
            {

                if (!File.Exists(file))
                    return false;

                var lines    = File.ReadAllLines(file);
                var kept     = lines.Where(line => !AuthorizedKeysFile.TryParseLine(line.Trim(), out var entry) ||
                                                   entry is null ||
                                                   SshFingerprint.Sha256(entry.PublicKey.Blob) != wanted).
                                     ToArray();

                if (kept.Length == lines.Length)
                    return false;

                File.WriteAllLines(file, kept);

            }

            Raise(Login);

            return true;

        }

        #endregion

        #region RemoveAll(Login)

        /// <summary>
        /// Every key of the login gone, with its file; how many there were.
        /// </summary>
        public Int32 RemoveAll(String Login)
        {

            if (FileOf(Login) is not String file || !File.Exists(file))
                return 0;

            var count = Of(Login).Count;

            lock (padlock)
                File.Delete(file);

            Raise(Login);

            return count;

        }

        #endregion


        #region (static) TryRead(Text, out Lines, out Refused)

        /// <summary>
        /// The keys in what somebody hands over, each as the line it is written
        /// to a file as.
        /// </summary>
        public static Boolean TryRead(String                                           Text,
                                      [NotNullWhen(true)]  out IReadOnlyList<String>?  Lines,
                                      [NotNullWhen(false)] out String?                 Refused)
        {

            Lines    = null;
            Refused  = null;

            if (Text.Contains("---- BEGIN SSH2 PUBLIC KEY ----", StringComparison.Ordinal))
            {
                try
                {
                    Lines = [ SshPublicKey.ParseRfc4716(Text).ToAuthorizedKeyLine() ];
                    return true;
                }
                catch (Exception problem)
                {
                    Refused = $"It is an RFC 4716 public key that could not be read: {problem.Message}";
                    return false;
                }
            }

            if (Text.Contains("PRIVATE KEY", StringComparison.Ordinal) || Text.StartsWith("PuTTY-User-Key-File", StringComparison.Ordinal))
            {
                Refused = "It is a private key. Only the public key goes here - the .pub file, or what PuTTYgen shows for an authorized_keys file.";
                return false;
            }

            var lines = new List<String>();

            foreach (var raw in Text.ReplaceLineEndings("\n").Split('\n'))
            {

                var line = raw.Trim();

                if (line.Length == 0 || line.StartsWith('#'))
                    continue;

                if (!AuthorizedKeysFile.TryParseLine(line, out _))
                {
                    Refused = $"'{(line.Length > 40 ? line[..40] + "..." : line)}' is no public key as an authorized_keys file has one.";
                    return false;
                }

                lines.Add(line);

            }

            if (lines.Count == 0)
            {
                Refused = "There is no public key in it.";
                return false;
            }

            Lines = lines;
            return true;

        }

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
                return File.Exists(file)
                           ? File.ReadAllText(file)
                           : null;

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
                    File.WriteAllText(temporary, Document);
                    File.Move(temporary, file, overwrite: true);

                }

            }

            Raise(Login);

        }

        #endregion


        #region (private) FileOf(Login) / Raise(Login)

        /// <summary>
        /// The login's file; null where there are no files, or the name cannot
        /// be a login - and so might lead out of the directory.
        /// </summary>
        private String? FileOf(String Login)

            => Directory is not null && Accounts.IsName(Login, out _)
                   ? Path.Combine(Directory, Login)
                   : null;

        private void Raise(String Login)
        {
            try
            {
                Changed?.Invoke(Login);
            }
            catch
            {
                // The keys are written; a handler that failed is its own problem.
            }
        }

        #endregion

    }

}
