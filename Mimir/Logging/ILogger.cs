/*
 * Copyright (c) 2010-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of Vanaheimr Mimir <https://www.github.com/Vanaheimr/Mimir>
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// How much a log entry matters.
    /// </summary>
    public enum LogLevel
    {
        Debug,
        Info,
        Warning,
        Error
    }


    /// <summary>
    /// Where the server says what it does: one line per entry. The program
    /// around the server decides where those go - the console, the journal.
    /// </summary>
    public interface ILogger
    {

        /// <summary>
        /// One entry.
        /// </summary>
        void Log(LogLevel  Level,
                 String    Message);

    }


    /// <summary>
    /// A logger that writes nothing.
    /// </summary>
    public sealed class NullLogger : ILogger
    {

        /// <summary>
        /// The one there is.
        /// </summary>
        public static readonly NullLogger Instance = new();

        private NullLogger() { }

        /// <inheritdoc/>
        public void Log(LogLevel Level, String Message) { }

    }

}
