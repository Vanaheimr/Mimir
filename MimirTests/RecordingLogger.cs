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

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir.Tests
{

    /// <summary>
    /// A log that keeps every line, for a test to look at what the server wrote.
    /// </summary>
    public sealed class RecordingLogger : ILogger
    {

        private readonly ConcurrentQueue<(LogLevel Level, String Message)> lines = new();

        /// <inheritdoc/>
        public void Log(LogLevel Level, String Message)

            => lines.Enqueue((Level, Message));

        /// <summary>
        /// The lines written at the given level, oldest first.
        /// </summary>
        public String[] At(LogLevel Level)

            => [ .. lines.Where(line => line.Level == Level).Select(line => line.Message) ];

    }

}
