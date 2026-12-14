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

using System.Globalization;
using System.Security.Cryptography;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// What happened to a file or directory.
    /// </summary>
    public enum ChangeKind
    {

        /// <summary>It is there now, and was not.</summary>
        Created,

        /// <summary>Its content changed, or its time of change.</summary>
        Changed,

        /// <summary>It is gone - a directory with all in it.</summary>
        Removed,

        /// <summary>It is somewhere else now - a directory with all in it.</summary>
        Moved,

        /// <summary>
        /// What the login sees changed as a whole - a mount came or went, a
        /// group was left, a grant given: everything is to be listed again.
        /// </summary>
        Rescan

    }


    /// <summary>
    /// One change, as the journal keeps it: in the storage it happened in,
    /// before anybody's view of it.
    /// </summary>
    internal sealed record JournalEntry(Int64           Sequence,
                                        DateTimeOffset  Time,
                                        ChangeKind      Kind,
                                        String?         Login,
                                        IStorage?       Storage,
                                        VirtualPath     Inside,
                                        VirtualPath?    From,
                                        StorageEntry?   Entry,
                                        String?         Sha256,
                                        String?         RescanFor);


    /// <summary>
    /// The changes made through Mimir - by every protocol - one after the
    /// other, each with its number: what a sync client asks for with "what
    /// changed since number n?".
    /// </summary>
    /// <remarks>
    /// <para>
    /// In memory, and only the last <see cref="Capacity"/> changes: a client
    /// that was away for longer, or asks with a number of an earlier run of
    /// the server - every run has an <see cref="Epoch"/> of its own - is told
    /// that it has to list everything again. So is it for whatever was
    /// changed behind Mimir's back, on the disk itself: that is in no journal.
    /// </para>
    /// <para>
    /// A cursor is "{epoch}-{number}": the place after the change with that
    /// number. Clients keep it as it is and do not look into it.
    /// </para>
    /// </remarks>
    public sealed class ChangeJournal
    {

        #region Data

        private readonly Lock                 padlock  = new();
        private readonly Queue<JournalEntry>  entries  = new();
        private          Int64                last;
        private          TaskCompletionSource next     = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TimeProvider         clock;

        #endregion

        #region Properties

        /// <summary>
        /// This run of the server: cursors of another one count for nothing.
        /// </summary>
        public String  Epoch     { get; }

        /// <summary>
        /// How many changes are kept.
        /// </summary>
        public Int32   Capacity  { get; }

        /// <summary>
        /// The cursor after the last change - where one who has seen
        /// everything up to now goes on from.
        /// </summary>
        public String  Cursor
        {
            get
            {
                lock (padlock)
                    return Format(last);
            }
        }

        /// <summary>
        /// The number of the last change.
        /// </summary>
        public Int64   Last
        {
            get
            {
                lock (padlock)
                    return last;
            }
        }

        #endregion

        #region Constructor(s)

        /// <summary>
        /// An empty journal, for a new run of the server.
        /// </summary>
        /// <param name="Capacity">How many changes are kept.</param>
        /// <param name="Clock">What time it is - the system's, but for tests.</param>
        public ChangeJournal(Int32          Capacity  = 10_000,
                             TimeProvider?  Clock     = null)
        {

            if (Capacity < 1)
                throw new ArgumentOutOfRangeException(nameof(Capacity), "A journal keeps one change at least.");

            this.Capacity  = Capacity;
            this.clock     = Clock ?? TimeProvider.System;
            this.Epoch     = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));

        }

        #endregion


        #region (internal) Record(Kind, Login, Storage, Inside, From = null, Entry = null, Sha256 = null)

        /// <summary>
        /// One more change, for everybody who waits for one.
        /// </summary>
        internal void Record(ChangeKind     Kind,
                             String?        Login,
                             IStorage       Storage,
                             VirtualPath    Inside,
                             VirtualPath?   From    = null,
                             StorageEntry?  Entry   = null,
                             String?        Sha256  = null)

            => Append(Kind, Login, Storage, Inside, From, Entry, Sha256, RescanFor: null);

        /// <summary>
        /// Everything to be listed again: for one login - its groups changed -
        /// or, with null, for everybody - the mounts changed.
        /// </summary>
        internal void RecordRescan(String? For)

            => Append(ChangeKind.Rescan, null, null, VirtualPath.Root, null, null, null, RescanFor: For ?? "");

        private void Append(ChangeKind     Kind,
                            String?        Login,
                            IStorage?      Storage,
                            VirtualPath    Inside,
                            VirtualPath?   From,
                            StorageEntry?  Entry,
                            String?        Sha256,
                            String?        RescanFor)
        {

            TaskCompletionSource woken;
            JournalEntry         entry;

            lock (padlock)
            {

                last++;

                entry = new JournalEntry(last, clock.GetUtcNow(), Kind, Login, Storage, Inside, From, Entry, Sha256, RescanFor);

                entries.Enqueue(entry);

                while (entries.Count > Capacity)
                    entries.Dequeue();

                woken = next;
                next  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            }

            woken.TrySetResult();

            try
            {
                Recorded?.Invoke(entry);
            }
            catch
            {
                // The change is recorded; a handler that failed is its own problem.
            }

        }

        /// <summary>
        /// A change was recorded - outside the lock. The replication listens.
        /// </summary>
        internal event Action<JournalEntry>? Recorded;

        #endregion

        #region (internal) Since(After, out Expired)

        /// <summary>
        /// The changes after the given number, oldest first; Expired where the
        /// journal no longer has all of them.
        /// </summary>
        internal IReadOnlyList<JournalEntry> Since(Int64        After,
                                                   out Boolean  Expired)
        {

            lock (padlock)
            {

                var first = entries.Count > 0 ? entries.Peek().Sequence : last + 1;

                Expired = After > last || After < first - 1;

                return Expired
                           ? []
                           : [ .. entries.Where(entry => entry.Sequence > After) ];

            }

        }

        #endregion

        #region (internal) WaitAsync(After, ...)

        /// <summary>
        /// Done once there is a change after the given number - at once, where
        /// there is one already.
        /// </summary>
        internal Task WaitAsync(Int64              After,
                                CancellationToken  CancellationToken)
        {

            Task waiting;

            lock (padlock)
            {

                if (last > After)
                    return Task.CompletedTask;

                waiting = next.Task;

            }

            return waiting.WaitAsync(CancellationToken);

        }

        #endregion

        #region Format(Sequence) / TryParse(Cursor, out Sequence)

        /// <summary>
        /// The cursor after the change with the given number.
        /// </summary>
        public String Format(Int64 Sequence)

            => $"{Epoch}-{Sequence.ToString(CultureInfo.InvariantCulture)}";

        /// <summary>
        /// Whether the text is a cursor at all - of this run of the server or
        /// another; Sequence is its number where it is one of this run, and -1
        /// where it is one of another.
        /// </summary>
        public Boolean TryParse(String?     Cursor,
                                out Int64   Sequence)
        {

            Sequence = -1;

            var dash = Cursor?.IndexOf('-') ?? -1;

            if (Cursor is null ||
                dash <= 0 ||
                !Int64.TryParse(Cursor.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var sequence))
                return false;

            if (Cursor[..dash] == Epoch)
                Sequence = sequence;

            return true;

        }

        #endregion

    }

}
