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

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir.Tests
{

    /// <summary>
    /// Who sees what, and who may do what: the virtual file system as each
    /// login sees it, on storages in memory.
    /// </summary>
    /// <remarks>
    /// The set-up: alice is in @family, bob is not.
    ///   /photos     @family rw, * r
    ///   /private    alice r
    ///   /teams/a    bob rw
    ///   /teams/b    @family r
    ///   /usb        * rw, its storage unavailable
    /// </remarks>
    [TestFixture]
    public class FileSystemViewTests
    {

        private Accounts                          accounts  = null!;
        private MountTable                        mounts    = null!;
        private VirtualFileSystem                 vfs       = null!;
        private Dictionary<String, MemoryStorage> homes     = null!;
        private Dictionary<String, MemoryStorage> storages  = null!;

        private FileSystemView alice  = null!;
        private FileSystemView bob    = null!;

        private static VirtualPath P(String Text)
            => VirtualPath.Parse(Text);

        private static MemoryStream Bytes(String Text)
            => new (Encoding.UTF8.GetBytes(Text));

        private static void ThrowsVfs(VirtualFileSystemError Expected, Func<Task> Action)
        {
            // NUnit 5 answers with a task; the tests that call this stay synchronous.
            var e = Assert.ThrowsAsync<VirtualFileSystemException>(Action).GetAwaiter().GetResult();
            Assert.That(e!.Error, Is.EqualTo(Expected), e.Message);
        }

        private static async Task<String[]> Names(FileSystemView View, String Path)
            => [ .. (await View.ListAsync(P(Path))).Select(entry => entry.Name) ];


        [SetUp]
        public void SetUp()
        {

            accounts = new Accounts(null);
            accounts.Add("alice", "alices-password", [ "family" ]);
            accounts.Add("bob",   "bobs-password");

            mounts = new MountTable(null);
            mounts.Add(P("/photos"),   "photos",   null, [ new MountGrant("@family", Access.Write), new MountGrant("*", Access.Read) ]);
            mounts.Add(P("/private"),  "private",  null, [ new MountGrant("alice",   Access.Read)  ]);
            mounts.Add(P("/teams/a"),  "a",        null, [ new MountGrant("bob",     Access.Write) ]);
            mounts.Add(P("/teams/b"),  "b",        null, [ new MountGrant("@family", Access.Read)  ]);
            mounts.Add(P("/usb"),      "usb",      null, [ new MountGrant("*",       Access.Write) ]);

            homes     = [];
            storages  = new() { ["usb"] = new MemoryStorage { IsAvailable = false } };

            vfs = new VirtualFileSystem(accounts,
                                        mounts,
                                        login => homes.TryGetValue(login, out var home) ? home : homes[login] = new MemoryStorage(),
                                        mount => storages.TryGetValue(mount.Directory, out var storage) ? storage : storages[mount.Directory] = new MemoryStorage());

            alice  = vfs.For(accounts.Find("alice")!);
            bob    = vfs.For(accounts.Find("bob")!);

        }


        [Test]
        public async Task Root_ShowsHome_AndTheVisibleMounts()
        {

            Assert.That(await Names(alice, "/"), Is.EqualTo(new[] { "home", "photos", "private", "teams", "usb" }));
            Assert.That(await Names(bob,   "/"), Is.EqualTo(new[] { "home", "photos", "teams", "usb" }));

            var root = await alice.StatAsync(VirtualPath.Root);

            Assert.That(root.Kind,      Is.EqualTo(FileEntryKind.Virtual));
            Assert.That(root.CanWrite,  Is.False);

        }

        [Test]
        public async Task DirectoriesOfMimirsOwn_ShowOnlyWhatIsVisibleBelow()
        {

            Assert.That(await Names(alice, "/teams"), Is.EqualTo(new[] { "b" }));
            Assert.That(await Names(bob,   "/teams"), Is.EqualTo(new[] { "a" }));

            var entries = await alice.ListAsync(VirtualPath.Root);

            Assert.That(entries.Single(entry => entry.Name == "teams").Kind,   Is.EqualTo(FileEntryKind.Virtual));
            Assert.That(entries.Single(entry => entry.Name == "photos").Kind,  Is.EqualTo(FileEntryKind.Mount));
            Assert.That(entries.Single(entry => entry.Name == "home").Kind,    Is.EqualTo(FileEntryKind.Home));

        }

        [Test]
        public void MountsALoginMayNotRead_AreNotThere()
        {

            ThrowsVfs(VirtualFileSystemError.NotFound, async () => await bob.ListAsync(P("/private")));
            ThrowsVfs(VirtualFileSystemError.NotFound, async () => await bob.StatAsync(P("/private/file.txt")));
            ThrowsVfs(VirtualFileSystemError.NotFound, async () => await bob.ListAsync(P("/teams/b")));

        }

        [Test]
        public async Task Home_IsPrivate()
        {

            await alice.WriteAsync(P("/home/diary.txt"), Bytes("dear diary"), Overwrite: false);

            Assert.That(await Names(alice, "/home"), Is.EqualTo(new[] { "diary.txt" }));
            Assert.That(await Names(bob,   "/home"), Is.Empty);

            ThrowsVfs(VirtualFileSystemError.NotFound, async () => await bob.OpenReadAsync(P("/home/diary.txt")));

        }

        [Test]
        public async Task Write_NeedsWriteAccess()
        {

            var written = await alice.WriteAsync(P("/photos/a.jpg"), Bytes("jpeg"), Overwrite: false);

            Assert.That(written.Path.ToString(),  Is.EqualTo("/photos/a.jpg"));
            Assert.That(written.CanWrite,         Is.True);
            Assert.That(written.ETag,             Is.Not.Null);

            Assert.That(await Names(bob, "/photos"), Is.EqualTo(new[] { "a.jpg" }));
            Assert.That((await bob.StatAsync(P("/photos/a.jpg"))).CanWrite, Is.False);

            ThrowsVfs(VirtualFileSystemError.AccessDenied, async () => await bob.WriteAsync(P("/photos/b.jpg"), Bytes("x"), Overwrite: false));
            ThrowsVfs(VirtualFileSystemError.AccessDenied, async () => await bob.DeleteAsync(P("/photos/a.jpg"), Recursive: false));
            ThrowsVfs(VirtualFileSystemError.AccessDenied, async () => await bob.CreateDirectoryAsync(P("/photos/new")));
            ThrowsVfs(VirtualFileSystemError.AccessDenied, async () => await bob.MoveAsync(P("/photos/a.jpg"), P("/photos/c.jpg"), Overwrite: false));

        }

        [Test]
        public void NothingGoesIntoDirectoriesOfMimirsOwn()
        {

            ThrowsVfs(VirtualFileSystemError.AccessDenied,  async () => await alice.WriteAsync(P("/loose.txt"), Bytes("x"), Overwrite: false));
            ThrowsVfs(VirtualFileSystemError.AccessDenied,  async () => await alice.WriteAsync(P("/teams/c.txt"), Bytes("x"), Overwrite: false));
            ThrowsVfs(VirtualFileSystemError.AccessDenied,  async () => await alice.CreateDirectoryAsync(P("/newdir")));
            ThrowsVfs(VirtualFileSystemError.AlreadyExists, async () => await alice.CreateDirectoryAsync(P("/teams")));
            ThrowsVfs(VirtualFileSystemError.AccessDenied,  async () => await alice.DeleteAsync(P("/teams"), Recursive: true));

        }

        [Test]
        public void MountPointsAndHome_StayWhereTheyAre()
        {

            ThrowsVfs(VirtualFileSystemError.AccessDenied,  async () => await alice.DeleteAsync(P("/photos"), Recursive: true));
            ThrowsVfs(VirtualFileSystemError.AccessDenied,  async () => await alice.DeleteAsync(P("/home"),   Recursive: true));
            ThrowsVfs(VirtualFileSystemError.AccessDenied,  async () => await alice.MoveAsync  (P("/photos"), P("/home/photos"), Overwrite: false));
            ThrowsVfs(VirtualFileSystemError.AccessDenied,  async () => await alice.MoveAsync  (P("/home"),   P("/photos/home"), Overwrite: false));
            ThrowsVfs(VirtualFileSystemError.IsADirectory,  async () => await alice.WriteAsync (P("/photos"), Bytes("x"), Overwrite: true));
            ThrowsVfs(VirtualFileSystemError.AlreadyExists, async () => await alice.CreateDirectoryAsync(P("/home")));

        }

        [Test]
        public async Task Move_WithinAMount_Works_AndAcrossMounts_IsRefused()
        {

            await alice.WriteAsync(P("/photos/a.jpg"), Bytes("jpeg"), Overwrite: false);
            await alice.CreateDirectoryAsync(P("/photos/2026"));

            var moved = await alice.MoveAsync(P("/photos/a.jpg"), P("/photos/2026/a.jpg"), Overwrite: false);

            Assert.That(moved.Path.ToString(), Is.EqualTo("/photos/2026/a.jpg"));
            Assert.That(await Names(alice, "/photos/2026"), Is.EqualTo(new[] { "a.jpg" }));

            ThrowsVfs(VirtualFileSystemError.CrossMount, async () => await alice.MoveAsync(P("/photos/2026/a.jpg"), P("/home/a.jpg"), Overwrite: false));

        }

        [Test]
        public async Task UnavailableMounts_AreListed_AndSaySo()
        {

            var usb = (await bob.ListAsync(VirtualPath.Root)).Single(entry => entry.Name == "usb");

            Assert.That(usb.Kind,      Is.EqualTo(FileEntryKind.Mount));
            Assert.That(usb.CanWrite,  Is.False);

            ThrowsVfs(VirtualFileSystemError.Unavailable, async () => await bob.ListAsync(P("/usb")));
            ThrowsVfs(VirtualFileSystemError.Unavailable, async () => await bob.WriteAsync(P("/usb/a"), Bytes("x"), Overwrite: false));

        }

        [Test]
        public async Task Changes_CountAtOnce_ForViewsAlreadyOpen()
        {

            Assert.That(await Names(bob, "/"), Does.Not.Contain("private"));

            mounts.Grant(P("/private"), "bob", Access.Read);
            Assert.That(await Names(bob, "/"), Does.Contain("private"));

            mounts.Grant(P("/photos"), "*", Access.None);
            Assert.That(await Names(bob, "/"), Does.Not.Contain("photos"));

            accounts.SetGroups("bob", [ "family" ]);
            Assert.That(await Names(bob, "/"), Does.Contain("photos"));

            accounts.Remove("bob");
            ThrowsVfs(VirtualFileSystemError.AccessDenied, async () => await bob.ListAsync(VirtualPath.Root));

        }

        [Test]
        public async Task ReadOnlyMounts_CanBeRead()
        {

            // Storages are made when first asked for; this one is filled before.
            storages["private"] = new MemoryStorage();
            await storages["private"].WriteAsync(P("/plan.txt"), Bytes("the plan"), Overwrite: false);

            await using var stream = await alice.OpenReadAsync(P("/private/plan.txt"));
            using var reader = new StreamReader(stream);

            Assert.That(await reader.ReadToEndAsync(), Is.EqualTo("the plan"));
            ThrowsVfs(VirtualFileSystemError.AccessDenied, async () => await alice.WriteAsync(P("/private/plan.txt"), Bytes("mine"), Overwrite: true));

        }

    }

}
