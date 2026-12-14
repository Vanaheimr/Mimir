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

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir.SyncClient
{

    /// <summary>
    /// No server could be reached: every one is down, or the network.
    /// </summary>
    public sealed class ServersUnavailableException(String      Message,
                                                    Exception?  Inner = null) : Exception(Message, Inner);


    /// <summary>
    /// The server went away while it was being talked to: what was begun is
    /// to be begun again, on it or another one.
    /// </summary>
    public sealed class ServerFailedException(SyncServer  Server,
                                              String      Message,
                                              Exception?  Inner = null) : Exception(Message, Inner)
    {

        /// <summary>
        /// The server.
        /// </summary>
        public SyncServer Server { get; } = Server;

    }


    /// <summary>
    /// The server refused: an error of Mimir's API, with its status code.
    /// </summary>
    public sealed class MimirApiException(HttpStatusCode  Status,
                                          String?         Error,
                                          String          Message) : Exception(Message)
    {

        /// <summary>
        /// The HTTP status code.
        /// </summary>
        public HttpStatusCode  Status  { get; } = Status;

        /// <summary>
        /// What Mimir calls the error - "NotFound", "PreconditionFailed",
        /// "QuotaExceeded" and so on - where it said.
        /// </summary>
        public String?         Error   { get; } = Error;

    }

}
