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
using System.Collections.Concurrent;

using org.GraphDefined.Vanaheimr.Mimir.SyncProtocol;

using static org.GraphDefined.Vanaheimr.Mimir.SyncProtocol.SyncWire;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir.SyncClient
{

    /// <summary>
    /// The sync subsystem of one server, over its channel: requests that run
    /// side by side, each with an id of its own, and their answers.
    /// </summary>
    internal sealed class SyncConnection : IAsyncDisposable
    {

        #region (private class) Pending

        private sealed class Pending(Func<Byte[], Task>? OnData)
        {

            public TaskCompletionSource<Dictionary<String, Object?>> Done { get; } = new (TaskCreationOptions.RunContinuationsAsynchronously);

            public Func<Byte[], Task>?  OnData    { get; } = OnData;

            /// <summary>
            /// When something last came for it: the time it may take is counted
            /// from then on, so that a long download is no timeout.
            /// </summary>
            public Int64                LastHeard { get; set; } = Environment.TickCount64;

        }

        #endregion

        #region Data

        private readonly ConcurrentDictionary<Int64, Pending>  pending = new();
        private          ISyncChannel?                         channel;
        private          Int64                                 lastId;
        private volatile String?                               closed;

        #endregion

        #region Properties

        /// <summary>
        /// The server.
        /// </summary>
        public SyncServer  Server   { get; }

        /// <summary>
        /// Whether the channel is still there.
        /// </summary>
        public Boolean     IsOpen   => closed is null && channel is not null;

        #endregion

        #region Constructor(s)

        private SyncConnection(SyncServer Server)
        {
            this.Server = Server;
        }

        #endregion


        #region (static) OpenAsync(Server, Login, Opener, CancellationToken)

        /// <summary>
        /// The connection to the server, over a channel the program opens.
        /// </summary>
        public static async Task<SyncConnection> OpenAsync(SyncServer         Server,
                                                           String             Login,
                                                           SyncChannelOpener  Opener,
                                                           CancellationToken  CancellationToken)
        {

            var connection = new SyncConnection(Server);

            connection.channel = await Opener(Server, Login, connection.ReceivedAsync, connection.Close, CancellationToken).ConfigureAwait(false);

            return connection;

        }

        #endregion

        #region RequestAsync(Op, Arguments, Timeout, OnData, CancellationToken)

        /// <summary>
        /// A request, and the result of its answer: a <see cref="MimirApiException"/>
        /// where the server refused it, a <see cref="ServerFailedException"/>
        /// where the channel went or nothing came in time.
        /// </summary>
        /// <param name="Op">What is asked.</param>
        /// <param name="Arguments">With what.</param>
        /// <param name="Timeout">How long the server may stay silent.</param>
        /// <param name="OnData">Where the pieces of a file go, as they come.</param>
        /// <param name="CancellationToken">Stops it; the server is told.</param>
        public Task<Dictionary<String, Object?>> RequestAsync(String                                      Op,
                                                              IEnumerable<KeyValuePair<String, Object?>>  Arguments,
                                                              TimeSpan                                    Timeout,
                                                              Func<Byte[], Task>?                         OnData             = null,
                                                              CancellationToken                           CancellationToken  = default)

            => RunAsync(Op, Arguments, Timeout, OnData, Upload: null, CancellationToken);

        #endregion

        #region PutAsync(Arguments, Source, Length, Timeout, CancellationToken)

        /// <summary>
        /// An upload: the request, then the file in pieces, then its result.
        /// The pieces stop where the server refused it before they were all sent.
        /// </summary>
        public Task<Dictionary<String, Object?>> PutAsync(IEnumerable<KeyValuePair<String, Object?>>  Arguments,
                                                          String                                      Source,
                                                          Int64                                       Length,
                                                          TimeSpan                                    Timeout,
                                                          CancellationToken                           CancellationToken)

            => RunAsync("put", Arguments, Timeout, OnData: null, Upload: (Source, Length), CancellationToken);

        #endregion


        #region (private) RunAsync(...)

        private async Task<Dictionary<String, Object?>> RunAsync(String                                      Op,
                                                                 IEnumerable<KeyValuePair<String, Object?>>  Arguments,
                                                                 TimeSpan                                    Timeout,
                                                                 Func<Byte[], Task>?                         OnData,
                                                                 (String File, Int64 Length)?                Upload,
                                                                 CancellationToken                           CancellationToken)
        {

            if (closed is String why || channel is null)
                throw new ServerFailedException(Server, closed ?? "The SSH channel is not open.");

            var id       = Interlocked.Increment(ref lastId);
            var request  = new Pending(OnData);

            pending[id] = request;

            try
            {

                await SendAsync(Encode([ Pair("id", id), Pair("op", Op), .. Arguments ]), CancellationToken).ConfigureAwait(false);

                if (Upload is (String file, Int64 length))
                    await SendFileAsync(id, request, file, length, CancellationToken).ConfigureAwait(false);

                request.LastHeard = Environment.TickCount64;

                // Wait for the answer - as long as the server is not silent
                // for longer than it may be.
                while (true)
                {

                    var left = TimeSpan.FromMilliseconds(request.LastHeard + (Int64) Timeout.TotalMilliseconds - Environment.TickCount64);

                    if (left <= TimeSpan.Zero)
                        throw new ServerFailedException(Server, "no answer in time");

                    try
                    {
                        return await request.Done.Task.WaitAsync(left < TimeSpan.FromSeconds(5) ? left : TimeSpan.FromSeconds(5),
                                                                 CancellationToken).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        // Look again: something may have come meanwhile.
                    }

                }

            }
            catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
            {

                // The server is told, so that it stops waiting, or sending.
                if (closed is null)
                    _ = SendAsync(Encode([ Pair("id", Interlocked.Increment(ref lastId)), Pair("op", "cancel"), Pair("of", id) ]), CancellationToken.None).
                            ContinueWith(_ => { }, TaskScheduler.Default);

                throw;

            }
            finally
            {
                pending.TryRemove(id, out _);
            }

        }

        #endregion

        #region (private) SendFileAsync(Id, Request, File, Length, CancellationToken)

        private async Task SendFileAsync(Int64              Id,
                                         Pending            Request,
                                         String             File,
                                         Int64              Length,
                                         CancellationToken  CancellationToken)
        {

            await using var source = new FileStream(File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);

            var buffer  = new Byte[PieceSize];
            var left    = Length;

            while (left > 0)
            {

                // Refused already - "not the version you knew", no room: no
                // more of it.
                if (Request.Done.Task.IsCompleted)
                    return;

                var read = await source.ReadAtLeastAsync(buffer.AsMemory(0, (Int32) Math.Min(buffer.Length, left)),
                                                         (Int32) Math.Min(buffer.Length, left),
                                                         throwOnEndOfStream: false,
                                                         CancellationToken).ConfigureAwait(false);

                if (read == 0)
                    throw new IOException($"'{File}' is shorter now than the {Length} bytes it had.");

                await SendAsync(Encode([ Pair("id", Id), Pair("data", buffer.AsMemory(0, read)) ]), CancellationToken).ConfigureAwait(false);

                left -= read;

            }

        }

        #endregion

        #region (private) SendAsync(Message, CancellationToken)

        private async Task SendAsync(Byte[]             Message,
                                     CancellationToken  CancellationToken)
        {

            if (channel is not ISyncChannel open || closed is not null)
                throw new ServerFailedException(Server, closed ?? "The SSH channel is not open.");

            try
            {
                await open.SendAsync(Message, CancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException and not ServerFailedException)
            {
                Close($"The SSH channel failed: {e.Message}");
                throw new ServerFailedException(Server, $"The SSH channel failed: {e.Message}", e);
            }

        }

        #endregion

        #region (private) ReceivedAsync(Bytes) / Close(Why)

        private async Task ReceivedAsync(Byte[] Bytes)
        {

            Dictionary<String, Object?> message;
            Int64                       id;

            try
            {
                message  = Decode(Bytes);
                id       = Number(message, "id") ?? throw new FormatException("A message has an 'id'.");
            }
            catch (FormatException e)
            {
                Close($"The server sent what is no message of {SyncWire.Subprotocol}: {e.Message}");
                return;
            }

            if (!pending.TryGetValue(id, out var request))
                return;

            request.LastHeard = Environment.TickCount64;

            try
            {

                if (message.ContainsKey("data"))
                {
                    if (request.OnData is not null)
                        await request.OnData(SyncWire.Bytes(message, "data") ?? []).ConfigureAwait(false);
                    return;
                }

                if (Map(message, "error") is Dictionary<String, Object?> error)
                {
                    request.Done.TrySetException(new MimirApiException((HttpStatusCode) (Number(error, "status") ?? 500),
                                                                       Text(error, "code"),
                                                                       Text(error, "message") ?? $"{Server} refused."));
                    return;
                }

                request.Done.TrySetResult(Map(message, "result") ?? []);

            }
            catch (Exception e)
            {
                // Where the pieces could not be written - the disk is full: the
                // request fails, and the next one asks anew.
                request.Done.TrySetException(e);
            }

        }

        /// <summary>
        /// The channel went: what waits for an answer gets none.
        /// </summary>
        private void Close(String Why)
        {

            closed ??= Why;

            foreach (var request in pending.Values)
                request.Done.TrySetException(new ServerFailedException(Server, Why));

        }

        #endregion

        #region DisposeAsync()

        public async ValueTask DisposeAsync()
        {

            Close("The connection was closed.");

            if (Interlocked.Exchange(ref channel, null) is ISyncChannel open)
            {
                try
                {
                    await open.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Gone already.
                }
            }

        }

        #endregion

    }

}
