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

using System.Text;
using System.Security.Cryptography;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir.Tests
{

    /// <summary>
    /// What the sync clients build on, in the virtual file system: the
    /// journal of changes as each login sees them, the hashes of the files,
    /// preconditions asked right before a change, and quotas.
    /// </summary>
    /// <remarks>
    /// On directories on disk. alice is in @family, bob is not, root is in
    /// @admins. /team is @family rw; /homes is the directory of all private
    /// directories, for @admins.
    /// </remarks>
    [TestFixture]
    public class SyncTests
    {

        #region Set-up

        private String             root      = null!;
        private Accounts           accounts  = null!;
        private MountTable         mounts    = null!;
        private VirtualFileSystem  vfs       = null!;

        private FileSystemView alice  = null!;
        private FileSystemView bob    = null!;
        private FileSystemView admin  = null!;

        private static VirtualPath P(String Text)
            => VirtualPath.Parse(Text);

        private static MemoryStream Bytes(String Text)
            => new (Encoding.UTF8.GetBytes(Text));

        private static String Sha256(String Text)
            => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Text)));

        private static async Task<VirtualFileSystemException> ThrowsVfs(VirtualFileSystemError Expected, Func<Task> Action)
        {
            var e = await Assert.ThrowsAsync<VirtualFileSystemException>(Action);
            Assert.That(e!.Error, Is.EqualTo(Expected), e.Message);
            return e;
        }

        private static async Task<String> Read(FileSystemView View, String Path)
        {
            await using var content = await View.OpenReadAsync(P(Path));
            using var reader = new StreamReader(content);
            return await reader.ReadToEndAsync();
        }

        private static String[] Seen(ChangesPage Page)
            => [ .. Page.Changes.Select(change => $"{change.Kind.ToString().ToLowerInvariant()} {change.Path}" + (change.From is VirtualPath from ? $" from {from}" : "")) ];

        private void Start(Int32 JournalCapacity = 10_000)
        {

            vfs    = new VirtualFileSystem(root, accounts, mounts, JournalCapacity: JournalCapacity);

            alice  = vfs.For(accounts.Find("alice")!);
            bob    = vfs.For(accounts.Find("bob")!);
            admin  = vfs.For(accounts.Find("root")!);

        }

        [SetUp]
        public void SetUp()
        {

            root = Path.Combine(Path.GetTempPath(), "mimir-sync-tests", Guid.NewGuid().ToString("N"));

            Directory.CreateDirectory(Path.Combine(root, "team"));
            Directory.CreateDirectory(Path.Combine(root, "homes"));

            accounts = new Accounts(null);
            accounts.Add("alice", "alices-password", [ "family" ]);
            accounts.Add("bob",   "bobs-password");
            accounts.Add("root",  "roots-password", [ "admins" ]);

            mounts = new MountTable(null);
            mounts.Add(P("/team"),   "team",   null, [ new MountGrant("@family", Access.Write) ]);
            mounts.Add(P("/homes"),  "homes",  null, [ new MountGrant("@admins", Access.Write) ]);

            Start();

        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }

        #endregion


        #region The journal

        [Test]
        public async Task EveryLogin_SeesTheChanges_WhereItSeesTheFiles()
        {

            var fromAlice  = alice.ChangesSince(null).Cursor;
            var fromBob    = bob.  ChangesSince(null).Cursor;
            var fromAdmin  = admin.ChangesSince(null).Cursor;

            await alice.WriteAsync(P("/home/notes.txt"), Bytes("hello"), Overwrite: false);
            await alice.WriteAsync(P("/team/plan.txt"),  Bytes("plan"),  Overwrite: false);
            await alice.CreateDirectoryAsync(P("/home/trips"));

            var page = alice.ChangesSince(fromAlice);

            Assert.That(Seen(page), Is.EqualTo(new[] { "created /home/notes.txt", "created /team/plan.txt", "created /home/trips" }));
            Assert.That(page.Reset,                         Is.False);
            Assert.That(page.Changes[0].Login,              Is.EqualTo("alice"));
            Assert.That(page.Changes[0].Entry!.Length,      Is.EqualTo(5));
            Assert.That(page.Changes[0].Entry!.Sha256,      Is.EqualTo(Sha256("hello")), "a file written through Mimir comes with its hash");
            Assert.That(page.Changes[0].Entry!.ETag,        Is.EqualTo((await alice.StatAsync(P("/home/notes.txt"))).ETag));
            Assert.That(page.Changes[2].Entry!.IsDirectory, Is.True);

            Assert.That(Seen(bob.ChangesSince(fromBob)), Is.Empty, "bob sees neither alice's /home nor /team");
            Assert.That(bob.ChangesSince(fromBob).Cursor, Is.Not.EqualTo(fromBob), "and goes on from after them all the same");

            // The administrator sees alice's private directory through the
            // mount of all of them: the same files, another storage.
            Assert.That(Seen(admin.ChangesSince(fromAdmin)), Is.EqualTo(new[] { "created /homes/alice/notes.txt", "created /homes/alice/trips" }));

            Assert.That(alice.ChangesSince(page.Cursor).Changes, Is.Empty);

        }

        [Test]
        public async Task Moves_Removals_Copies_AndTimes_AreChanges_Too()
        {

            await alice.CreateDirectoryAsync(P("/team/d"));
            await alice.WriteAsync(P("/team/d/x.txt"), Bytes("x"), Overwrite: false);
            await alice.WriteAsync(P("/home/a.txt"),   Bytes("a"), Overwrite: false);

            var from = alice.ChangesSince(null).Cursor;

            await alice.MoveAsync(P("/home/a.txt"), P("/home/b.txt"), Overwrite: false);
            await alice.SetLastModifiedAsync(P("/home/b.txt"), new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
            await alice.CopyAsync(P("/team/d"), P("/home/d"), Overwrite: false, Recursive: true);
            await alice.DeleteAsync(P("/home/b.txt"), Recursive: false);
            await alice.WriteAsync(P("/home/d/x.txt"), Bytes("xx"), Overwrite: true);

            var page = alice.ChangesSince(from);

            Assert.That(Seen(page), Is.EqualTo(new[] {
                                        "moved /home/b.txt from /home/a.txt",
                                        "changed /home/b.txt",
                                        "created /home/d",
                                        "created /home/d/x.txt",
                                        "removed /home/b.txt",
                                        "changed /home/d/x.txt"
                                    }));

            Assert.That(page.Changes[0].Entry!.Sha256,  Is.EqualTo(Sha256("a")), "a move keeps the hash");
            Assert.That(page.Changes[1].Entry!.Sha256,  Is.EqualTo(Sha256("a")), "so does a new time of change");
            Assert.That(page.Changes[3].Entry!.Sha256,  Is.EqualTo(Sha256("x")), "and a copy");
            Assert.That(page.Changes[4].Entry,          Is.Null);

        }

        [Test]
        public async Task ACursor_OfAnotherRun_OrTooOld_MeansListingEverythingAgain()
        {

            Start(JournalCapacity: 3);

            var from = alice.ChangesSince(null).Cursor;

            await alice.WriteAsync(P("/home/1"), Bytes("1"), Overwrite: false);
            await alice.WriteAsync(P("/home/2"), Bytes("2"), Overwrite: false);
            await alice.WriteAsync(P("/home/3"), Bytes("3"), Overwrite: false);

            Assert.That(alice.ChangesSince(from).Changes, Has.Count.EqualTo(3), "three are still known");

            await alice.WriteAsync(P("/home/4"), Bytes("4"), Overwrite: false);

            var page = alice.ChangesSince(from);

            Assert.That(page.Reset,    Is.True, "the first change after the cursor is forgotten");
            Assert.That(page.Changes,  Is.Empty);
            Assert.That(page.Cursor,   Is.EqualTo(vfs.Journal.Cursor), "where to go on from, after listing everything");

            Assert.That(alice.ChangesSince("0badc0de-1").Reset, Is.True, "a cursor of another run of the server");
            Assert.Throws<ArgumentException>(() => alice.ChangesSince("no cursor"));

        }

        [Test]
        public async Task ThePageSize_CutsBetweenSteps_AndSaysThereIsMore()
        {

            var from = alice.ChangesSince(null).Cursor;

            for (var i = 0; i < 5; i++)
                await alice.WriteAsync(P($"/home/{i}"), Bytes("x"), Overwrite: false);

            var first = alice.ChangesSince(from, Max: 2);

            Assert.That(first.Changes,  Has.Count.EqualTo(2));
            Assert.That(first.More,     Is.True);

            var rest = alice.ChangesSince(first.Cursor);

            Assert.That(Seen(rest), Is.EqualTo(new[] { "created /home/2", "created /home/3", "created /home/4" }));
            Assert.That(rest.More,  Is.False);

        }

        [Test]
        public async Task NewMountsAndGroups_AskForARescan_ButNotANewPassword()
        {

            var fromAlice  = alice.ChangesSince(null).Cursor;
            var fromBob    = bob.  ChangesSince(null).Cursor;

            accounts.SetPassword("alice", "another password");
            accounts.SetQuota   ("alice", 1000);

            Assert.That(Seen(alice.ChangesSince(fromAlice)), Is.Empty, "a password or a quota changes nothing alice sees");

            accounts.SetGroups("bob", [ "family" ]);

            Assert.That(Seen(bob.  ChangesSince(fromBob)),   Is.EqualTo(new[] { "rescan /" }), "bob sees /team now");
            Assert.That(Seen(alice.ChangesSince(fromAlice)), Is.Empty);

            Directory.CreateDirectory(Path.Combine(root, "photos"));
            mounts.Add(P("/photos"), "photos", null, [ new MountGrant("*", Access.Read) ]);

            Assert.That(Seen(alice.ChangesSince(fromAlice)), Is.EqualTo(new[] { "rescan /" }));

        }

        [Test]
        public async Task Waiting_EndsWithTheNextChange()
        {

            var from     = alice.ChangesSince(null).Cursor;
            var waiting  = alice.WaitForChangesAsync(from, CancellationToken.None);

            await Task.Delay(50);
            Assert.That(waiting.IsCompleted, Is.False);

            await bob.WriteAsync(P("/home/b.txt"), Bytes("b"), Overwrite: false);

            await waiting.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.That(alice.ChangesSince(from).Changes, Is.Empty, "woken by a change alice does not see - and seeing none");

        }

        #endregion

        #region Hashes

        [Test]
        public async Task Hashes_AreKnown_ForWhatWasWritten_AndReadForTheRest()
        {

            var written = await alice.WriteAsync(P("/team/a.txt"), Bytes("through Mimir"), Overwrite: false);

            Assert.That(written.Sha256, Is.EqualTo(Sha256("through Mimir")));
            Assert.That((await bob.  ListAsync(P("/home"))), Is.Empty);
            Assert.That((await alice.StatAsync(P("/team/a.txt"))).Sha256, Is.EqualTo(Sha256("through Mimir")));

            // A file put there behind Mimir's back: read when it is asked for.
            await File.WriteAllTextAsync(Path.Combine(root, "team", "b.txt"), "on the disk");

            Assert.That((await alice.StatAsync(P("/team/b.txt"))).Sha256, Is.Null);
            Assert.That(await alice.HashAsync(P("/team/b.txt")),          Is.EqualTo(Sha256("on the disk")));
            Assert.That((await alice.StatAsync(P("/team/b.txt"))).Sha256, Is.EqualTo(Sha256("on the disk")), "and known from then on");

            // Changed behind Mimir's back again: the hash is not trusted.
            await File.WriteAllTextAsync(Path.Combine(root, "team", "b.txt"), "changed on the disk");

            Assert.That((await alice.StatAsync(P("/team/b.txt"))).Sha256, Is.Null);

            await ThrowsVfs(VirtualFileSystemError.IsADirectory, async () => await alice.HashAsync(P("/team")));

        }

        [Test]
        public async Task ContentWithAnotherHash_ThanTheOneGiven_IsNotWritten()
        {

            await alice.WriteAsync(P("/home/a.txt"), Bytes("old"), Overwrite: false);

            var e = await ThrowsVfs(VirtualFileSystemError.DigestMismatch,
                                    async () => await alice.WriteAsync(P("/home/a.txt"), Bytes("new"), new WriteConditions { Sha256 = Sha256("something else") }));

            Assert.That(e.Message,                          Does.Contain(Sha256("new")));
            Assert.That(await Read(alice, "/home/a.txt"),   Is.EqualTo("old"));

            var right = await alice.WriteAsync(P("/home/a.txt"), Bytes("new"), new WriteConditions { Sha256 = Sha256("new").ToUpperInvariant() });

            Assert.That(right.Sha256, Is.EqualTo(Sha256("new")));

        }

        #endregion

        #region Preconditions

        /// <summary>
        /// Content that arrives only once it is let through.
        /// </summary>
        private sealed class HeldBack(String Text) : MemoryStream(Encoding.UTF8.GetBytes(Text))
        {

            public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly TaskCompletionSource Reading = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public override async ValueTask<Int32> ReadAsync(Memory<Byte> Buffer, CancellationToken CancellationToken = default)
            {
                Reading.TrySetResult();
                await Release.Task;
                return await base.ReadAsync(Buffer, CancellationToken);
            }

            public override async Task<Int32> ReadAsync(Byte[] Buffer, Int32 Offset, Int32 Count, CancellationToken CancellationToken)
                => await ReadAsync(Buffer.AsMemory(Offset, Count), CancellationToken);

        }

        [Test]
        public async Task APrecondition_IsAskedAgain_RightBeforeTheFileIsReplaced()
        {

            var first   = await alice.WriteAsync(P("/team/plan.txt"), Bytes("version 1"), Overwrite: false);
            var held    = new HeldBack("alice's version 2");

            Precondition onlyVersion1 = current => current?.ETag == first.ETag ? null : "Somebody else changed it.";

            // alice begins to upload over version 1 - slowly.
            var upload  = alice.WriteAsync(P("/team/plan.txt"), held, new WriteConditions { Precondition = onlyVersion1 }).AsTask();

            await held.Reading.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Meanwhile somebody replaces it.
            accounts.SetGroups("bob", [ "family" ]);
            await bob.WriteAsync(P("/team/plan.txt"), Bytes("bob's version 2, a little longer"), Overwrite: true);

            held.Release.SetResult();

            var e = await ThrowsVfs(VirtualFileSystemError.PreconditionFailed, () => upload);

            Assert.That(e.Message,                            Is.EqualTo("Somebody else changed it."));
            Assert.That(await Read(alice, "/team/plan.txt"),  Is.EqualTo("bob's version 2, a little longer"), "bob's change is not undone");

            Assert.That(Directory.GetFiles(Path.Combine(root, "team"), ".mimir-*"), Is.Empty, "and nothing of alice's upload is left");

        }

        [Test]
        public async Task DeletesAndMoves_AskTheirPreconditions_Too()
        {

            var v1 = await alice.WriteAsync(P("/home/a.txt"), Bytes("1"), Overwrite: false);
            await alice.WriteAsync(P("/home/a.txt"), Bytes("22"), Overwrite: true);

            Precondition onlyV1 = current => current?.ETag == v1.ETag ? null : "Not the version you know.";

            await ThrowsVfs(VirtualFileSystemError.PreconditionFailed, async () => await alice.DeleteAsync(P("/home/a.txt"), Recursive: false, onlyV1));
            await ThrowsVfs(VirtualFileSystemError.PreconditionFailed, async () => await alice.MoveAsync  (P("/home/a.txt"), P("/home/b.txt"), Overwrite: false, onlyV1));

            Assert.That(await Read(alice, "/home/a.txt"), Is.EqualTo("22"));

            var v2 = await alice.StatAsync(P("/home/a.txt"));

            await alice.MoveAsync  (P("/home/a.txt"), P("/home/b.txt"), Overwrite: false, current => current?.ETag == v2.ETag ? null : "no");
            await alice.DeleteAsync(P("/home/b.txt"), Recursive: false, current => current?.ETag == v2.ETag ? null : "no");

            Assert.That(await alice.ListAsync(P("/home")), Is.Empty);

        }

        #endregion

        #region Quotas

        /// <summary>
        /// Content that must not be read.
        /// </summary>
        private sealed class NotToBeRead : MemoryStream
        {
            public override Int32 Read(Byte[] Buffer, Int32 Offset, Int32 Count) => throw new InvalidOperationException("read");
            public override ValueTask<Int32> ReadAsync(Memory<Byte> Buffer, CancellationToken CancellationToken = default) => throw new InvalidOperationException("read");
            public override Task<Int32> ReadAsync(Byte[] Buffer, Int32 Offset, Int32 Count, CancellationToken CancellationToken) => throw new InvalidOperationException("read");
        }

        [Test]
        public async Task AQuota_RefusesWhatDoesNotFit_AndCountsWhatIsKept()
        {

            await File.WriteAllTextAsync(Path.Combine(root, "homes", "alice-was-here.txt"), "not alice's");
            Directory.CreateDirectory(Path.Combine(root, "homes", "alice"));
            await File.WriteAllTextAsync(Path.Combine(root, "homes", "alice", "old.txt"), "1234");     // 4 bytes, from before

            accounts.SetQuota("alice", 10);

            Assert.That((await alice.QuotaAsync()), Is.EqualTo(((Int64?) 10, 4L)));

            await alice.WriteAsync(P("/home/a.txt"), Bytes("12345"), Overwrite: false);                // 9

            var e = await ThrowsVfs(VirtualFileSystemError.QuotaExceeded,
                                    async () => await alice.WriteAsync(P("/home/b.txt"), Bytes("12"), Overwrite: false));

            Assert.That(e.Message, Is.EqualTo("'/home/b.txt' does not fit: 'alice' may keep 10 bytes in /home, and 9 bytes of it are used."));
            Assert.That(await alice.ListAsync(P("/home")), Has.Count.EqualTo(2));

            // Replacing counts only what it adds.
            await alice.WriteAsync(P("/home/a.txt"), Bytes("123456"), Overwrite: true);                // 10
            Assert.That((await alice.QuotaAsync()).Used, Is.EqualTo(10));

            // What says it is too long is refused before it is read.
            await ThrowsVfs(VirtualFileSystemError.QuotaExceeded,
                            async () => await alice.WriteAsync(P("/home/c.txt"), new NotToBeRead(), new WriteConditions { Length = 100 }));

            // Written in pieces: refused while it grows, and on the commit.
            await using (var staged = await alice.OpenWriteAsync(P("/home/d.txt"), KeepContent: false))
            {
                await ThrowsVfs(VirtualFileSystemError.QuotaExceeded, async () => await staged.EnsureRoomAsync(1));
                await staged.Content.WriteAsync(Encoding.UTF8.GetBytes("1"));
                await ThrowsVfs(VirtualFileSystemError.QuotaExceeded, async () => await staged.CommitAsync(Overwrite: false));
            }

            // Removing makes room; elsewhere there is no quota.
            await alice.DeleteAsync(P("/home/old.txt"), Recursive: false);
            Assert.That((await alice.QuotaAsync()).Used, Is.EqualTo(6));

            await alice.WriteAsync(P("/home/b.txt"), Bytes("1234"), Overwrite: false);
            await alice.WriteAsync(P("/team/big.txt"), Bytes(new String('x', 1000)), Overwrite: false);

            await ThrowsVfs(VirtualFileSystemError.QuotaExceeded,
                            async () => await alice.CopyAsync(P("/team/big.txt"), P("/home/big.txt"), Overwrite: false, Recursive: false));

            // A quota made smaller than what is kept: smaller files still go.
            accounts.SetQuota("alice", 5);

            await alice.WriteAsync(P("/home/a.txt"), Bytes("1"), Overwrite: true);
            await ThrowsVfs(VirtualFileSystemError.QuotaExceeded,
                            async () => await alice.WriteAsync(P("/home/e.txt"), Bytes("1"), Overwrite: false));

            Assert.That((await bob.QuotaAsync()).Quota, Is.Null, "bob has none");

        }

        [Test]
        public void Sizes_AreWrittenAsPeopleWriteThem()
        {

            Assert.That(Sizes.TryParse("10G",     out var ten)        && ten        == 10L * 1024 * 1024 * 1024);
            Assert.That(Sizes.TryParse("1.5 MiB", out var oneAndHalf) && oneAndHalf == 1536L * 1024);
            Assert.That(Sizes.TryParse("500",     out var bytes)      && bytes      == 500);
            Assert.That(Sizes.TryParse("ten",     out _),             Is.False);
            Assert.That(Sizes.TryParse("10X",     out _),             Is.False);

            Assert.That(Sizes.Format(1),                         Is.EqualTo("1 byte"));
            Assert.That(Sizes.Format(1023),                      Is.EqualTo("1023 bytes"));
            Assert.That(Sizes.Format(1536),                      Is.EqualTo("1.5 KiB"));
            Assert.That(Sizes.Format(10L * 1024 * 1024 * 1024),  Is.EqualTo("10 GiB"));

        }

        #endregion

    }

}
