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

using System.IO.Pipelines;
using System.Collections.Concurrent;

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Hermod.SSH;
using org.GraphDefined.Vanaheimr.Hermod.Messaging;

using org.GraphDefined.Vanaheimr.Mimir.SyncProtocol;

using static org.GraphDefined.Vanaheimr.Mimir.SyncProtocol.SyncWire;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// The sync subsystem of SSH, <c>mimir-sync@graphdefined.com</c>: all a
    /// sync client needs - the feed, the state of a file, the other servers,
    /// files down and up, directories, removals and moves - as CBOR messages
    /// over one channel, beside SFTP on the same connection. Who signed in to
    /// SSH, with a key or one-time passwords, is who it acts for.
    /// </summary>
    /// <remarks>
    /// Its messages are those of <see cref="SyncWire"/>; the README of Mimir
    /// has them all. Requests run side by side: a feed that waits for a change
    /// holds up no download. A file goes up into a file of its own beside the
    /// one it replaces, as over HTTP, and takes its place only once it is all
    /// there and has the SHA-256 the client said - the If-Match of the client
    /// asked once more right before.
    /// </remarks>
    public sealed class MimirSyncSubsystem
    {

        #region (private classes) Peer / Running

        /// <summary>
        /// A client: one channel, and what runs for it.
        /// </summary>
        private sealed class Peer(SshMessageConnection  Connection,
                                  String                Login)
        {
            public SshMessageConnection                  Connection  { get; } = Connection;
            public String                                Login       { get; } = Login;
            public ConcurrentDictionary<Int64, Running>  Running     { get; } = new();
            public CancellationTokenSource               Gone        { get; } = new();
        }

        /// <summary>
        /// A request that runs; for an upload, the pipe its pieces go into.
        /// </summary>
        private sealed class Running(CancellationTokenSource Cancel)
        {
            public CancellationTokenSource  Cancel  { get; } = Cancel;
            public Pipe?                    Pipe    { get; init; }
            public Int64                    Left    { get; set; }
        }

        #endregion

        #region Data

        private readonly SshMessageServer                                messages;
        private readonly ConcurrentDictionary<SshMessageConnection, Peer>  peers = new();

        #endregion

        #region Properties

        /// <summary>
        /// The file system it serves.
        /// </summary>
        public VirtualFileSystem  FileSystem   { get; }

        /// <summary>
        /// The replication, whose journal is the feed; null where this server
        /// keeps none - then there is no feed.
        /// </summary>
        public Replicator?        Replication  { get; }

        /// <summary>
        /// Where it logs to.
        /// </summary>
        public ILogger            Logger       { get; }

        /// <summary>
        /// How many requests of one client run at the same time at most.
        /// </summary>
        public Int32              MaxRequests  { get; init; } = 64;

        /// <summary>
        /// What serves the subsystem's channel: for <see cref="SshSubsystemFactory"/>.
        /// </summary>
        public SshSubsystemHandler Handler
            => messages.Handler;

        /// <summary>
        /// How many clients are connected.
        /// </summary>
        public Int32              Clients
            => peers.Count;

        #endregion

        #region Constructor(s)

        /// <summary>
        /// The sync subsystem of the given file system.
        /// </summary>
        public MimirSyncSubsystem(VirtualFileSystem  FileSystem,
                                  Replicator?        Replication,
                                  ILogger            Logger)
        {

            this.FileSystem   = FileSystem;
            this.Replication  = Replication;
            this.Logger       = Logger;

            messages = new SshMessageServer(new SshMessageServerOptions {
                                                Subsystem        = SyncWire.Subsystem,
                                                Subprotocols     = [ SyncWire.Subprotocol ],
                                                PingEvery        = TimeSpan.FromSeconds(30),
                                                // A login syncs from several computers, and
                                                // a computer may come back before its old
                                                // channel is seen to be gone.
                                                DuplicatePolicy  = SshDuplicatePolicy.Parallel,
                                                MaxPerIdentity   = 64
                                            }) {
                           ValidateHello = Hello
                       };

            messages.OnNewConnection          += Opened;
            messages.OnBinaryMessageReceived  += Received;
            messages.OnConnectionClosed       += Closed;

        }

        #endregion


        #region EndAsync(Session, Because)

        /// <summary>
        /// Close the channels of the given SSH session - its login was
        /// removed, its key or one-time password secret taken away - telling
        /// the client why; how many there were.
        /// </summary>
        public async Task<Int32> EndAsync(SshSessionInfo  Session,
                                          String          Because)
        {

            var ending = peers.Keys.Where(connection => ReferenceEquals(connection.Session, Session)).ToArray();

            foreach (var connection in ending)
            {
                try
                {
                    await connection.Close(MessageCloseCode.PolicyViolation, Because).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
                {
                    // Gone already.
                }
            }

            return ending.Length;

        }

        #endregion


        #region (private) Hello(...) / Opened(...) / Closed(...)

        private ValueTask<SshHelloVerdict> Hello(SshMessageServer     Server,
                                                 SshSubsystemContext  Context,
                                                 SshMessageHello      Hello,
                                                 String?              Subprotocol,
                                                 CancellationToken    CancellationToken)
        {

            if (Subprotocol != SyncWire.Subprotocol)
                return ValueTask.FromResult(SshHelloVerdict.Refuse("unsupported-subprotocol", $"This server speaks {SyncWire.Subprotocol}."));

            if (FileSystem.Accounts.Find(Context.Session.Username.ToString()) is null)
                return ValueTask.FromResult(SshHelloVerdict.Refuse("unknown-login", "There is no such login."));

            return ValueTask.FromResult(SshHelloVerdict.Accept(new JObject(new JProperty("node", Replication?.NodeId))));

        }

        private Task Opened(DateTimeOffset        Timestamp,
                            ASshMessageEndpoint   Sender,
                            SshMessageConnection  Connection,
                            CancellationToken     CancellationToken)
        {

            var login = Connection.Session?.Username.ToString() ?? "";

            peers[Connection] = new Peer(Connection, login);

            Logger.Log(LogLevel.Debug, $"'{login}' syncs over SSH from {Connection.RemoteSocket}.");

            return Task.CompletedTask;

        }

        private Task Closed(DateTimeOffset        Timestamp,
                            ASshMessageEndpoint   Sender,
                            SshMessageConnection  Connection,
                            SshMessageCloseInfo   Close,
                            CancellationToken     CancellationToken)
        {

            if (peers.TryRemove(Connection, out var peer))
            {

                peer.Gone.Cancel();

                // An upload that was not all there is not written.
                foreach (var running in peer.Running.Values)
                {
                    running.Cancel.Cancel();
                    running.Pipe?.Writer.Complete(new OperationCanceledException("The client went."));
                }

            }

            return Task.CompletedTask;

        }

        #endregion

        #region (private) Received(...)

        /// <summary>
        /// A message of a client - one after the other, as they came: a piece
        /// of an upload is written before the next message is read, so that a
        /// slow disk slows down the client, and nothing piles up here.
        /// </summary>
        private async Task Received(DateTimeOffset        Timestamp,
                                    ASshMessageEndpoint   Sender,
                                    SshMessageConnection  Connection,
                                    Byte[]                Bytes,
                                    CancellationToken     CancellationToken)
        {

            if (!peers.TryGetValue(Connection, out var peer))
                return;

            Dictionary<String, Object?> message;
            Int64                       id;

            try
            {
                message  = Decode(Bytes);
                id       = Number(message, "id") ?? throw new FormatException("A message has an 'id'.");
            }
            catch (FormatException e)
            {
                Logger.Log(LogLevel.Warning, $"'{peer.Login}' sent what is no message of the sync subsystem, and is cut off: {MimirServer.Printable(e.Message, 200)}");
                await Connection.Close(MessageCloseCode.ProtocolError, e.Message, CancellationToken: CancellationToken).ConfigureAwait(false);
                return;
            }

            #region A piece of an upload

            if (message.ContainsKey("data"))
            {

                // Of an upload that ended already - refused, or cancelled: away with it.
                if (!peer.Running.TryGetValue(id, out var upload) || upload.Pipe is not Pipe pipe)
                    return;

                var piece = SyncWire.Bytes(message, "data") ?? [];

                if (piece.Length > upload.Left)
                {
                    await pipe.Writer.CompleteAsync(new InvalidDataException("More came than the length the upload said.")).ConfigureAwait(false);
                    return;
                }

                upload.Left -= piece.Length;

                try
                {

                    await pipe.Writer.WriteAsync(piece, peer.Gone.Token).ConfigureAwait(false);

                    if (upload.Left == 0)
                        await pipe.Writer.CompleteAsync().ConfigureAwait(false);

                }
                catch (Exception e) when (e is OperationCanceledException or InvalidOperationException)
                {
                    // The writing ended already: it answers for itself.
                }

                return;

            }

            #endregion

            var op = Text(message, "op") ?? "";

            #region cancel

            if (op == "cancel")
            {

                if (Number(message, "of") is Int64 of && peer.Running.TryGetValue(of, out var cancelled))
                {
                    cancelled.Cancel.Cancel();
                    cancelled.Pipe?.Writer.Complete(new OperationCanceledException("The client cancelled the upload."));
                }

                return;

            }

            #endregion

            if (peer.Running.Count >= MaxRequests)
            {
                await SendAsync(peer, Failure(id, 503, "TooManyRequests", $"No more than {MaxRequests} requests at a time.")).ConfigureAwait(false);
                return;
            }

            var cancel   = CancellationTokenSource.CreateLinkedTokenSource(peer.Gone.Token);
            var running  = op == "put"
                               ? new Running(cancel) {
                                     Pipe = new Pipe(new PipeOptions(pauseWriterThreshold:  4 * PieceSize * 4,
                                                                     resumeWriterThreshold: 2 * PieceSize * 4,
                                                                     useSynchronizationContext: false))
                                 }
                               : new Running(cancel);

            if (op == "put")
                running.Left = Number(message, "length") ?? 0;

            if (!peer.Running.TryAdd(id, running))
            {
                cancel.Dispose();
                await SendAsync(peer, Failure(id, 400, "BadRequest", $"The request {id} runs already: every request has an id of its own.")).ConfigureAwait(false);
                return;
            }

            // An upload of nothing has all its content already.
            if (op == "put" && running.Left == 0)
                await running.Pipe!.Writer.CompleteAsync().ConfigureAwait(false);

            _ = Task.Run(() => ServeAsync(peer, id, op, message, running));

        }

        #endregion

        #region (private) ServeAsync(Peer, Id, Op, Message, Running)

        private async Task ServeAsync(Peer                         Peer,
                                      Int64                        Id,
                                      String                       Op,
                                      Dictionary<String, Object?>  Message,
                                      Running                      Running)
        {

            var token = Running.Cancel.Token;

            try
            {

                if (FileSystem.Accounts.Find(Peer.Login) is not Account account)
                {
                    await SendAsync(Peer, Failure(Id, 401, "Unauthorized", $"There is no login '{Peer.Login}' any more.")).ConfigureAwait(false);
                    return;
                }

                var view    = FileSystem.For(account);

                var result  = Op switch {
                                  "feed"     => await FeedAsync  (view, Message, token).ConfigureAwait(false),
                                  "state"    =>       State      (view, Message),
                                  "servers"  =>       Servers    (),
                                  "get"      => await GetAsync   (Peer, Id, view, Message, token).ConfigureAwait(false),
                                  "put"      => await PutAsync   (Peer, view, Message, Running, token).ConfigureAwait(false),
                                  "mkdir"    => await MkdirAsync (Peer, view, Message, token).ConfigureAwait(false),
                                  "delete"   => await DeleteAsync(Peer, view, Message, token).ConfigureAwait(false),
                                  "move"     => await MoveAsync  (Peer, view, Message, token).ConfigureAwait(false),
                                  _          => throw new Refusal(400, "BadRequest", $"'{Op}' is no request of {SyncWire.Subprotocol}.")
                              };

                await SendAsync(Peer, Encode([ Pair("id", Id), Pair("result", result) ])).ConfigureAwait(false);

            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Cancelled by the client, or the client went: nobody to tell.
            }
            catch (Refusal e)
            {
                await SendAsync(Peer, Failure(Id, e.Status, e.Code, e.Message)).ConfigureAwait(false);
            }
            catch (VirtualFileSystemException e)
            {
                await SendAsync(Peer, Failure(Id, (Int32) MimirServer.StatusOf(e.Error).Code, e.Error.ToString(), e.Message)).ConfigureAwait(false);
            }
            catch (FormatException e)
            {
                await SendAsync(Peer, Failure(Id, 400, "BadRequest", e.Message)).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                Logger.Log(LogLevel.Warning, $"A request of '{Peer.Login}' over SSH failed: {MimirServer.Printable(e.Message, 200)}");
                await SendAsync(Peer, Failure(Id, 500, "InternalError", e.Message)).ConfigureAwait(false);
            }
            finally
            {
                Peer.Running.TryRemove(Id, out _);
                Running.Pipe?.Reader.Complete();
                Running.Cancel.Dispose();
            }

        }

        #endregion


        #region (private) FeedAsync / State / Servers

        private async Task<IEnumerable<KeyValuePair<String, Object?>>> FeedAsync(FileSystemView               View,
                                                                                 Dictionary<String, Object?>  Message,
                                                                                 CancellationToken            CancellationToken)
        {

            var replicator  = Replication ?? throw new Refusal(404, "NotFound", "This server keeps no journal for sync clients.");

            var since       = Text(Message, "since");

            if (since is not null && !SyncFeed.IsCursor(since))
                throw new Refusal(400, "BadRequest", $"'{since}' is no cursor: give the one the last answer had.");

            var below       = Text(Message, "path") is String text ? PathOf(text) : (VirtualPath?) null;
            var max         = (Int32) Math.Min(Number(Message, "max") ?? SyncFeed.DefaultMax, Int32.MaxValue);
            var wait        = TimeSpan.FromSeconds(Math.Min(Number(Message, "wait") ?? 0, (Int64) SyncFeed.MaxWait.TotalSeconds));

            var page        = await SyncFeed.ReadAsync(replicator, View, since, below, max, wait, CancellationToken).ConfigureAwait(false);

            return [
                Pair("node",    page.Node),
                Pair("cursor",  page.Cursor),
                Pair("reset",   page.Reset),
                Pair("more",    page.More),
                Pair("places",  page.Places.Select(place => (Object) new[] { Pair("path", place.Path.ToString()), Pair("canWrite", place.CanWrite) }).ToArray()),
                Pair("states",  page.States.Select(state => (Object) StateOf(state.Path, state.State)).ToArray())
            ];

        }

        private IEnumerable<KeyValuePair<String, Object?>> State(FileSystemView               View,
                                                                 Dictionary<String, Object?>  Message)
        {

            var replicator  = Replication ?? throw new Refusal(404, "NotFound", "This server keeps no journal for sync clients.");
            var path        = PathOf(Text(Message, "path"));

            return SyncFeed.StateOf(replicator, View, path) is ReplicaState state
                       ? [ Pair("node", replicator.NodeId), Pair("state", StateOf(path, state)) ]
                       : throw new Refusal(404, "NotFound", $"The journal of this server knows nothing of '{path}'.");

        }

        private IEnumerable<KeyValuePair<String, Object?>> Servers()

            => [
                   Pair("node",     Replication?.NodeId),
                   Pair("servers",  (Replication?.Peers.All ?? []).Select(peer => (Object) new[] {
                                                                                Pair("name",         peer.Name),
                                                                                Pair("url",          peer.Url.ToString()),
                                                                                Pair("certificate",  peer.Certificate)
                                                                            }).ToArray())
               ];

        #endregion

        #region (private) GetAsync(Peer, Id, View, Message, CancellationToken)

        /// <summary>
        /// A file, in pieces - each sent once the one before is - and then
        /// how long it was, and its version.
        /// </summary>
        private async Task<IEnumerable<KeyValuePair<String, Object?>>> GetAsync(Peer                         Peer,
                                                                                Int64                        Id,
                                                                                FileSystemView               View,
                                                                                Dictionary<String, Object?>  Message,
                                                                                CancellationToken            CancellationToken)
        {

            var path   = PathOf(Text(Message, "path"));
            var entry  = await View.StatAsync(path, CancellationToken).ConfigureAwait(false);

            if (entry.IsDirectory)
                throw new VirtualFileSystemException(VirtualFileSystemError.IsADirectory, $"'{path}' is a directory.");

            var sent    = 0L;
            var buffer  = new Byte[PieceSize];

            await using (var file = await View.OpenReadAsync(path, CancellationToken).ConfigureAwait(false))
            {
                while (true)
                {

                    var read = await file.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, CancellationToken).ConfigureAwait(false);

                    if (read == 0)
                        break;

                    await SendAsync(Peer, Encode([ Pair("id", Id), Pair("data", buffer.AsMemory(0, read)) ]), CancellationToken).ConfigureAwait(false);

                    sent += read;

                    if (read < buffer.Length)
                        break;

                }
            }

            return [
                Pair("length",  sent),
                Pair("etag",    entry.ETag),
                Pair("sha256",  entry.Sha256 is String sha256 ? Convert.FromHexString(sha256) : null)
            ];

        }

        #endregion

        #region (private) PutAsync(Peer, View, Message, Running, CancellationToken)

        /// <summary>
        /// A file, from the pieces that follow the request, streamed to the
        /// disk as they come - into a file of its own beside the one it
        /// replaces, which it replaces once it is all there with its SHA-256.
        /// </summary>
        private async Task<IEnumerable<KeyValuePair<String, Object?>>> PutAsync(Peer                         Peer,
                                                                                FileSystemView               View,
                                                                                Dictionary<String, Object?>  Message,
                                                                                Running                      Running,
                                                                                CancellationToken            CancellationToken)
        {

            var path       = PathOf(Text(Message, "path"));
            var length     = Number(Message, "length") ?? throw new Refusal(400, "BadRequest", "An upload says its 'length'.");
            var sha256     = Bytes (Message, "sha256") is { Length: 32 } hash
                                 ? Convert.ToHexStringLower(hash)
                                 : throw new Refusal(400, "BadRequest", "An upload says its 'sha256': the 32 bytes of it.");
            var modified   = Time  (Message, "modified");
            var ifMatch    = Text  (Message, "ifMatch");
            var onlyIfNew  = Flag  (Message, "onlyIfNew");

            var existed    = await TryStatAsync(View, path, CancellationToken).ConfigureAwait(false) is not null;

            FileEntry written;

            try
            {
                written = await View.WriteAsync(path,
                                                Running.Pipe!.Reader.AsStream(),
                                                new WriteConditions {
                                                    Overwrite     = !onlyIfNew,
                                                    Precondition  = IfMatch(ifMatch, path),
                                                    Length        = length,
                                                    Sha256        = sha256,
                                                    LastModified  = modified
                                                },
                                                CancellationToken).ConfigureAwait(false);
            }
            catch (VirtualFileSystemException e) when (e.Error == VirtualFileSystemError.AlreadyExists && onlyIfNew)
            {
                throw new Refusal(412, "AlreadyExists", $"'{path}' exists already.");
            }

            Logger.Log(LogLevel.Info, $"'{Peer.Login}' {(existed ? "replaced" : "uploaded")} {path} over SSH ({written.Length} bytes).");

            // With the version the replication gave it, as over HTTP.
            var recorded = await SyncFeed.RecordedAsync(Replication, View, path, written.Sha256, CancellationToken).ConfigureAwait(false);

            return [ Pair("entry", recorded is null
                                       ? EntryOf(written)
                                       : [ .. EntryOf(written), Pair("version", recorded.Version.Counters.Select(counter => Pair(counter.Key, counter.Value)).ToArray()) ]) ];

        }

        #endregion

        #region (private) MkdirAsync / DeleteAsync / MoveAsync

        private async Task<IEnumerable<KeyValuePair<String, Object?>>> MkdirAsync(Peer                         Peer,
                                                                                  FileSystemView               View,
                                                                                  Dictionary<String, Object?>  Message,
                                                                                  CancellationToken            CancellationToken)
        {

            var path   = PathOf(Text(Message, "path"));
            var entry  = await View.CreateDirectoryAsync(path, CancellationToken).ConfigureAwait(false);

            Logger.Log(LogLevel.Info, $"'{Peer.Login}' made the directory {path} over SSH.");

            return [ Pair("entry", EntryOf(entry)) ];

        }

        private async Task<IEnumerable<KeyValuePair<String, Object?>>> DeleteAsync(Peer                         Peer,
                                                                                   FileSystemView               View,
                                                                                   Dictionary<String, Object?>  Message,
                                                                                   CancellationToken            CancellationToken)
        {

            var path       = PathOf(Text(Message, "path"));
            var recursive  = Flag(Message, "recursive");

            await View.DeleteAsync(path, recursive, IfMatch(Text(Message, "ifMatch"), path), CancellationToken).ConfigureAwait(false);

            Logger.Log(LogLevel.Info, $"'{Peer.Login}' removed {path}{(recursive ? " and everything in it" : "")} over SSH.");

            return [];

        }

        private async Task<IEnumerable<KeyValuePair<String, Object?>>> MoveAsync(Peer                         Peer,
                                                                                 FileSystemView               View,
                                                                                 Dictionary<String, Object?>  Message,
                                                                                 CancellationToken            CancellationToken)
        {

            var from   = PathOf(Text(Message, "from"));
            var to     = PathOf(Text(Message, "to"));
            var entry  = await View.MoveAsync(from, to, Flag(Message, "overwrite"), IfMatch(Text(Message, "ifMatch"), from), CancellationToken).ConfigureAwait(false);

            Logger.Log(LogLevel.Info, $"'{Peer.Login}' moved {from} to {to} over SSH.");

            // With the version the replication gave it at its new path, as an upload.
            var recorded = await SyncFeed.RecordedAsync(Replication, View, to, entry.Sha256, CancellationToken).ConfigureAwait(false);

            return [ Pair("entry", recorded is null
                                       ? EntryOf(entry)
                                       : [ .. EntryOf(entry), Pair("version", recorded.Version.Counters.Select(counter => Pair(counter.Key, counter.Value)).ToArray()) ]) ];

        }

        #endregion


        #region (private) SendAsync(Peer, Message, CancellationToken)

        private async Task SendAsync(Peer               Peer,
                                     Byte[]             Message,
                                     CancellationToken  CancellationToken = default)
        {

            try
            {
                await Peer.Connection.SendBinaryMessage(Message, CancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // The channel went: what was to be sent is nobody's any more.
                Logger.Log(LogLevel.Debug, $"An answer to '{Peer.Login}' over SSH was not sent: {e.Message}");
            }

        }

        #endregion

        #region (private static) Failure / StateOf / EntryOf / PathOf / IfMatch / TryStatAsync

        private static Byte[] Failure(Int64   Id,
                                      Int32   Status,
                                      String  Code,
                                      String  Message)

            => Encode([ Pair("id", Id), Pair("error", new[] { Pair("status", Status), Pair("code", Code), Pair("message", Message) }) ]);

        /// <summary>
        /// The state of a file or directory, as the feed shows it.
        /// </summary>
        private static KeyValuePair<String, Object?>[] StateOf(VirtualPath   Path,
                                                               ReplicaState  State)
        {

            var directory  = State.Kind == ReplicaKind.Directory;
            var shown      = !State.Deleted;

            return [
                Pair("path",      Path.ToString()),
                Pair("type",      directory ? "directory" : "file"),
                Pair("deleted",   State.Deleted),
                Pair("version",   State.Version.Counters.Select(counter => Pair(counter.Key, counter.Value)).ToArray()),
                Pair("modified",  shown              ? new DateTimeOffset(State.Modified, TimeSpan.Zero) : null),
                Pair("size",      shown && !directory ? State.Length                                       : null),
                Pair("etag",      shown && !directory ? SyncFeed.ETagOf(Path, State)                       : null),
                Pair("sha256",    shown && !directory && State.Sha256 is String sha256 ? Convert.FromHexString(sha256) : null)
            ];

        }

        /// <summary>
        /// A file or directory as it is now.
        /// </summary>
        private static KeyValuePair<String, Object?>[] EntryOf(FileEntry Entry)

            => [
                   Pair("path",      Entry.Path.ToString()),
                   Pair("type",      Entry.IsDirectory ? "directory" : "file"),
                   Pair("modified",  Entry.LastModified),
                   Pair("size",      Entry.IsDirectory ? null : Entry.Length),
                   Pair("etag",      Entry.IsDirectory ? null : Entry.ETag),
                   Pair("sha256",    Entry.Sha256 is String sha256 ? Convert.FromHexString(sha256) : null)
               ];

        private static VirtualPath PathOf(String? Text)

            => Text is null
                   ? throw new Refusal(400, "BadRequest", "The request names no path.")
                   : VirtualPath.TryParse(Text, out var path, out var problem)
                         ? path
                         : throw new Refusal(400, "InvalidPath", problem ?? $"'{Text}' is no path.");

        /// <summary>
        /// "Only the version I knew": what If-Match is over HTTP - asked by the
        /// file system right before the change.
        /// </summary>
        private static Precondition? IfMatch(String?      ETag,
                                             VirtualPath  Path)

            => ETag is null
                   ? null
                   : current => current?.ETag is String version && FileHTTP.Matches(ETag, version, Weak: false)
                                    ? null
                                    : $"'{Path}' is not the version 'ifMatch' names.";

        private static async Task<FileEntry?> TryStatAsync(FileSystemView     View,
                                                           VirtualPath        Path,
                                                           CancellationToken  CancellationToken)
        {
            try
            {
                return await View.StatAsync(Path, CancellationToken).ConfigureAwait(false);
            }
            catch (VirtualFileSystemException e) when (e.Error == VirtualFileSystemError.NotFound)
            {
                return null;
            }
        }

        #endregion

        #region (private class) Refusal

        /// <summary>
        /// A request refused, with the status the HTTP API has for it.
        /// </summary>
        private sealed class Refusal(Int32   Status,
                                     String  Code,
                                     String  Message) : Exception(Message)
        {
            public Int32   Status  { get; } = Status;
            public String  Code    { get; } = Code;
        }

        #endregion

    }

}
