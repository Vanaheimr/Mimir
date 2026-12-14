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

namespace org.GraphDefined.Vanaheimr.Mimir.SyncClient
{

    /// <summary>
    /// The channel of the sync subsystem of a server's SSH,
    /// <c>mimir-sync@graphdefined.com</c>, as the program opened it: it carries
    /// whole messages, the library's CBOR, in both directions.
    /// </summary>
    /// <remarks>
    /// The library speaks no SSH: the program signs in - with the login's key,
    /// or its one-time passwords - checks the server's host key, asks for the
    /// subsystem with the subprotocol <see cref="ISyncChannel.Subprotocol"/>,
    /// and hands each message that comes to the library, one after the other.
    /// </remarks>
    public interface ISyncChannel : IAsyncDisposable
    {

        /// <summary>
        /// The subprotocol the channel is asked for with.
        /// </summary>
        public const String Subprotocol  = SyncProtocol.SyncWire.Subprotocol;

        /// <summary>
        /// The subsystem the channel is of.
        /// </summary>
        public const String Subsystem    = SyncProtocol.SyncWire.Subsystem;

        /// <summary>
        /// Send a message - as one BINARY message of the channel.
        /// </summary>
        Task SendAsync(Byte[]             Message,
                       CancellationToken  CancellationToken);

    }

    /// <summary>
    /// Opens the channel of the sync subsystem of a server.
    /// </summary>
    /// <param name="Server">The server: ssh://host:port/, and the SHA-256 fingerprint of its host key, where it is known.</param>
    /// <param name="Login">Who signs in.</param>
    /// <param name="Received">Every message that comes - awaited before the next is handed on.</param>
    /// <param name="Closed">Called once the channel is gone, with why.</param>
    /// <param name="CancellationToken">Stops the opening.</param>
    /// <returns>The channel. Where the server refuses the sign-in, a <see cref="MimirApiException"/> with 401; where it cannot be reached, anything else.</returns>
    public delegate Task<ISyncChannel> SyncChannelOpener(SyncServer             Server,
                                                         String                 Login,
                                                         Func<Byte[], Task>     Received,
                                                         Action<String>         Closed,
                                                         CancellationToken      CancellationToken);

}
