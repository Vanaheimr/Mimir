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

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir.SyncClient
{

    /// <summary>
    /// An SSH key a client signs in with in place of a password: one the
    /// login has on the servers, as for SFTP. What signs is up to the
    /// program - a key file, an agent - so that this library needs no SSH.
    /// </summary>
    /// <remarks>
    /// The server gives a challenge, and the key signs
    /// <see cref="SignInData"/> of it as OpenSSH's SSHSIG does, in the
    /// namespace <see cref="Namespace"/>: what ssh-keygen -Y sign makes of the
    /// same message.
    /// </remarks>
    public abstract class SyncKey
    {

        #region Data

        /// <summary>
        /// What a signature for a sign-in is made for - as the servers have it.
        /// </summary>
        public const String Namespace = "mimir-sign-in@graphdefined.com";

        #endregion

        #region Properties

        /// <summary>
        /// The public key, as the SSH wire blob.
        /// </summary>
        public abstract Byte[]  PublicKeyBlob  { get; }

        /// <summary>
        /// The public key as an authorized_keys line has it, without comment.
        /// </summary>
        public String PublicKey
            => $"{KeyType} {Convert.ToBase64String(PublicKeyBlob)}";

        /// <summary>
        /// The type of the key - ssh-ed25519, ecdsa-sha2-nistp256, ssh-rsa.
        /// </summary>
        public String KeyType
        {
            get
            {
                var blob   = PublicKeyBlob;
                var length = (Int32) BinaryPrimitives.ReadUInt32BigEndian(blob);
                return Encoding.ASCII.GetString(blob, 4, length);
            }
        }

        /// <summary>
        /// The fingerprint, as ssh-keygen -l shows it: SHA256:...
        /// </summary>
        public String Fingerprint
            => "SHA256:" + Convert.ToBase64String(SHA256.HashData(PublicKeyBlob)).TrimEnd('=');

        #endregion


        #region SignAsync(Data, CancellationToken)

        /// <summary>
        /// The SSH signature blob of the given data, made with the key.
        /// </summary>
        public abstract Task<Byte[]> SignAsync(Byte[]             Data,
                                               CancellationToken  CancellationToken);

        #endregion

        #region (static) SignInData(Login, Challenge)

        /// <summary>
        /// What is signed to sign in as the given login with the given
        /// challenge: the SSHSIG blob of OpenSSH's PROTOCOL.sshsig - the
        /// namespace <see cref="Namespace"/>, SHA-512 of the login, a line feed
        /// and the challenge.
        /// </summary>
        public static Byte[] SignInData(String  Login,
                                        String  Challenge)
        {

            var hash = SHA512.HashData(Encoding.UTF8.GetBytes($"{Login}\n{Challenge}"));

            using var data = new MemoryStream();

            data.Write("SSHSIG"u8);
            WriteString(data, Encoding.UTF8.GetBytes(Namespace));
            WriteString(data, []);
            WriteString(data, "sha512"u8);
            WriteString(data, hash);

            return data.ToArray();

            static void WriteString(Stream Stream, ReadOnlySpan<Byte> Value)
            {
                Span<Byte> length = stackalloc Byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(length, (UInt32) Value.Length);
                Stream.Write(length);
                Stream.Write(Value);
            }

        }

        #endregion

        public override String ToString()
            => $"{KeyType} {Fingerprint}";

    }

}
