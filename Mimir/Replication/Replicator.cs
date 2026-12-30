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

using System.Net;
using System.Text.Json;
using System.Globalization;
using System.Net.Security;
using System.Net.Http.Headers;
using System.Threading.Channels;
using System.Security.Cryptography;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// Something whose files replicate: the private directory of a login, or
    /// a mount - the same on every server by its name, wherever its bytes are.
    /// </summary>
    /// <param name="Name">"home/alice", "mount/team".</param>
    /// <param name="Storage">Where its bytes are on this server.</param>
    /// <param name="Login">The login of a private directory; null for a mount.</param>
    public sealed record ReplicaRoot(String    Name,
                                     IStorage  Storage,
                                     String?   Login);


    /// <summary>
    /// How the replication from one peer goes.
    /// </summary>
    /// <param name="Name">The peer.</param>
    /// <param name="Url">Where it is.</param>
    /// <param name="NodeId">Its id, once it answered.</param>
    /// <param name="Cursor">The number of its last change this server has.</param>
    /// <param name="Behind">How many of its changes this server has not yet, as of its last answer.</param>
    /// <param name="LastContact">When it last answered.</param>
    /// <param name="LastError">Why its last answer failed; null where it did not.</param>
    /// <param name="Applied">How many of its changes were applied here since the start.</param>
    /// <param name="Conflicts">How many of them were made at the same time as one here.</param>
    public sealed record PeerStatus(String           Name,
                                    Uri              Url,
                                    String?          NodeId,
                                    Int64            Cursor,
                                    Int64            Behind,
                                    DateTimeOffset?  LastContact,
                                    String?          LastError,
                                    Int64            Applied,
                                    Int64            Conflicts);


    /// <summary>
    /// A change of a peer that cannot be applied now, but later: its content
    /// is not to be had, a disk is not there. The replication stops there and
    /// tries again.
    /// </summary>
    public sealed class ReplicationRetryException(String Message) : Exception(Message);


    /// <summary>
    /// Keeps this server and its peers alike: records what changes here,
    /// fetches what changed there, and applies it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every server keeps the state of everything it replicates in its
    /// <see cref="ReplicationLog"/>, each with a <see cref="VersionVector"/>.
    /// What changes here - through Mimir, which says so in its change journal,
    /// or behind its back, which the scan finds - is compared with the disk and
    /// gets a new version. Every peer is asked for its changes since the last
    /// one this server has, in a long poll; a change whose version follows the
    /// one here is applied, one whose version this server knows already is
    /// left alone, and one made at the same time as a change here is a
    /// conflict: the same choice on every server keeps one, and the other is
    /// kept beside it as a conflict copy.
    /// </para>
    /// <para>
    /// The disk is the truth: before a change of a peer is applied, the file
    /// it is about is compared with what the journal says of it, so that a
    /// change made here a moment ago is not overwritten unseen.
    /// </para>
    /// </remarks>
    public sealed class Replicator : IAsyncDisposable
    {

        #region (private records)

        private sealed record Work(ChangeKind?            Kind      = null,
                                   IStorage?              Storage   = null,
                                   VirtualPath            Inside    = default,
                                   VirtualPath?           From      = null,
                                   VirtualPath?           Document  = null,
                                   Boolean                Scan      = false,
                                   Boolean                Forget    = false,
                                   TaskCompletionSource?  Done      = null);

        private sealed record Cursor(String? Node, Int64 Sequence);

        private sealed record CursorsFile(List<CursorRecord> Cursors);

        private sealed record CursorRecord(String Peer, String? Node, Int64 Sequence);

        private sealed class PeerLoop
        {
            public required ReplicationPeer          Peer;
            public          CancellationTokenSource  Stop        = new();
            public          Task?                    Task;
            public          HttpClient?              Client;
            public          String?                  NodeId;
            public          Int64                    Behind;
            public          DateTimeOffset?          LastContact;
            public          String?                  LastError;
            public          Int64                    Applied;
            public          Int64                    Conflicts;

            /// <summary>Up to which change of this server the peer has everything: what it asked for the changes after.</summary>
            public          Int64                    Acknowledged;

            /// <summary>The same, when this server began to ask the peer for its changes - and then got all of them.</summary>
            public          Int64                    Settled;
        }

        private enum Outcome
        {
            Ignored,
            Applied,
            Merged,
            Conflict
        }

        #endregion

        #region Data

        /// <summary>
        /// The root of the configuration: logins, SSH keys, links.
        /// </summary>
        public const String ConfigRoot = "config";

        private static readonly AsyncLocal<Boolean>     applying    = new();
        private static readonly AsyncLocal<Boolean>     founding    = new();

        private readonly VirtualFileSystem              fileSystem;
        private readonly SshKeys                        sshKeys;

        /// <summary>
        /// Done once the first scan since this server started is: what was
        /// here before it replicated is recorded then, as founding.
        /// </summary>
        private readonly TaskCompletionSource           scanned     = new (TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// The SSH keys of the logins, which this replicates.
        /// </summary>
        public SshKeys Keys
            => sshKeys;

        private readonly TotpSecrets                    totp;
        private readonly Passkeys                       passkeys;

        /// <summary>
        /// The one-time password secrets of the logins, which this replicates.
        /// </summary>
        public TotpSecrets Totp
            => totp;

        /// <summary>
        /// The passkeys of the logins, which it replicates.
        /// </summary>
        public Passkeys Passkeys
            => passkeys;
        private readonly Shares                         shares;
        private readonly ILogger                        logger;
        private readonly TimeProvider                   clock;
        private readonly Channel<Work>                  work        = Channel.CreateUnbounded<Work>(new UnboundedChannelOptions { SingleReader = true });
        private readonly CancellationTokenSource        stop        = new();
        private readonly SemaphoreSlim                  documents   = new (1, 1);
        private readonly Lock                           padlock     = new();
        private readonly Dictionary<String, PeerLoop>   loops       = new (StringComparer.Ordinal);
        private readonly Dictionary<String, Cursor>     cursors     = new (StringComparer.Ordinal);
        private readonly String                         incoming;
        private          Task?                          worker;
        private          Task?                          scanner;
        private          Boolean                        background;
        private          DateTimeOffset                 nextForget  = DateTimeOffset.MinValue;
        private          String                         waitingFor  = "";

        private readonly Action<JournalEntry>           onRecorded;
        private readonly Action<String>                 onAccount;
        private readonly Action<String>                 onSshKeys;
        private readonly Action<String>                 onTotp;
        private readonly Action<String>                 onPasskeys;
        private readonly Action<String>                 onShare;
        private readonly Action                         onMounts;
        private readonly Action<String>                 onPeer;

        #endregion

        #region Properties

        /// <summary>
        /// What this server knows of everything it replicates.
        /// </summary>
        public ReplicationLog  Log            { get; }

        /// <summary>
        /// The servers it replicates with.
        /// </summary>
        public Peers           Peers          { get; }

        /// <summary>
        /// This server's id.
        /// </summary>
        public String          NodeId
            => Log.NodeId;

        /// <summary>
        /// How often everything is compared with the disk, to find what was
        /// changed behind Mimir's back.
        /// </summary>
        public TimeSpan        ScanInterval   { get; init; } = TimeSpan.FromMinutes(10);

        /// <summary>
        /// How long a peer is asked to wait for its next change.
        /// </summary>
        public TimeSpan        PollWait       { get; init; } = TimeSpan.FromSeconds(30);

        /// <summary>
        /// How long the first retry waits after a failure; each next one twice
        /// as long, up to <see cref="RetryMax"/>.
        /// </summary>
        public TimeSpan        RetryMin       { get; init; } = TimeSpan.FromSeconds(2);

        /// <summary>
        /// How long a retry waits at most.
        /// </summary>
        public TimeSpan        RetryMax       { get; init; } = TimeSpan.FromMinutes(5);

        /// <summary>
        /// How many changes are asked for at once.
        /// </summary>
        public Int32           BatchSize      { get; init; } = 500;

        /// <summary>
        /// How long this server remembers that a file or directory was removed,
        /// at least; null for ever. A sync client that was away for longer
        /// keeps what was removed meanwhile, and a server put back from a
        /// backup older than that brings it back.
        /// </summary>
        public TimeSpan?       KeepRemovals   { get; init; } = TimeSpan.FromDays(365);

        /// <summary>
        /// How often what was removed longer ago than that is forgotten.
        /// </summary>
        public TimeSpan        ForgetInterval { get; init; } = TimeSpan.FromDays(1);

        #endregion

        #region Constructor(s)

        /// <summary>
        /// The replication of the given virtual file system and configuration.
        /// It records what changes from now on; it compares with the disk and
        /// asks the peers once it is started.
        /// </summary>
        public Replicator(VirtualFileSystem  FileSystem,
                          SshKeys            SshKeys,
                          Shares             Shares,
                          ReplicationLog     Log,
                          Peers              Peers,
                          ILogger?           Logger  = null,
                          TimeProvider?      Clock   = null,
                          TotpSecrets?       Totp      = null,
                          Passkeys?          Passkeys  = null)
        {

            this.fileSystem  = FileSystem;
            this.sshKeys     = SshKeys;
            this.totp        = Totp     ?? new TotpSecrets(null);
            this.passkeys    = Passkeys ?? new Passkeys(null);
            this.shares      = Shares;
            this.Log         = Log;
            this.Peers       = Peers;
            this.logger      = Logger ?? NullLogger.Instance;
            this.clock       = Clock  ?? TimeProvider.System;
            this.incoming    = Path.Combine(Log.Directory ?? Path.Combine(Path.GetTempPath(), "mimir-replication-" + Log.NodeId), "incoming");

            // What a crash left of the files that were just being fetched.
            if (Directory.Exists(incoming))
                foreach (var leftover in Directory.GetFiles(incoming, "*.part"))
                    TryDelete(leftover);

            LoadCursors();

            onRecorded  = entry => {
                              if (!applying.Value && entry.Kind != ChangeKind.Rescan && entry.Storage is not null)
                                  work.Writer.TryWrite(new Work(entry.Kind, entry.Storage, entry.Inside, entry.From));
                          };

            onAccount   = login => Enqueue(DocumentPath("accounts", login));
            onSshKeys   = login => Enqueue(DocumentPath("ssh",      login));
            onTotp      = login => Enqueue(DocumentPath("totp",     login));
            onPasskeys  = login => Enqueue(DocumentPath("passkeys", login));
            onShare     = id    => {
                              Enqueue(DocumentPath("shares", id));
                              Enqueue(DocumentPath("drops",  id));
                          };

            // A new mount may be one a peer has had all along: everything of
            // every peer is looked at again - what is known already is passed
            // over by its version.
            onMounts    = () => {
                              work.Writer.TryWrite(new Work(Scan: true));
                              ResetCursors();
                          };

            onPeer      = name => {
                              if (background)
                                  Restart(name);
                          };

            fileSystem.Journal.Recorded  += onRecorded;
            fileSystem.Accounts.Changed  += onAccount;
            fileSystem.Mounts.Changed    += onMounts;
            sshKeys.Changed              += onSshKeys;
            totp.Changed                 += onTotp;
            passkeys.Changed             += onPasskeys;
            shares.Changed               += onShare;
            Peers.Changed                += onPeer;

        }

        private void Enqueue(VirtualPath? Document)
        {
            if (!applying.Value && Document is VirtualPath path)
                work.Writer.TryWrite(new Work(Document: path));
        }

        private static VirtualPath? DocumentPath(String Kind, String Name)

            => VirtualPath.TryParse($"/{Kind}/{Name}", out var path, out _)
                   ? path
                   : null;

        #endregion


        #region Start()

        /// <summary>
        /// Compare everything with the disk, now and every <see cref="ScanInterval"/>,
        /// and ask every peer for its changes, from now on.
        /// </summary>
        public void Start()
        {

            lock (padlock)
            {

                if (background)
                    return;

                background = true;

                StartWorker();

                scanner = Task.Run(() => ScanLoopAsync(stop.Token));

                foreach (var peer in Peers.All)
                    Restart(peer.Name);

            }

        }

        private void StartWorker()
        {
            lock (padlock)
                worker ??= Task.Run(() => WorkAsync(stop.Token));
        }

        #endregion

        #region ScanAsync(CancellationToken) / SettleAsync(CancellationToken)

        /// <summary>
        /// Compare everything with the disk - every private directory, every
        /// mount, the configuration - and record what differs.
        /// </summary>
        public async Task ScanAsync(CancellationToken CancellationToken = default)
        {

            StartWorker();

            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            work.Writer.TryWrite(new Work(Scan: true));
            work.Writer.TryWrite(new Work(Done: done));

            await done.Task.WaitAsync(CancellationToken).ConfigureAwait(false);

        }

        /// <summary>
        /// Done once every change made so far is recorded.
        /// </summary>
        public async Task SettleAsync(CancellationToken CancellationToken = default)
        {

            StartWorker();

            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            work.Writer.TryWrite(new Work(Done: done));

            await done.Task.WaitAsync(CancellationToken).ConfigureAwait(false);

        }

        #endregion

        #region SyncAsync(CancellationToken)

        /// <summary>
        /// Ask every peer once for all its changes, without waiting for new
        /// ones, and apply them: how many were applied.
        /// </summary>
        public async Task<Int64> SyncAsync(CancellationToken CancellationToken = default)
        {

            await SettleAsync(CancellationToken).ConfigureAwait(false);

            var applied = 0L;

            foreach (var peer in Peers.All)
            {

                var loop = LoopOf(peer);
                var before = loop.Applied;

                while (await PullAsync(loop, Wait: false, CancellationToken).ConfigureAwait(false))
                { }

                loop.LastError = null;
                applied += loop.Applied - before;

            }

            return applied;

        }

        #endregion

        #region ForgetRemoved() / Acknowledge(Peer, Since)

        /// <summary>
        /// Forget what was removed longer ago than <see cref="KeepRemovals"/>,
        /// where every peer knows it to be removed: how many files and
        /// directories were forgotten, how many are not yet for the sake of a
        /// peer, and which peers that are.
        /// </summary>
        /// <remarks>
        /// A peer knows it once it asked for the changes after it. That is not
        /// enough: what the peer said before that may still be on its way to
        /// be applied here, with the file as it was. So this server has to have
        /// got everything of the peer since as well.
        /// </remarks>
        public (Int32 Forgotten, Int32 Waiting, IReadOnlyList<String> Peers) ForgetRemoved()
        {

            if (KeepRemovals is not TimeSpan keep)
                return (0, 0, []);

            var upTo = new List<(String Peer, Int64 Sequence)>();

            lock (padlock)
                foreach (var peer in Peers.All)
                    upTo.Add((peer.Name,
                              loops.TryGetValue(peer.Name, out var loop) && loop.Peer == peer
                                  ? Math.Min(Interlocked.Read(ref loop.Acknowledged), Interlocked.Read(ref loop.Settled))
                                  : 0));

            var (forgotten, waiting, lastWaiting) = Log.ForgetRemoved(upTo.Count > 0 ? upTo.Min(peer => peer.Sequence) : Int64.MaxValue,
                                                                      clock.GetUtcNow() - keep);

            return (forgotten,
                    waiting,
                    [ .. upTo.Where(peer => peer.Sequence < lastWaiting).Select(peer => peer.Peer) ]);

        }

        /// <summary>
        /// The peer asks for what changed after the given number: it has
        /// everything up to it. The last one counts, not the greatest: a peer
        /// put back from a backup asks for less than before.
        /// </summary>
        internal void Acknowledge(ReplicationPeer  Peer,
                                  Int64            Since)
        {

            if (Peers.Find(Peer.Name) != Peer)
                return;

            // More than there is was counted by a journal that is lost.
            Interlocked.Exchange(ref LoopOf(Peer).Acknowledged, Since <= Log.Last ? Since : 0);

        }

        #endregion

        #region Status()

        /// <summary>
        /// How the replication from every peer goes.
        /// </summary>
        public IReadOnlyList<PeerStatus> Status()
        {

            lock (padlock)
                return [ .. Peers.All.Select(peer => {

                               loops.TryGetValue(peer.Name, out var loop);
                               var cursor = CursorOf(peer.Name);

                               return new PeerStatus(peer.Name,
                                                     peer.Url,
                                                     loop?.NodeId ?? cursor.Node,
                                                     cursor.Sequence,
                                                     loop?.Behind ?? 0,
                                                     loop?.LastContact,
                                                     loop?.LastError,
                                                     loop?.Applied   ?? 0,
                                                     loop?.Conflicts ?? 0);

                           }) ];

        }

        #endregion


        #region OpenContentAsync(Sha256, CancellationToken)

        /// <summary>
        /// A file with the given SHA-256, for a peer to fetch: its content and
        /// length - or null where there is none any more.
        /// </summary>
        public async Task<(Stream Content, Int64 Length)?> OpenContentAsync(String             Sha256,
                                                                            CancellationToken  CancellationToken)
        {

            foreach (var entry in Log.WithSha256(Sha256))
            {

                if (Resolve(entry.Root) is not ReplicaRoot root || !root.Storage.IsAvailable)
                    continue;

                try
                {

                    if (await root.Storage.StatAsync(entry.Path, CancellationToken).ConfigureAwait(false) is not { IsDirectory: false } stat ||
                        stat.Length != entry.State.Length)
                        continue;

                    if (stat.LastModified.UtcTicks != entry.State.Modified &&
                        fileSystem.Hashes.Find(root.Storage, entry.Path, stat) != Sha256)
                        continue;

                    return (await root.Storage.OpenReadAsync(entry.Path, CancellationToken).ConfigureAwait(false), stat.Length);

                }
                catch (VirtualFileSystemException)
                {
                    // Gone in the meantime: perhaps another one.
                }

            }

            return null;

        }

        #endregion


        #region (private) Roots() / Resolve(Name) / Owner(Storage, Inside)

        private IEnumerable<ReplicaRoot> Roots()

            => fileSystem.Roots();

        /// <summary>
        /// The root of the given name on this server, or null where it has none:
        /// a mount it does not have.
        /// </summary>
        internal ReplicaRoot? Resolve(String Name)
        {

            if (Name.StartsWith("home/", StringComparison.Ordinal))
            {
                var login = Name["home/".Length..];
                return Accounts.IsName(login, out _)
                           ? new ReplicaRoot(Name, fileSystem.HomeOf(login), login)
                           : null;
            }

            if (Name.StartsWith("mount/", StringComparison.Ordinal) &&
                VirtualPath.TryParse(Name["mount".Length..], out var path, out _) &&
                fileSystem.Mounts.All.FirstOrDefault(mount => mount.Path == path) is Mount found)
                return new ReplicaRoot(Name, fileSystem.StorageOf(found), null);

            return null;

        }

        /// <summary>
        /// The root a place on a storage belongs to, and where it is in there.
        /// </summary>
        internal (ReplicaRoot Root, VirtualPath Path)? Owner(IStorage     Storage,
                                                            VirtualPath  Inside)

            => fileSystem.Owner(Storage, Inside);

        private Boolean Owns(ReplicaRoot  Root,
                             VirtualPath  Path)

            => Owner(Root.Storage, Path)?.Root.Name == Root.Name;

        private ValueTask<IDisposable> Gate(ReplicaRoot        Root,
                                            VirtualPath        Path,
                                            CancellationToken  CancellationToken)

            => fileSystem.Gates.EnterAsync(StorageKeys.Key(Root.Storage, Path), CancellationToken);

        #endregion

        #region (private) WorkAsync(...) / ScanLoopAsync(...)

        private async Task WorkAsync(CancellationToken CancellationToken)
        {

            try
            {
                await foreach (var item in work.Reader.ReadAllAsync(CancellationToken).ConfigureAwait(false))
                {

                    try
                    {

                        if (item.Done is not null)
                            item.Done.TrySetResult();

                        else if (item.Scan)
                        {
                            try
                            {
                                await ScanAllAsync(CancellationToken).ConfigureAwait(false);
                            }
                            finally
                            {
                                scanned.TrySetResult();
                            }
                        }

                        else if (item.Forget)
                            ForgetNowAndThen();

                        else if (item.Document is VirtualPath document)
                            await ReconcileDocumentAsync(document, CancellationToken).ConfigureAwait(false);

                        else if (item.Storage is not null)
                        {

                            if (item is { Kind: ChangeKind.Moved, From: VirtualPath from })
                            {
                                await ReconcileStoredAsync(item.Storage, item.Inside, from, CancellationToken).ConfigureAwait(false);
                                await ReconcileStoredAsync(item.Storage, from,        null, CancellationToken).ConfigureAwait(false);
                            }

                            else
                                await ReconcileStoredAsync(item.Storage, item.Inside, null, CancellationToken).ConfigureAwait(false);

                        }

                    }
                    catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception e)
                    {
                        logger.Log(LogLevel.Warning, $"Replication: recording a change failed: {e.Message}");
                    }

                }
            }
            catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
            { }

        }

        private async Task ScanLoopAsync(CancellationToken CancellationToken)
        {

            try
            {
                while (!CancellationToken.IsCancellationRequested)
                {

                    work.Writer.TryWrite(new Work(Scan: true));
                    await Task.Delay(ScanInterval, clock, CancellationToken).ConfigureAwait(false);

                    // Not right at the start: no peer has asked for anything then.
                    work.Writer.TryWrite(new Work(Forget: true));

                }
            }
            catch (OperationCanceledException)
            { }

        }

        /// <summary>
        /// What was removed long ago forgotten, once every <see cref="ForgetInterval"/> -
        /// and where a peer is in the way of that, tried again after the next
        /// scan, and said once: it may be gone for good.
        /// </summary>
        private void ForgetNowAndThen()
        {

            var now = clock.GetUtcNow();

            if (now < nextForget)
                return;

            var (forgotten, waiting, peers) = ForgetRemoved();

            if (forgotten > 0)
                logger.Log(LogLevel.Info, $"Replication: {forgotten} file(s) and directories removed more than {KeepRemovals!.Value.TotalDays:0.#} days ago are forgotten.");

            if (waiting == 0)
                nextForget = now + ForgetInterval;

            var names = String.Join(", ", peers);

            if (names != waitingFor && names.Length > 0)
                logger.Log(LogLevel.Info, $"Replication: {waiting} file(s) and directories removed long ago are remembered for {names}, which did not ask for these changes yet. A server that is gone for good is to be removed as a peer.");

            waitingFor = names;

        }

        #endregion

        #region (private) ScanAllAsync(...)

        private async Task ScanAllAsync(CancellationToken CancellationToken)
        {

            // The first scan of a journal finds what was there before this
            // server replicated: what a server it joins has wins over that.
            founding.Value = Log.Last == 0;

            foreach (var root in Roots().ToArray())
                await ReconcileTreeAsync(root, VirtualPath.Root, null, CancellationToken).ConfigureAwait(false);

            var paths = new HashSet<VirtualPath>();

            foreach (var account in fileSystem.Accounts.All)
            {
                if (DocumentPath("accounts", account.Login) is VirtualPath a) paths.Add(a);
                if (DocumentPath("ssh",      account.Login) is VirtualPath s) paths.Add(s);
                if (DocumentPath("totp",     account.Login) is VirtualPath t) paths.Add(t);
                if (DocumentPath("passkeys", account.Login) is VirtualPath p) paths.Add(p);
            }

            foreach (var share in shares.All)
                if (DocumentPath(share.Kind == ShareKind.Drop ? "drops" : "shares", share.Id) is VirtualPath l)
                    paths.Add(l);

            foreach (var known in Log.Below(ConfigRoot, VirtualPath.Root))
                if (!known.State.Deleted)
                    paths.Add(known.Path);

            foreach (var path in paths)
                await ReconcileDocumentAsync(path, CancellationToken).ConfigureAwait(false);

        }

        #endregion

        #region (private) ReconcileStoredAsync(Storage, Inside, From, ...)

        /// <summary>
        /// What changed at a place of a storage, into the journal - with what
        /// is below it. For a move, the place it came from tells the SHA-256
        /// of what moved, so that it is not read again.
        /// </summary>
        private async Task ReconcileStoredAsync(IStorage           Storage,
                                                VirtualPath        Inside,
                                                VirtualPath?       From,
                                                CancellationToken  CancellationToken)
        {

            if (Owner(Storage, Inside) is not (ReplicaRoot root, VirtualPath path))
                return;

            Func<VirtualPath, StorageEntry, String?>? hint = null;

            if (From is VirtualPath from && Owner(Storage, from) is (ReplicaRoot fromRoot, VirtualPath fromPath))
                hint = (moved, entry) => Log.Find(fromRoot.Name, fromPath.Append(moved.RelativeTo(path)))?.State is { Kind: ReplicaKind.File, Deleted: false } state &&
                                         state.Length   == entry.Length &&
                                         state.Modified == entry.LastModified.UtcTicks
                                             ? state.Sha256
                                             : null;

            await ReconcileTreeAsync(root, path, hint, CancellationToken).ConfigureAwait(false);

        }

        #endregion

        #region (private) ReconcileTreeAsync(Root, Path, Hint, ...)

        private async Task ReconcileTreeAsync(ReplicaRoot                                Root,
                                              VirtualPath                                Path,
                                              Func<VirtualPath, StorageEntry, String?>?  Hint,
                                              CancellationToken                          CancellationToken)
        {

            // A disk that is not there is no reason to remove everything on it everywhere.
            if (!Root.Storage.IsAvailable ||
                await Root.Storage.StatAsync(VirtualPath.Root, CancellationToken).ConfigureAwait(false) is not { IsDirectory: true })
                return;

            if (Path.IsRoot && !Owns(Root, Path))
                return;

            var seen = new HashSet<VirtualPath>();

            // Where no directory is any more, what was in it is removed first,
            // deepest first, and the directory last: a peer finds it empty then.
            if (Path.IsRoot || await Root.Storage.StatAsync(Path, CancellationToken).ConfigureAwait(false) is { IsDirectory: true })
            {

                StorageEntry? stat;

                using (await Gate(Root, Path, CancellationToken).ConfigureAwait(false))
                    stat = await ReconcileLockedAsync(Root, Path, Hint, CancellationToken).ConfigureAwait(false);

                if (stat is { IsDirectory: true })
                    await WalkAsync(Root, Path, Hint, seen, CancellationToken).ConfigureAwait(false);

                await RemoveUnseenAsync(Root, Path, seen, CancellationToken).ConfigureAwait(false);

            }

            else
            {

                await RemoveUnseenAsync(Root, Path, seen, CancellationToken).ConfigureAwait(false);

                using (await Gate(Root, Path, CancellationToken).ConfigureAwait(false))
                    await ReconcileLockedAsync(Root, Path, Hint, CancellationToken).ConfigureAwait(false);

            }

        }

        /// <summary>
        /// What the journal knows below the path and the walk did not see
        /// compared with the disk again - and so removed - deepest first.
        /// </summary>
        private async Task RemoveUnseenAsync(ReplicaRoot           Root,
                                             VirtualPath           Path,
                                             HashSet<VirtualPath>  Seen,
                                             CancellationToken     CancellationToken)
        {

            foreach (var known in Log.Below(Root.Name, Path))
            {

                if (known.State.Deleted || Seen.Contains(known.Path))
                    continue;

                using (await Gate(Root, known.Path, CancellationToken).ConfigureAwait(false))
                    await ReconcileLockedAsync(Root, known.Path, null, CancellationToken).ConfigureAwait(false);

            }

        }

        private async Task WalkAsync(ReplicaRoot                                Root,
                                     VirtualPath                                Directory,
                                     Func<VirtualPath, StorageEntry, String?>?  Hint,
                                     HashSet<VirtualPath>                       Seen,
                                     CancellationToken                          CancellationToken)
        {

            IReadOnlyList<StorageEntry> children;

            try
            {
                children = await Root.Storage.ListAsync(Directory, CancellationToken).ConfigureAwait(false);
            }
            catch (VirtualFileSystemException)
            {
                return;
            }

            foreach (var child in children.OrderBy(child => child.Name, StringComparer.Ordinal))
            {

                if (child.Name.StartsWith(VirtualPath.ReservedPrefix, StringComparison.Ordinal))
                    continue;

                VirtualPath path;

                try
                {
                    path = Directory.Combine(child.Name);
                }
                catch (ArgumentException)
                {
                    continue;
                }

                // A directory that is a root of its own replicates as that.
                if (child.IsDirectory && !Owns(Root, path))
                    continue;

                Seen.Add(path);

                StorageEntry? stat;

                using (await Gate(Root, path, CancellationToken).ConfigureAwait(false))
                    stat = await ReconcileLockedAsync(Root, path, Hint, CancellationToken).ConfigureAwait(false);

                if (stat is { IsDirectory: true })
                    await WalkAsync(Root, path, Hint, Seen, CancellationToken).ConfigureAwait(false);

            }

        }

        #endregion

        #region (private) ReconcileLockedAsync(Root, Path, Hint, ...)

        /// <summary>
        /// The disk compared with the journal at one place - the gate of which
        /// the caller holds - and what differs recorded as a change made here.
        /// What is on the disk there now, or null.
        /// </summary>
        private async Task<StorageEntry?> ReconcileLockedAsync(ReplicaRoot                                Root,
                                                               VirtualPath                                Path,
                                                               Func<VirtualPath, StorageEntry, String?>?  Hint,
                                                               CancellationToken                          CancellationToken)
        {

            var stat = await Root.Storage.StatAsync(Path, CancellationToken).ConfigureAwait(false);

            if (Path.IsRoot)
                return stat;

            var known = Log.Find(Root.Name, Path)?.State;

            if (stat is null)
            {

                if (known is { Deleted: false })
                    RecordLocal(Root.Name, Path, known.Version, new ReplicaState(VersionVector.Empty, known.Kind, true, 0, clock.GetUtcNow().UtcTicks, null, null, NodeId));

                return null;

            }

            if (stat.IsDirectory)
            {

                if (known is not { Kind: ReplicaKind.Directory, Deleted: false })
                    RecordLocal(Root.Name, Path, known?.Version, new ReplicaState(VersionVector.Empty, ReplicaKind.Directory, false, 0, stat.LastModified.UtcTicks, null, null, NodeId));

                return stat;

            }

            var ticks = stat.LastModified.UtcTicks;

            if (known is { Kind: ReplicaKind.File, Deleted: false } && known.Length == stat.Length && known.Modified == ticks)
                return stat;

            var sha256 = Hint?.Invoke(Path, stat) ??
                         await fileSystem.Hashes.ComputeAsync(Root.Storage, Path, stat, CancellationToken).ConfigureAwait(false);

            // The same bytes at another time: no new version, the same file.
            if (known is { Kind: ReplicaKind.File, Deleted: false } && known.Sha256 == sha256 && known.Length == stat.Length)
                Log.Append(Root.Name, Path, known with { Modified = ticks });

            else
                RecordLocal(Root.Name, Path, known?.Version, new ReplicaState(VersionVector.Empty, ReplicaKind.File, false, stat.Length, ticks, sha256, null, NodeId));

            return stat;

        }

        /// <summary>
        /// A change made here: the version it had, counted on by this server.
        /// </summary>
        private ReplicaEntry RecordLocal(String          Root,
                                         VirtualPath     Path,
                                         VersionVector?  Before,
                                         ReplicaState    State)

            => Log.AppendLocal(Root, Path, sequence => State with { Version  = (Before ?? VersionVector.Empty).With(NodeId, sequence),
                                                                    Origin   = NodeId,
                                                                    Founded  = founding.Value ? Log.Founded.UtcTicks : 0 });

        #endregion

        #region (private) Documents

        private String? CurrentDocument(VirtualPath Path)

            => Path.Segments is [ var kind, var name ]
                   ? kind switch {
                         "accounts"  => fileSystem.Accounts.DocumentOf(name),
                         "ssh"       => sshKeys.DocumentOf(name),
                         "totp"      => totp.DocumentOf(name),
                         "passkeys"  => passkeys.DocumentOf(name),
                         "shares"    => shares.DocumentOf(name, ShareKind.Read),
                         "drops"     => shares.DocumentOf(name, ShareKind.Drop),
                         _           => null
                     }
                   : null;

        private static Boolean IsDocument(VirtualPath Path)

            => Path.Segments is [ "accounts" or "ssh" or "totp" or "passkeys" or "shares" or "drops", var name ] &&
               (Path.Segments[0] is "shares" or "drops"
                    ? name.Length == Shares.IdLength && name.All(Char.IsAsciiHexDigitLower)
                    : Accounts.IsName(name, out _));

        private void PutDocument(VirtualPath  Path,
                                 String?      Document)
        {

            var name = Path.Segments[1];

            switch (Path.Segments[0])
            {
                case "accounts":  fileSystem.Accounts.PutDocument(name, Document); break;
                case "ssh":       sshKeys.PutDocument(name, Document);             break;
                case "totp":      totp.PutDocument(name, Document);                break;
                case "passkeys":  passkeys.PutDocument(name, Document);            break;
                case "shares":    shares.PutDocument(name, Document, ShareKind.Read); break;
                case "drops":     shares.PutDocument(name, Document, ShareKind.Drop); break;
            }

        }

        private async Task ReconcileDocumentAsync(VirtualPath        Path,
                                                  CancellationToken  CancellationToken)
        {

            if (!IsDocument(Path))
                return;

            await documents.WaitAsync(CancellationToken).ConfigureAwait(false);

            try
            {
                ReconcileDocumentLocked(Path);
            }
            finally
            {
                documents.Release();
            }

        }

        private void ReconcileDocumentLocked(VirtualPath Path)
        {

            var current  = CurrentDocument(Path);
            var known    = Log.Find(ConfigRoot, Path)?.State;
            var now      = clock.GetUtcNow().UtcTicks;

            if (current is null)
            {
                if (known is { Deleted: false })
                    RecordLocal(ConfigRoot, Path, known.Version, new ReplicaState(VersionVector.Empty, ReplicaKind.Document, true, 0, now, null, null, NodeId));
            }

            else if (known is not { Deleted: false } || known.Document != current)
                RecordLocal(ConfigRoot, Path, known?.Version, new ReplicaState(VersionVector.Empty, ReplicaKind.Document, false, 0, now, null, current, NodeId));

        }

        private async Task<Outcome> ApplyDocumentAsync(ReplicaEntry       Entry,
                                                       CancellationToken  CancellationToken)
        {

            if (!IsDocument(Entry.Path) || Entry.State.Kind != ReplicaKind.Document)
                return Outcome.Ignored;

            await documents.WaitAsync(CancellationToken).ConfigureAwait(false);

            try
            {

                applying.Value = true;

                ReconcileDocumentLocked(Entry.Path);

                var remote  = Entry.State;
                var local   = Log.Find(ConfigRoot, Entry.Path)?.State;
                var order   = remote.Version.Compare(local?.Version ?? VersionVector.Empty);

                if (order is VersionOrder.Equal or VersionOrder.Before)
                    return Outcome.Ignored;

                if (local is null || order == VersionOrder.After)
                {
                    PutDocument(Entry.Path, remote.Deleted ? null : remote.Document);
                    Log.Append(ConfigRoot, Entry.Path, remote);
                    return Outcome.Applied;
                }

                var merged = local.Version.Merge(remote.Version);

                if (remote.SameContent(local))
                {
                    Log.Append(ConfigRoot, Entry.Path, ReplicaState.Winner(local, remote) with { Version = merged });
                    return Outcome.Merged;
                }

                var winner = ReplicaState.Winner(local, remote);

                if (ReferenceEquals(winner, remote))
                    PutDocument(Entry.Path, remote.Deleted ? null : remote.Document);

                Log.Append(ConfigRoot, Entry.Path, winner with { Version = merged });

                logger.Log(LogLevel.Info, $"Replication: {Entry.Path} was changed here and on {remote.Origin} at the same time; the change of {winner.Origin} is kept.");

                return Outcome.Conflict;

            }
            finally
            {
                documents.Release();
            }

        }

        #endregion

        #region (private) ApplyAsync(Loop, Entry, ...)

        /// <summary>
        /// A change of a peer, applied here - or not, where this server knows
        /// it already.
        /// </summary>
        private async Task<Outcome> ApplyAsync(PeerLoop           Loop,
                                               ReplicaEntry       Entry,
                                               CancellationToken  CancellationToken)
        {

            if (Entry.Root == ConfigRoot)
                return await ApplyDocumentAsync(Entry, CancellationToken).ConfigureAwait(false);

            if (Entry.State.Kind == ReplicaKind.Document || Entry.Path.IsRoot ||
                Entry.Path.Segments.Any(segment => segment.StartsWith(VirtualPath.ReservedPrefix, StringComparison.Ordinal)))
                return Outcome.Ignored;

            // A mount this server does not have: not replicated here.
            if (Resolve(Entry.Root) is not ReplicaRoot root)
                return Outcome.Ignored;

            if (!root.Storage.IsAvailable)
                throw new ReplicationRetryException($"{root.Storage.Description} is not there.");

            var remote    = Entry.State;
            var content   = default(String);

            try
            {

                #region The content, before the gate: it may take long

                if (remote is { Kind: ReplicaKind.File, Deleted: false } && MayNeedContent(root, Entry))
                    content = await FetchAsync(Loop, remote.Sha256!, remote.Length, CancellationToken).ConfigureAwait(false);

                #endregion

                using var gate = await Gate(root, Entry.Path, CancellationToken).ConfigureAwait(false);

                applying.Value = true;

                await ReconcileLockedAsync(root, Entry.Path, null, CancellationToken).ConfigureAwait(false);

                var local  = Log.Find(root.Name, Entry.Path)?.State;
                var order  = remote.Version.Compare(local?.Version ?? VersionVector.Empty);

                if (order is VersionOrder.Equal or VersionOrder.Before)
                    return Outcome.Ignored;

                if (local is null || order == VersionOrder.After)
                {

                    if (await WriteAsync(root, Entry.Path, remote, local, content, CancellationToken).ConfigureAwait(false))
                        Log.Append(root.Name, Entry.Path, remote);

                    return Outcome.Applied;

                }

                var merged = local.Version.Merge(remote.Version);

                if (remote.SameContent(local))
                {
                    Log.Append(root.Name, Entry.Path, ReplicaState.Winner(local, remote) with { Version = merged });
                    return Outcome.Merged;
                }

                var winner = ReplicaState.Winner(local, remote);

                if (ReferenceEquals(winner, remote))
                {

                    if (local is { Kind: ReplicaKind.File, Deleted: false })
                        await MoveAsideAsync(root, Entry.Path, local, CancellationToken).ConfigureAwait(false);

                    if (await WriteAsync(root, Entry.Path, remote with { Version = merged }, local, content, CancellationToken).ConfigureAwait(false))
                        Log.Append(root.Name, Entry.Path, remote with { Version = merged });

                }

                else
                {

                    if (remote is { Kind: ReplicaKind.File, Deleted: false })
                        await CopyAsideAsync(root, Entry.Path, remote, content, CancellationToken).ConfigureAwait(false);

                    Log.Append(root.Name, Entry.Path, local with { Version = merged });

                }

                logger.Log(LogLevel.Info, $"Replication: {root.Name}{Entry.Path} was changed here and on {remote.Origin} at the same time; the change of {winner.Origin} is kept, the other beside it.");

                return Outcome.Conflict;

            }
            finally
            {
                if (content is not null)
                    TryDelete(content);
            }

        }

        /// <summary>
        /// Whether the change may want the file's content: not where this
        /// server knows the change already, or has the same bytes there.
        /// </summary>
        private Boolean MayNeedContent(ReplicaRoot   Root,
                                       ReplicaEntry  Entry)
        {

            var local = Log.Find(Root.Name, Entry.Path)?.State;

            if (local is null)
                return true;

            var order = Entry.State.Version.Compare(local.Version);

            return order is VersionOrder.After or VersionOrder.Concurrent &&
                   !Entry.State.SameContent(local);

        }

        #endregion

        #region (private) WriteAsync(Root, Path, Remote, Local, Content, ...)

        /// <summary>
        /// The state of a peer, onto the disk. False where it is not taken: a
        /// directory removed there that holds something here is kept - and
        /// recorded as kept, so that it comes back there.
        /// </summary>
        private async Task<Boolean> WriteAsync(ReplicaRoot        Root,
                                               VirtualPath        Path,
                                               ReplicaState       Remote,
                                               ReplicaState?      Local,
                                               String?            Content,
                                               CancellationToken  CancellationToken)
        {

            var storage  = Root.Storage;
            var stat     = await storage.StatAsync(Path, CancellationToken).ConfigureAwait(false);

            #region Removed

            if (Remote.Deleted)
            {

                if (stat is null)
                    return true;

                if (stat.IsDirectory && (await storage.ListAsync(Path, CancellationToken).ConfigureAwait(false)).Count > 0)
                {
                    KeepDirectory(Root, Path, Remote, Local, stat);
                    return false;
                }

                await fileSystem.Versions.DeleteAsync(storage, Path, Recursive: false, stat, null, CancellationToken).ConfigureAwait(false);

                if (!stat.IsDirectory && Root.Login is String owner)
                    fileSystem.Quotas.Adjust(owner, -stat.Length);

                fileSystem.Journal.Record(ChangeKind.Removed, null, storage, Path, Entry: stat);

                return true;

            }

            #endregion

            #region A file where a directory is to be, or the other way round

            if (stat is not null && stat.IsDirectory != (Remote.Kind == ReplicaKind.Directory))
            {

                if (stat.IsDirectory)
                {

                    if ((await storage.ListAsync(Path, CancellationToken).ConfigureAwait(false)).Count > 0)
                    {
                        KeepDirectory(Root, Path, Remote, Local, stat);
                        return false;
                    }

                }

                else if (Root.Login is String owner)
                    fileSystem.Quotas.Adjust(owner, -stat.Length);

                await fileSystem.Versions.DeleteAsync(storage, Path, Recursive: false, stat, null, CancellationToken).ConfigureAwait(false);
                fileSystem.Journal.Record(ChangeKind.Removed, null, storage, Path, Entry: stat);

                stat = null;

            }

            #endregion

            await EnsureDirectoryAsync(storage, Path.Parent, CancellationToken).ConfigureAwait(false);

            #region A directory

            if (Remote.Kind == ReplicaKind.Directory)
            {

                if (stat is null)
                {
                    var created = await storage.CreateDirectoryAsync(Path, CancellationToken).ConfigureAwait(false);
                    fileSystem.Journal.Record(ChangeKind.Created, null, storage, Path, Entry: created);
                }

                return true;

            }

            #endregion

            #region The file, with the same bytes: only its time may be another

            // Removed and put back there, or what won a conflict the peer has
            // settled already. Its content was not fetched: it is here.
            if (stat is { IsDirectory: false } && Local is { Kind: ReplicaKind.File, Deleted: false } && Remote.SameContent(Local))
            {

                if (stat.LastModified.UtcTicks != Remote.Modified)
                {
                    var touched = await storage.SetLastModifiedAsync(Path, new DateTimeOffset(Remote.Modified, TimeSpan.Zero), CancellationToken).ConfigureAwait(false);
                    fileSystem.Hashes.Remember(storage, Path, touched, Remote.Sha256);
                    fileSystem.Journal.Record(ChangeKind.Changed, null, storage, Path, Entry: touched, Sha256: Remote.Sha256);
                }

                return true;

            }

            #endregion

            #region A file

            if (Content is null)
                throw new ReplicationRetryException($"The content of {Root.Name}{Path} was not fetched.");

            StorageEntry written;
            Kept?        kept = null;

            try
            {
                await using var stream = new FileStream(Content, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                written = await storage.WriteAsync(Path,
                                                   stream,
                                                   Overwrite:          true,
                                                   BeforeReplace:      current => {
                                                                           kept = fileSystem.Versions.KeepReplaced(storage, Path, current, null, Remote.Sha256);
                                                                           return ValueTask.CompletedTask;
                                                                       },
                                                   CancellationToken:  CancellationToken).ConfigureAwait(false);
            }
            catch
            {
                kept?.Undo();
                throw;
            }

            // The time of the change as it was made: the same ETag on every server.
            written = await storage.SetLastModifiedAsync(Path, new DateTimeOffset(Remote.Modified, TimeSpan.Zero), CancellationToken).ConfigureAwait(false);

            fileSystem.Hashes.Remember(storage, Path, written, Remote.Sha256);

            if (Root.Login is String login)
                fileSystem.Quotas.Adjust(login, written.Length - (stat?.Length ?? 0));

            fileSystem.Journal.Record(stat is null ? ChangeKind.Created : ChangeKind.Changed, null, storage, Path, Entry: written, Sha256: Remote.Sha256);

            return true;

            #endregion

        }

        private void KeepDirectory(ReplicaRoot    Root,
                                   VirtualPath    Path,
                                   ReplicaState   Remote,
                                   ReplicaState?  Local,
                                   StorageEntry   Stat)
        {

            RecordLocal(Root.Name,
                        Path,
                        (Local?.Version ?? VersionVector.Empty).Merge(Remote.Version),
                        new ReplicaState(VersionVector.Empty, ReplicaKind.Directory, false, 0, Stat.LastModified.UtcTicks, null, null, NodeId));

            logger.Log(LogLevel.Info, $"Replication: {Root.Name}{Path} was removed on {Remote.Origin}, but holds something here: it is kept.");

        }

        private async Task EnsureDirectoryAsync(IStorage           Storage,
                                                VirtualPath        Directory,
                                                CancellationToken  CancellationToken)
        {

            if (Directory.IsRoot || await Storage.StatAsync(Directory, CancellationToken).ConfigureAwait(false) is { IsDirectory: true })
                return;

            await EnsureDirectoryAsync(Storage, Directory.Parent, CancellationToken).ConfigureAwait(false);

            var created = await Storage.CreateDirectoryAsync(Directory, CancellationToken).ConfigureAwait(false);
            fileSystem.Journal.Record(ChangeKind.Created, null, Storage, Directory, Entry: created);

        }

        #endregion

        #region (private) MoveAsideAsync(...) / CopyAsideAsync(...) / ConflictPath(...)

        /// <summary>
        /// The file here, which lost, moved beside the place: its conflict copy.
        /// </summary>
        private async Task MoveAsideAsync(ReplicaRoot        Root,
                                          VirtualPath        Path,
                                          ReplicaState       Loser,
                                          CancellationToken  CancellationToken)
        {

            var aside = await FreeConflictPathAsync(Root, Path, Loser, CancellationToken).ConfigureAwait(false);

            if (aside is null)
                return;

            using (await Gate(Root, aside.Value, CancellationToken).ConfigureAwait(false))
            {

                var moved = await Root.Storage.MoveAsync(Path, aside.Value, Overwrite: false, CancellationToken).ConfigureAwait(false);

                fileSystem.Hashes.Remember(Root.Storage, aside.Value, moved, Loser.Sha256);
                fileSystem.Journal.Record(ChangeKind.Moved, null, Root.Storage, aside.Value, Path, moved, Loser.Sha256);

                RecordLocal(Root.Name, aside.Value, null, new ReplicaState(VersionVector.Empty, ReplicaKind.File, false, moved.Length, moved.LastModified.UtcTicks, Loser.Sha256, null, NodeId));

            }

        }

        /// <summary>
        /// The file of the peer, which lost, written beside the place: its conflict copy.
        /// </summary>
        private async Task CopyAsideAsync(ReplicaRoot        Root,
                                          VirtualPath        Path,
                                          ReplicaState       Loser,
                                          String?            Content,
                                          CancellationToken  CancellationToken)
        {

            var aside = await FreeConflictPathAsync(Root, Path, Loser, CancellationToken).ConfigureAwait(false);

            if (aside is null)
                return;

            if (Content is null)
                throw new ReplicationRetryException($"The content of {Root.Name}{Path} was not fetched.");

            using (await Gate(Root, aside.Value, CancellationToken).ConfigureAwait(false))
            {

                StorageEntry written;

                await using (var stream = new FileStream(Content, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    written = await Root.Storage.WriteAsync(aside.Value, stream, Overwrite: false, CancellationToken: CancellationToken).ConfigureAwait(false);

                written = await Root.Storage.SetLastModifiedAsync(aside.Value, new DateTimeOffset(Loser.Modified, TimeSpan.Zero), CancellationToken).ConfigureAwait(false);

                fileSystem.Hashes.Remember(Root.Storage, aside.Value, written, Loser.Sha256);

                if (Root.Login is String login)
                    fileSystem.Quotas.Adjust(login, written.Length);

                fileSystem.Journal.Record(ChangeKind.Created, null, Root.Storage, aside.Value, Entry: written, Sha256: Loser.Sha256);

                RecordLocal(Root.Name, aside.Value, null, new ReplicaState(VersionVector.Empty, ReplicaKind.File, false, written.Length, written.LastModified.UtcTicks, Loser.Sha256, null, NodeId));

            }

        }

        /// <summary>
        /// Where the conflict copy goes - the same name on every server, so that
        /// the copies the servers make of the same conflict are one file - or
        /// null where it is there already.
        /// </summary>
        private async Task<VirtualPath?> FreeConflictPathAsync(ReplicaRoot        Root,
                                                               VirtualPath        Path,
                                                               ReplicaState       Loser,
                                                               CancellationToken  CancellationToken)
        {

            for (var number = 1; number < 100; number++)
            {

                var aside = ConflictPath(Path, Loser, number);

                if (await Root.Storage.StatAsync(aside, CancellationToken).ConfigureAwait(false) is null)
                    return aside;

                if (Log.Find(Root.Name, aside)?.State is { Kind: ReplicaKind.File, Deleted: false } there && there.Sha256 == Loser.Sha256)
                    return null;

            }

            throw new VirtualFileSystemException(VirtualFileSystemError.AlreadyExists, $"There is no free name beside '{Path}' for its conflict copy.");

        }

        /// <summary>
        /// "report.sync-conflict-20261214-093012-a1b2c3d4.txt": the time of the
        /// change that lost, and the server that made it.
        /// </summary>
        public static VirtualPath ConflictPath(VirtualPath   Path,
                                               ReplicaState  Loser,
                                               Int32         Number = 1)
        {

            var name       = Path.Name;
            var dot        = name.LastIndexOf('.');
            var extension  = dot > 0 ? name[dot..] : "";
            var stem       = name[..^extension.Length];
            var time       = new DateTime(Math.Clamp(Loser.Modified, DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks), DateTimeKind.Utc);
            var origin     = Loser.Origin.Length > 8 ? Loser.Origin[..8] : Loser.Origin;

            return Path.Parent.Combine($"{stem}.sync-conflict-{time.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{origin}{(Number > 1 ? $"-{Number}" : "")}{extension}");

        }

        #endregion


        #region (private) Peers: Restart(Name) / LoopOf(Peer) / PullLoopAsync(...) / PullAsync(...)

        private void Restart(String Name)
        {

            PeerLoop? old;

            lock (padlock)
            {
                loops.Remove(Name, out old);
            }

            if (old is not null)
            {
                old.Stop.Cancel();
                old.Client?.Dispose();
            }

            if (Peers.Find(Name) is not ReplicationPeer peer)
            {
                lock (padlock)
                    cursors.Remove(Name);
                SaveCursors();
                return;
            }

            var loop = LoopOf(peer);

            lock (padlock)
                loop.Task = Task.Run(() => PullLoopAsync(loop, CancellationTokenSource.CreateLinkedTokenSource(stop.Token, loop.Stop.Token).Token));

        }

        private PeerLoop LoopOf(ReplicationPeer Peer)
        {

            lock (padlock)
            {

                if (loops.TryGetValue(Peer.Name, out var loop) && loop.Peer == Peer)
                    return loop;

                loop = new PeerLoop { Peer = Peer };
                loops[Peer.Name] = loop;

                return loop;

            }

        }

        private async Task PullLoopAsync(PeerLoop           Loop,
                                         CancellationToken  CancellationToken)
        {

            var delay = RetryMin;

            while (!CancellationToken.IsCancellationRequested)
            {

                try
                {

                    await PullAsync(Loop, Wait: true, CancellationToken).ConfigureAwait(false);

                    Loop.LastError  = null;
                    delay           = RetryMin;

                }
                catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e)
                {

                    if (Loop.LastError != e.Message)
                        logger.Log(LogLevel.Warning, $"Replication from {Loop.Peer.Name}: {e.Message}");

                    Loop.LastError = e.Message;

                    try
                    {
                        await Task.Delay(delay, clock, CancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, RetryMax.Ticks));

                }

            }

        }

        /// <summary>
        /// The peer asked once for its changes since the last one this server
        /// has, and they applied: whether it has more.
        /// </summary>
        private async Task<Boolean> PullAsync(PeerLoop           Loop,
                                              Boolean            Wait,
                                              CancellationToken  CancellationToken)
        {

            // Nothing of a peer before this server's first scan: what was here
            // before it replicated is recorded first, as founding - what a
            // server it joins has wins over that. Applied before, it would be
            // taken for what is here, and a login made up here on the first
            // start win over the one of the servers it joins.
            if (!scanned.Task.IsCompleted)
            {
                if (background)
                    await scanned.Task.WaitAsync(CancellationToken).ConfigureAwait(false);
                else
                    await ScanAsync(CancellationToken).ConfigureAwait(false);
            }

            var peer    = Loop.Peer;
            var cursor  = CursorOf(peer.Name);
            var known   = Interlocked.Read(ref Loop.Acknowledged);
            var query   = $"api/v1/replication/log?since={cursor.Sequence}&max={BatchSize}" + (Wait ? $"&wait={(Int32) PollWait.TotalSeconds}" : "");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
            timeout.CancelAfter(PollWait + TimeSpan.FromSeconds(60));

            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(peer.Url, query));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", peer.Secret);
            request.Headers.Add("Mimir-Node", NodeId);

            JsonDocument json;

            using (var response = await ClientOf(Loop).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false))
            {

                if (response.StatusCode == HttpStatusCode.Unauthorized)
                    throw new ReplicationRetryException($"{peer.Url} does not accept the secret: it has no peer with it, or another one.");

                if (response.StatusCode == HttpStatusCode.NotFound)
                    throw new ReplicationRetryException($"{peer.Url} does not replicate: it knows no peers.");

                response.EnsureSuccessStatusCode();

                await using var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                json = await JsonDocument.ParseAsync(body, cancellationToken: timeout.Token).ConfigureAwait(false);

            }

            using (json)
            {

                var root  = json.RootElement;
                var node  = root.TryGetProperty("node", out var n) ? n.GetString() : null;

                if (!ReplicationLog.IsId(node))
                    throw new InvalidDataException($"{peer.Url} sent no node id.");

                if (node == NodeId)
                    throw new ReplicationRetryException($"{peer.Url} is this server itself.");

                Loop.NodeId = node;

                // Another server under the same name: everything of it, from the start.
                if (cursor.Node is not null && cursor.Node != node)
                {
                    logger.Log(LogLevel.Warning, $"Replication: {peer.Name} is another server now ({cursor.Node} before, {node} now): all of it is looked at again.");
                    SetCursor(peer.Name, new Cursor(node, 0));
                    SaveCursors();
                    return true;
                }

                cursor = cursor with { Node = node };

                var last  = root.TryGetProperty("last", out var l) && l.TryGetInt64(out var lastSequence) ? lastSequence : 0;
                var more  = root.TryGetProperty("more", out var m) && m.ValueKind == JsonValueKind.True;

                try
                {

                    foreach (var element in root.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array
                                                ? entries.EnumerateArray()
                                                : default)
                    {

                        if (!ReplicationLog.TryRead(element, out var entry))
                            throw new InvalidDataException($"{peer.Url} sent a change that is none: {element.GetRawText()}");

                        try
                        {

                            var outcome = await ApplyAsync(Loop, entry, CancellationToken).ConfigureAwait(false);

                            if (outcome != Outcome.Ignored)
                                Interlocked.Increment(ref Loop.Applied);

                            if (outcome == Outcome.Conflict)
                                Interlocked.Increment(ref Loop.Conflicts);

                        }
                        catch (Exception e) when (e is VirtualFileSystemException { Error: not VirtualFileSystemError.Unavailable } or InvalidDataException)
                        {
                            // Never to be applied, however often tried: passed over, so that the rest is.
                            logger.Log(LogLevel.Warning, $"Replication from {peer.Name}: {entry.Root}{entry.Path} is passed over: {e.Message}");
                        }

                        cursor = cursor with { Sequence = entry.Sequence };
                        SetCursor(peer.Name, cursor);

                    }

                    SetCursor(peer.Name, cursor);

                }
                finally
                {
                    SaveCursors();
                }

                Loop.LastContact  = clock.GetUtcNow();
                Loop.Behind       = Math.Max(0, last - cursor.Sequence);

                if (!more)
                    Interlocked.Exchange(ref Loop.Settled, known);

                return more;

            }

        }

        #endregion

        #region (private) FetchAsync(Loop, Sha256, Length, ...)

        /// <summary>
        /// The content of a file, into a file of its own: from a file here with
        /// the same bytes, or else from the peer - checked against its SHA-256.
        /// </summary>
        private async Task<String> FetchAsync(PeerLoop           Loop,
                                              String             Sha256,
                                              Int64              Length,
                                              CancellationToken  CancellationToken)
        {

            PrivateFiles.CreateDirectory(incoming);

            var file = Path.Combine(incoming, $"{Sha256[..16]}-{Guid.NewGuid():N}.part");

            foreach (var entry in Log.WithSha256(Sha256))
            {

                if (Resolve(entry.Root) is not ReplicaRoot root || !root.Storage.IsAvailable)
                    continue;

                try
                {

                    if (await root.Storage.StatAsync(entry.Path, CancellationToken).ConfigureAwait(false) is not { IsDirectory: false } stat || stat.Length != Length)
                        continue;

                    await using var local = await root.Storage.OpenReadAsync(entry.Path, CancellationToken).ConfigureAwait(false);

                    if (await CopyCheckedAsync(local, file, Sha256, CancellationToken).ConfigureAwait(false))
                        return file;

                }
                catch (VirtualFileSystemException)
                { }
                catch (IOException)
                { }

            }

            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Loop.Peer.Url, $"api/v1/replication/content/{Sha256}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Loop.Peer.Secret);
            request.Headers.Add("Mimir-Node", NodeId);

            using var response = await ClientOf(Loop).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, CancellationToken).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new ReplicationRetryException($"{Loop.Peer.Name} has no file with the SHA-256 {Sha256} any more: it changed again.");

            response.EnsureSuccessStatusCode();

            await using (var body = await response.Content.ReadAsStreamAsync(CancellationToken).ConfigureAwait(false))
            {
                if (!await CopyCheckedAsync(body, file, Sha256, CancellationToken).ConfigureAwait(false))
                    throw new ReplicationRetryException($"What {Loop.Peer.Name} sent as {Sha256} has another SHA-256.");
            }

            return file;

        }

        private static async Task<Boolean> CopyCheckedAsync(Stream             Source,
                                                            String             File,
                                                            String             Sha256,
                                                            CancellationToken  CancellationToken)
        {

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            try
            {

                await using (var target = new FileStream(File, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
                {

                    var buffer = new Byte[81920];
                    Int32 read;

                    while ((read = await Source.ReadAsync(buffer, CancellationToken).ConfigureAwait(false)) > 0)
                    {
                        hash.AppendData(buffer, 0, read);
                        await target.WriteAsync(buffer.AsMemory(0, read), CancellationToken).ConfigureAwait(false);
                    }

                }

                if (Convert.ToHexStringLower(hash.GetHashAndReset()) == Sha256)
                    return true;

            }
            catch
            {
                TryDelete(File);
                throw;
            }

            TryDelete(File);
            return false;

        }

        private static void TryDelete(String File)
        {
            try
            {
                System.IO.File.Delete(File);
            }
            catch (IOException)
            { }
            catch (UnauthorizedAccessException)
            { }
        }

        #endregion

        #region (private) ClientOf(Loop)

        /// <summary>
        /// The HTTP client for the peer: one that trusts what the system
        /// trusts, and its certificate besides where it has a fingerprint.
        /// </summary>
        private static HttpClient ClientOf(PeerLoop Loop)
        {

            lock (Loop)
            {

                if (Loop.Client is not null)
                    return Loop.Client;

                var pinned   = Loop.Peer.Certificate;
                var handler  = new SocketsHttpHandler {
                                   PooledConnectionLifetime  = TimeSpan.FromMinutes(10),
                                   ConnectTimeout            = TimeSpan.FromSeconds(15)
                               };

                handler.SslOptions.RemoteCertificateValidationCallback = (sender, certificate, chain, errors) =>
                    Trusts(pinned, certificate, errors);

                return Loop.Client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };

            }

        }

        #endregion

        #region (internal static) Trusts(Pinned, Certificate, Errors)

        /// <summary>
        /// Whether a peer's certificate is taken: one the system trusts for the
        /// peer's name, or the very one whose SHA-256 was pinned.
        /// </summary>
        /// <remarks>
        /// Both, and not the pin alone, as a sync client does it: a peer that
        /// had a self-signed certificate and gets one from an ACME certificate
        /// authority - which renews it every few weeks - is still taken. The
        /// pin is what lets a certificate in that nobody vouches for; it keeps
        /// none out that somebody the system trusts vouches for.
        /// </remarks>
        internal static Boolean Trusts(String?                       Pinned,
                                       System.Security.Cryptography.X509Certificates.X509Certificate?  Certificate,
                                       SslPolicyErrors               Errors)

            => Errors == SslPolicyErrors.None ||
               (Pinned is not null &&
                Certificate is not null &&
                CryptographicOperations.FixedTimeEquals(Convert.FromHexString(Pinned), SHA256.HashData(Certificate.GetRawCertData())));

        #endregion

        #region (private) Cursors

        private String? CursorsFilePath
            => Log.Directory is not null ? Path.Combine(Log.Directory, "cursors.json") : null;

        private Cursor CursorOf(String Peer)
        {
            lock (padlock)
                return cursors.TryGetValue(Peer, out var cursor) ? cursor : new Cursor(null, 0);
        }

        private void SetCursor(String Peer, Cursor Cursor)
        {
            lock (padlock)
                cursors[Peer] = Cursor;
        }

        private void ResetCursors()
        {

            lock (padlock)
                foreach (var peer in cursors.Keys.ToArray())
                    cursors[peer] = cursors[peer] with { Sequence = 0 };

            SaveCursors();

        }

        private void LoadCursors()
        {

            if (CursorsFilePath is String file && JsonFile.Read<CursorsFile>(file) is CursorsFile read)
                foreach (var cursor in read.Cursors ?? [])
                    cursors[cursor.Peer] = new Cursor(cursor.Node, cursor.Sequence);

        }

        private void SaveCursors()
        {

            if (CursorsFilePath is not String file)
                return;

            CursorsFile content;

            lock (padlock)
                content = new CursorsFile([ .. cursors.OrderBy(pair => pair.Key, StringComparer.Ordinal).
                                                       Select (pair => new CursorRecord(pair.Key, pair.Value.Node, pair.Value.Sequence)) ]);

            try
            {
                JsonFile.Write(file, content);
            }
            catch (IOException e)
            {
                logger.Log(LogLevel.Warning, $"Replication: '{file}' cannot be written: {e.Message}");
            }

        }

        #endregion


        #region DisposeAsync()

        public async ValueTask DisposeAsync()
        {

            fileSystem.Journal.Recorded  -= onRecorded;
            fileSystem.Accounts.Changed  -= onAccount;
            fileSystem.Mounts.Changed    -= onMounts;
            sshKeys.Changed              -= onSshKeys;
            totp.Changed                 -= onTotp;
            passkeys.Changed             -= onPasskeys;
            shares.Changed               -= onShare;
            Peers.Changed                -= onPeer;

            stop.Cancel();
            work.Writer.TryComplete();

            PeerLoop[] running;

            lock (padlock)
                running = [ .. loops.Values ];

            foreach (var task in new[] { worker, scanner }.Concat(running.Select(loop => loop.Task)))
            {
                if (task is null)
                    continue;
                try
                {
                    await task.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                { }
            }

            foreach (var loop in running)
                loop.Client?.Dispose();

            SaveCursors();

            stop.Dispose();

        }

        #endregion

    }

}
