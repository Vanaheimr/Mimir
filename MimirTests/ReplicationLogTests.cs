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

using System.Diagnostics;

using NUnit.Framework;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir.Tests
{

    /// <summary>
    /// The journal of the replication: what it finds, and that it does not
    /// look at everything it knows for it.
    /// </summary>
    [TestFixture]
    public class ReplicationLogTests
    {

        #region Set-up

        private static VirtualPath P(String Path)
            => VirtualPath.Parse(Path);

        private static ReplicaEntry Append(ReplicationLog  Log,
                                           String          Root,
                                           String          Path,
                                           Boolean         Deleted  = false)

            => Log.AppendLocal(Root,
                               P(Path),
                               sequence => new ReplicaState(VersionVector.Empty.With(Log.NodeId, sequence), ReplicaKind.File, Deleted, 1, 1, Deleted ? null : new String('a', 64), null, Log.NodeId));

        #endregion


        #region Below_IsWhatIsInTheDirectory_AndNotItsNeighbours()

        [Test]
        public void Below_IsWhatIsInTheDirectory_AndNotItsNeighbours()
        {

            using var log = new ReplicationLog(null);

            // What sorts right before and after "/a/": '.' and '-' come before
            // the '/', '0' right after it.
            foreach (var path in new[] { "/a", "/a/x", "/a/x/y", "/a/\uFFFD", "/a/日本", "/a-b", "/a.txt", "/a0", "/a0/x", "/A/x", "/b/a/x" })
                Append(log, "home/alice", path);

            Append(log, "home/alice0", "/a/other");
            Append(log, "home/alic",   "/a/other");

            Assert.Multiple(() => {

                Assert.That(log.Below("home/alice", P("/a")).  Select(entry => entry.Path.ToString()), Is.EqualTo(new[] { "/a/x/y", "/a/x", "/a/日本", "/a/\uFFFD" }), "deepest first");
                Assert.That(log.Below("home/alice", P("/a0")). Select(entry => entry.Path.ToString()), Is.EqualTo(new[] { "/a0/x" }));
                Assert.That(log.Below("home/alice", P("/a/x/y")),       Is.Empty);
                Assert.That(log.Below("home/alice", P("/nowhere")),     Is.Empty);
                Assert.That(log.Below("home/alice", VirtualPath.Root),  Has.Count.EqualTo(11));
                Assert.That(log.Below("home/ali",   VirtualPath.Root),  Is.Empty);

            });

        }

        #endregion

        #region Since_BeginsAfterTheNumber_WhateverTheNumber()

        [Test]
        public void Since_BeginsAfterTheNumber_WhateverTheNumber()
        {

            using var log = new ReplicationLog(null);

            foreach (var path in new[] { "/1", "/2", "/3", "/2", "/5" })
                Append(log, "home/alice", path);

            Int64[] Since(Int64 After, Int32 Max, out Boolean More)
                => [ .. log.Since(After, Max, out More).Select(entry => entry.Sequence) ];

            Assert.Multiple(() => {

                Assert.That(Since(0,              10, out var more), Is.EqualTo(new Int64[] { 1, 3, 4, 5 }), "the first state of /2 is gone");
                Assert.That(more,                                    Is.False);

                Assert.That(Since(0,               2, out more),     Is.EqualTo(new Int64[] { 1, 3 }));
                Assert.That(more,                                    Is.True);

                Assert.That(Since(2,               3, out more),     Is.EqualTo(new Int64[] { 3, 4, 5 }), "after a number that is gone");
                Assert.That(more,                                    Is.False);

                Assert.That(Since(-1,             10, out _),        Has.Length.EqualTo(4));
                Assert.That(Since(5,              10, out _),        Is.Empty);
                Assert.That(Since(Int64.MaxValue, 10, out more),     Is.Empty);
                Assert.That(more,                                    Is.False);

            });

        }

        #endregion

        #region Both_AnswerAsALookAtEverythingWould()

        /// <summary>
        /// Many changes, and after each of some of them the same questions to
        /// the journal and to a plain list of what is known.
        /// </summary>
        [Test]
        public void Both_AnswerAsALookAtEverythingWould()
        {

            using var log  = new ReplicationLog(null);

            var random     = new Random(4711);
            var known      = new Dictionary<(String, String), ReplicaEntry>();
            var roots      = new[] { "home/alice", "home/alice2", "mount/team", "config" };
            var names      = new[] { "a", "a0", "a.txt", "a-b", "a b", "A", "ä", "z", "日本" };

            String AnyPath()
                => "/" + String.Join('/', Enumerable.Range(0, random.Next(1, 5)).Select(_ => names[random.Next(names.Length)]));

            for (var i = 0; i < 4000; i++)
            {

                var root  = roots[random.Next(roots.Length)];
                var path  = AnyPath();

                known[(root, path)] = Append(log, root, path, Deleted: random.Next(4) == 0);

                if (i % 10 != 0)
                    continue;

                var where   = roots[random.Next(roots.Length)];
                var below   = i % 100 == 0 ? VirtualPath.Root : P(AnyPath());
                var prefix  = below.IsRoot ? "/" : below + "/";

                Assert.That(log.Below(where, below),
                            Is.EqualTo(known.Values.Where             (entry => entry.Root == where && entry.Path.ToString().StartsWith(prefix, StringComparison.Ordinal)).
                                                    OrderByDescending(entry => entry.Path.Depth).
                                                    ThenBy           (entry => entry.Path.ToString(), StringComparer.Ordinal)),
                            $"below {where}{below}");

                var after   = random.NextInt64(log.Last + 2);
                var max     = random.Next(1, 40);
                var later   = known.Values.Where(entry => entry.Sequence > after).OrderBy(entry => entry.Sequence).ToArray();

                Assert.That(log.Since(after, max, out var more),  Is.EqualTo(later.Take(max)),       $"since {after}");
                Assert.That(more,                                 Is.EqualTo(later.Length > max),    $"since {after}");

            }

        }

        #endregion

        #region AfterALineCutShort_TheNextChangeIsKept()

        [Test]
        public void AfterALineCutShort_TheNextChangeIsKept()
        {

            var directory  = Path.Combine(Path.GetTempPath(), "mimir-replication-log-tests", Guid.NewGuid().ToString("N"));
            var journal    = Path.Combine(directory, "journal.jsonl");

            try
            {

                using (var log = new ReplicationLog(directory))
                {
                    Append(log, "home/alice", "/1");
                    Append(log, "home/alice", "/2");
                }

                // A crash while the second line was written.
                File.WriteAllBytes(journal, File.ReadAllBytes(journal)[..^30]);

                using (var log = new ReplicationLog(directory))
                {
                    Assert.That(log.Last,                             Is.EqualTo(1));
                    Assert.That(Append(log, "home/alice", "/3").Sequence, Is.EqualTo(2));
                }

                using (var log = new ReplicationLog(directory))
                {
                    Assert.That(log.Find("home/alice", P("/3")),      Is.Not.Null);
                    Assert.That(log.Last,                             Is.EqualTo(2), "its number is not given away again");
                }

            }
            finally
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, recursive: true);
            }

        }

        #endregion

        #region ForgetRemoved_TakesWhatWasRemovedLongAgo_AndNothingElse()

        [Test]
        public void ForgetRemoved_TakesWhatWasRemovedLongAgo_AndNothingElse()
        {

            var clock = new TestClock();

            using var log = new ReplicationLog(null, Clock: clock);

            Append(log, "home/alice", "/there.txt");
            Append(log, "home/alice", "/gone.txt",       Deleted: true);
            Append(log, "home/alice", "/not-told.txt",   Deleted: true);
            log.AppendLocal("config", P("/accounts/eve"), sequence => new ReplicaState(VersionVector.Empty.With(log.NodeId, sequence), ReplicaKind.Document, true, 0, 1, null, null, log.NodeId));

            clock.Now += TimeSpan.FromDays(300);
            Append(log, "home/alice", "/just-gone.txt",  Deleted: true);

            clock.Now += TimeSpan.FromDays(100);

            // The peers have everything up to /gone.txt.
            Assert.That(log.ForgetRemoved(2, clock.Now - TimeSpan.FromDays(365)), Is.EqualTo((1, 1, 3L)));

            Assert.Multiple(() => {
                Assert.That(log.Find("home/alice", P("/gone.txt")),      Is.Null);
                Assert.That(log.Find("home/alice", P("/there.txt")),     Is.Not.Null, "it is there");
                Assert.That(log.Find("home/alice", P("/not-told.txt")),  Is.Not.Null, "a peer does not know yet");
                Assert.That(log.Find("home/alice", P("/just-gone.txt")), Is.Not.Null, "100 days ago only");
                Assert.That(log.Find("config",     P("/accounts/eve")),  Is.Not.Null, "a login that was removed stays removed");
            });

            Assert.That(log.Since(0, 10, out _).Select(entry => entry.Sequence),                                Is.EqualTo(new Int64[] { 1, 3, 4, 5 }));
            Assert.That(log.Below("home/alice", VirtualPath.Root).Select(entry => entry.Path.ToString()), Is.EqualTo(new[] { "/just-gone.txt", "/not-told.txt", "/there.txt" }));

        }

        #endregion

        #region ForgetRemoved_KeepsTheLastChange_SoThatNoNumberIsGivenTwice()

        [Test]
        public void ForgetRemoved_KeepsTheLastChange_SoThatNoNumberIsGivenTwice()
        {

            var directory  = Path.Combine(Path.GetTempPath(), "mimir-log-tests", Guid.NewGuid().ToString("N"));
            var clock      = new TestClock();

            try
            {

                using (var log = new ReplicationLog(directory, Clock: clock))
                {

                    Append(log, "home/alice", "/a.txt", Deleted: true);
                    Append(log, "home/alice", "/b.txt", Deleted: true);

                    clock.Now += TimeSpan.FromDays(400);

                    Assert.That(log.ForgetRemoved(Int64.MaxValue, clock.Now - TimeSpan.FromDays(365)), Is.EqualTo((1, 0, 0L)));

                    // And the journal, written anew, is gone on with.
                    Append(log, "home/alice", "/c.txt");

                }

                Assert.That(File.ReadAllText(Path.Combine(directory, "journal.jsonl")), Does.Not.Contain("/a.txt"));

                using (var log = new ReplicationLog(directory, Clock: clock))
                {

                    Assert.That(log.Since(0, 10, out _).Select(entry => (entry.Sequence, entry.Path.ToString())),
                                Is.EqualTo(new[] { (2L, "/b.txt"), (3L, "/c.txt") }));

                    Assert.That(log.ForgetRemoved(Int64.MaxValue, clock.Now - TimeSpan.FromDays(365)), Is.EqualTo((1, 0, 0L)), "it is not the last any more");
                    Assert.That(Append(log, "home/alice", "/d.txt").Sequence, Is.EqualTo(4));

                }

            }
            finally
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, recursive: true);
            }

        }

        #endregion

        #region ForgetRemoved_CountsFromWhenThisServerLearnedOfIt()

        /// <summary>
        /// A removal that came late - this server was off - is news to its sync
        /// clients, however long ago it was made; and one of a server whose
        /// clock was wrong as well.
        /// </summary>
        [Test]
        public void ForgetRemoved_CountsFromWhenThisServerLearnedOfIt()
        {

            var directory  = Path.Combine(Path.GetTempPath(), "mimir-log-tests", Guid.NewGuid().ToString("N"));
            var journal    = Path.Combine(directory, "journal.jsonl");
            var clock      = new TestClock();
            var year       = TimeSpan.FromDays(365);

            try
            {

                using (var log = new ReplicationLog(directory, Clock: clock))
                {

                    // Removed in the year 1, by what its state says.
                    var entry = Append(log, "home/alice", "/a.txt", Deleted: true);
                    Append(log, "home/alice", "/b.txt");

                    using var buffer = new MemoryStream();
                    using (var writer = new System.Text.Json.Utf8JsonWriter(buffer))
                        ReplicationLog.Write(writer, entry);

                    Assert.That(System.Text.Encoding.UTF8.GetString(buffer.ToArray()), Does.Not.Contain("recorded"), "no business of the peers");

                }

                clock.Now += TimeSpan.FromDays(364);

                using (var log = new ReplicationLog(directory, Clock: clock))
                    Assert.That(log.ForgetRemoved(Int64.MaxValue, clock.Now - year), Is.EqualTo((0, 0, 0L)));

                // As a version before this one wrote it.
                var lines = File.ReadAllLines(journal);
                Assert.That(lines[0], Does.Contain("\"recorded\":"));
                File.WriteAllLines(journal, lines.Select(line => System.Text.RegularExpressions.Regex.Replace(line, ",\"recorded\":[0-9]+", "")));

                using (var log = new ReplicationLog(directory, Clock: clock))
                {

                    Assert.That(log.ForgetRemoved(Int64.MaxValue, clock.Now - year), Is.EqualTo((0, 0, 0L)), "not before the journal is as old as that");

                    clock.Now += TimeSpan.FromDays(2);
                    Assert.That(log.ForgetRemoved(Int64.MaxValue, clock.Now - year), Is.EqualTo((1, 0, 0L)));

                }

            }
            finally
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, recursive: true);
            }

        }

        #endregion

        #region AFewOfMany_AreFoundWithoutALookAtAllOfThem()

        /// <summary>
        /// A server asks this for every single change: with a look at all of
        /// them it took many seconds, and without it a few milliseconds. The
        /// limit is far from both, so that a busy machine does not matter.
        /// </summary>
        [Test]
        public void AFewOfMany_AreFoundWithoutALookAtAllOfThem()
        {

            using var log = new ReplicationLog(null);

            for (var i = 0; i < 200_000; i++)
                Append(log, "home/alice", $"/{i / 1000}/{i}.txt");

            var watch = Stopwatch.StartNew();

            for (var i = 0; i < 5_000; i++)
            {

                if (log.Below("home/alice", P($"/{i / 1000}/{i}.txt")).Count  != 0 ||
                    log.Since(log.Last - 1, 500, out _).               Count  != 1)
                    Assert.Fail("the wrong answer");

                if (watch.Elapsed > TimeSpan.FromSeconds(5))
                    Assert.Fail($"{i} questions took {watch.Elapsed.TotalSeconds:F1} seconds.");

            }

        }

        #endregion

    }

}
