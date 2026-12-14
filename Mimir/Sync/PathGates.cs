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

namespace org.GraphDefined.Vanaheimr.Mimir
{

    /// <summary>
    /// One gate per path, for what has to look and then act without anybody
    /// coming in between: "replace the file, if it is still the version I
    /// read" is a look and a rename, and two uploads of the same file must
    /// not both see the old version and both replace it.
    /// </summary>
    /// <remarks>
    /// Only what goes through Mimir passes the gates; a program writing on the
    /// disk itself does not. Gates are kept only while somebody is in or
    /// waiting.
    /// </remarks>
    internal sealed class PathGates
    {

        #region (private class) Gate

        private sealed class Gate
        {
            public readonly SemaphoreSlim  Semaphore = new (1, 1);
            public          Int32          Users;
        }

        #endregion

        #region Data

        private readonly Lock                      padlock  = new();
        private readonly Dictionary<String, Gate>  gates    = new (StringComparer.Ordinal);

        #endregion


        #region EnterAsync(Keys, ...)

        /// <summary>
        /// Through the gates of all the keys - in one order, whoever asks, so
        /// that two who need the same two gates do not wait for each other
        /// for ever. Disposing of the result lets the next one through.
        /// </summary>
        public async ValueTask<IDisposable> EnterAsync(IEnumerable<String>  Keys,
                                                       CancellationToken    CancellationToken)
        {

            var keys     = Keys.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var entered  = new List<(String, Gate)>(keys.Length);

            try
            {

                foreach (var key in keys)
                {

                    Gate gate;

                    lock (padlock)
                    {
                        if (!gates.TryGetValue(key, out gate!))
                            gates[key] = gate = new Gate();
                        gate.Users++;
                    }

                    try
                    {
                        await gate.Semaphore.WaitAsync(CancellationToken).ConfigureAwait(false);
                    }
                    catch
                    {
                        Leave(key, gate, Release: false);
                        throw;
                    }

                    entered.Add((key, gate));

                }

                return new Passage(this, entered);

            }
            catch
            {
                foreach (var (key, gate) in entered)
                    Leave(key, gate, Release: true);
                throw;
            }

        }

        /// <summary>
        /// Through the gate of one key.
        /// </summary>
        public ValueTask<IDisposable> EnterAsync(String             Key,
                                                 CancellationToken  CancellationToken)

            => EnterAsync([ Key ], CancellationToken);

        #endregion

        #region (private) Leave(Key, Gate, Release)

        private void Leave(String   Key,
                           Gate     Gate,
                           Boolean  Release)
        {

            if (Release)
                Gate.Semaphore.Release();

            lock (padlock)
            {
                if (--Gate.Users == 0)
                    gates.Remove(Key);
            }

        }

        #endregion

        #region (private class) Passage

        private sealed class Passage(PathGates                  Gates,
                                     List<(String Key, Gate Gate)>  Entered) : IDisposable
        {

            private Int32 disposed;

            public void Dispose()
            {

                if (Interlocked.Exchange(ref disposed, 1) == 1)
                    return;

                foreach (var (key, gate) in Entered)
                    Gates.Leave(key, gate, Release: true);

            }

        }

        #endregion

    }

}
