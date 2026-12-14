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

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// The content of an upload, read on its way to the disk: counted, so
    /// that it stops where it would not fit any more, and hashed, so that
    /// its SHA-256 is known once it is written - without reading it twice.
    /// </summary>
    internal sealed class ContentStream(Stream               Inner,
                                        Int64?               Limit,
                                        Func<Int64, Exception>  TooMuch) : Stream
    {

        #region Data

        private readonly IncrementalHash  hash  = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private          String?          sha256;

        #endregion

        #region Properties

        /// <summary>
        /// How many bytes were read.
        /// </summary>
        public Int64    Count     { get; private set; }

        /// <summary>
        /// The SHA-256 of all that was read, as 64 lower-case hex digits -
        /// once the end was reached; null before.
        /// </summary>
        public String?  Sha256
            => sha256;

        public override Boolean  CanRead   => true;
        public override Boolean  CanSeek   => false;
        public override Boolean  CanWrite  => false;
        public override Int64    Length    => throw new NotSupportedException();
        public override Int64    Position
        {
            get => Count;
            set => throw new NotSupportedException();
        }

        #endregion


        #region Read(...)

        public override Int32 Read(Byte[] Buffer, Int32 Offset, Int32 Count)

            => Took(Inner.Read(Buffer, Offset, Count), Buffer.AsSpan(Offset));

        public override Int32 Read(Span<Byte> Buffer)

            => Took(Inner.Read(Buffer), Buffer);

        public override async Task<Int32> ReadAsync(Byte[] Buffer, Int32 Offset, Int32 Count, CancellationToken CancellationToken)

            => Took(await Inner.ReadAsync(Buffer.AsMemory(Offset, Count), CancellationToken).ConfigureAwait(false), Buffer.AsSpan(Offset));

        public override async ValueTask<Int32> ReadAsync(Memory<Byte> Buffer, CancellationToken CancellationToken = default)

            => Took(await Inner.ReadAsync(Buffer, CancellationToken).ConfigureAwait(false), Buffer.Span);

        private Int32 Took(Int32               Read,
                           ReadOnlySpan<Byte>  Buffer)
        {

            if (Read == 0)
            {
                sha256 ??= Convert.ToHexStringLower(hash.GetHashAndReset());
                return 0;
            }

            Count += Read;

            if (Limit is Int64 limit && Count > limit)
                throw TooMuch(Count);

            hash.AppendData(Buffer[..Read]);

            return Read;

        }

        #endregion

        #region Not for a stream that is only read

        public override void   Flush()                                     { }
        public override Int64  Seek(Int64 Offset, SeekOrigin Origin)       => throw new NotSupportedException();
        public override void   SetLength(Int64 Value)                      => throw new NotSupportedException();
        public override void   Write(Byte[] Buffer, Int32 Offset, Int32 Count) => throw new NotSupportedException();

        #endregion

        #region Dispose(Disposing)

        /// <summary>
        /// The hash let go of; the inner stream is its owner's.
        /// </summary>
        protected override void Dispose(Boolean Disposing)
        {
            if (Disposing)
                hash.Dispose();
            base.Dispose(Disposing);
        }

        #endregion

    }

}
