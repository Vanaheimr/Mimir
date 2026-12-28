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

using System.Collections.Concurrent;
using System.Security.Cryptography;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// An upload sent in pieces: a file of Mimir's own next to the one it is
    /// to become (<see cref="StagedWrite"/>), how much of it arrived, and the
    /// SHA-256 of that, hashed piece by piece.
    /// </summary>
    internal sealed class Upload : IAsyncDisposable
    {

        #region Data

        private readonly IncrementalHash  hash     = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly TimeProvider     clock;
        private readonly TimeSpan         idle;
        private          Int64            offset;
        private          String?          sha256;

        #endregion

        #region Properties

        public String         Id            { get; }
        public String         Login         { get; }
        public VirtualPath    Path          { get; }
        public StagedWrite    Staged        { get; }
        public Int64?         Length        { get; }
        public String?        Sha256        { get; }
        public Precondition?  Precondition  { get; }
        public Boolean        Overwrite     { get; }
        public DateTimeOffset? Modified     { get; }

        /// <summary>
        /// The letter box it comes through, by the id of its link; null for an
        /// upload of a login.
        /// </summary>
        public String?        Drop          { get; init; }

        /// <summary>
        /// What it is called to whoever sends it: its path - or, through a
        /// letter box, the name the visitor gave it, whatever it is here.
        /// </summary>
        public String         Shown         { get; init; }

        /// <summary>
        /// One piece at a time.
        /// </summary>
        public SemaphoreSlim  Busy          { get; } = new (1, 1);

        /// <summary>
        /// How many bytes arrived.
        /// </summary>
        public Int64          Offset
            => Interlocked.Read(ref offset);

        /// <summary>
        /// When it is given up, where nothing more arrives.
        /// </summary>
        public DateTimeOffset Expires       { get; private set; }

        /// <summary>
        /// Whether it is over: finished or given up.
        /// </summary>
        public Boolean        Done          { get; private set; }

        #endregion

        #region Constructor(s)

        public Upload(String         Id,
                      String         Login,
                      VirtualPath    Path,
                      StagedWrite    Staged,
                      Int64?         Length,
                      String?        Sha256,
                      Precondition?  Precondition,
                      Boolean        Overwrite,
                      DateTimeOffset? Modified,
                      TimeSpan       Idle,
                      TimeProvider   Clock)
        {

            this.Modified      = Modified;

            this.Id            = Id;
            this.Login         = Login;
            this.Path          = Path;
            this.Shown         = Path.ToString();
            this.Staged        = Staged;
            this.Length        = Length;
            this.Sha256        = Sha256;
            this.Precondition  = Precondition;
            this.Overwrite     = Overwrite;
            this.idle          = Idle;
            this.clock         = Clock;

            Touch();

        }

        #endregion


        #region Touch() / Appended(Bytes) / Finish()

        /// <summary>
        /// Something happened: it is given up only so long after now.
        /// </summary>
        public void Touch()

            => Expires = clock.GetUtcNow() + idle;

        /// <summary>
        /// These bytes arrived, and are in the file.
        /// </summary>
        public void Appended(ReadOnlySpan<Byte> Bytes)
        {
            hash.AppendData(Bytes);
            Interlocked.Add(ref offset, Bytes.Length);
        }

        /// <summary>
        /// The SHA-256 of all that arrived, as 64 lower-case hex digits; from
        /// now on nothing more may.
        /// </summary>
        public String Finish()

            => sha256 ??= Convert.ToHexStringLower(hash.GetHashAndReset());

        #endregion

        #region DisposeAsync()

        /// <summary>
        /// Over: the file of its own thrown away, where it did not become the file.
        /// </summary>
        public async ValueTask DisposeAsync()
        {

            if (Done)
                return;

            Done = true;

            await Staged.DisposeAsync().ConfigureAwait(false);
            hash.Dispose();

        }

        #endregion

    }


    /// <summary>
    /// The uploads going on, sent in pieces - each given up once nothing more
    /// arrived for it for a while, and all of them when the server stops.
    /// </summary>
    internal sealed class UploadTable : IAsyncDisposable
    {

        #region Data

        private readonly ConcurrentDictionary<String, Upload>  uploads  = new (StringComparer.Ordinal);
        private readonly TimeSpan                              idle;
        private readonly TimeProvider                          clock;
        private readonly ITimer                                sweeper;

        #endregion

        #region Properties

        /// <summary>
        /// How many uploads are going on.
        /// </summary>
        public Int32 Count
            => uploads.Count;

        #endregion

        #region Constructor(s)

        public UploadTable(TimeSpan       Idle,
                           TimeProvider?  Clock)
        {

            this.idle     = Idle;
            this.clock    = Clock ?? TimeProvider.System;

            var every     = TimeSpan.FromTicks(Math.Clamp(Idle.Ticks / 4, TimeSpan.FromSeconds(1).Ticks, TimeSpan.FromMinutes(10).Ticks));

            this.sweeper  = this.clock.CreateTimer(_ => _ = Sweep(), null, every, every);

        }

        #endregion


        #region Add(...) / Find(Id) / CountOf(Login) / Remove(Upload)

        public Upload Add(String         Login,
                          VirtualPath    Path,
                          StagedWrite    Staged,
                          Int64?         Length,
                          String?        Sha256,
                          Precondition?  Precondition,
                          Boolean        Overwrite,
                          DateTimeOffset? Modified = null,
                          String?        Drop      = null,
                          String?        Shown     = null)
        {

            var upload = new Upload(Base64Url(RandomNumberGenerator.GetBytes(18)),
                                    Login, Path, Staged, Length, Sha256, Precondition, Overwrite, Modified,
                                    idle, clock) {
                             Drop   = Drop,
                             Shown  = Shown ?? Path.ToString()
                         };

            uploads[upload.Id] = upload;

            return upload;

        }

        public Upload? Find(String Id)

            => uploads.TryGetValue(Id, out var upload) && !upload.Done && upload.Expires > clock.GetUtcNow()
                   ? upload
                   : null;

        public Int32 CountOf(String Login)

            => uploads.Values.Count(upload => upload.Login == Login && upload.Drop is null && !upload.Done);

        /// <summary>
        /// The uploads going on through the letter box of the given id.
        /// </summary>
        public IReadOnlyList<Upload> Through(String Drop)

            => [ .. uploads.Values.Where(upload => upload.Drop == Drop && !upload.Done) ];

        /// <summary>
        /// Whether an upload that is to become this file is going on.
        /// </summary>
        public Boolean IsTaken(VirtualPath Path)

            => uploads.Values.Any(upload => upload.Path == Path && !upload.Done);

        public async ValueTask Remove(Upload Upload)
        {
            uploads.TryRemove(Upload.Id, out _);
            await Upload.DisposeAsync().ConfigureAwait(false);
        }

        #endregion

        #region (private) Sweep()

        /// <summary>
        /// The uploads nobody sent anything for since long given up - not one a
        /// piece is arriving for right now.
        /// </summary>
        private async Task Sweep()
        {

            var now = clock.GetUtcNow();

            foreach (var upload in uploads.Values)
            {

                if (upload.Expires > now || !upload.Busy.Wait(0))
                    continue;

                try
                {
                    await Remove(upload).ConfigureAwait(false);
                }
                catch
                {
                    // A file that could not be removed is a leftover nobody sees.
                }
                finally
                {
                    upload.Busy.Release();
                }

            }

        }

        #endregion

        #region (private static) Base64Url(Bytes)

        private static String Base64Url(Byte[] Bytes)

            => Convert.ToBase64String(Bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

        #endregion

        #region DisposeAsync()

        public async ValueTask DisposeAsync()
        {

            await sweeper.DisposeAsync().ConfigureAwait(false);

            foreach (var upload in uploads.Values)
            {
                try
                {
                    await Remove(upload).ConfigureAwait(false);
                }
                catch
                {
                }
            }

        }

        #endregion

    }

}
