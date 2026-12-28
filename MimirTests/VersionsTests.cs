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
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Hermod;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir.Tests
{

    /// <summary>
    /// The trash and the old versions: what is removed or replaced can be
    /// brought back, by whom, and for how long.
    /// </summary>
    /// <remarks>
    /// alice is in @family, bob is not. /team is @family rw and * r; /homes is
    /// the directory of all private directories, admin rw.
    /// </remarks>
    [TestFixture]
    public class VersionsTests
    {

        #region Set-up

        private String             root      = null!;
        private Accounts           accounts  = null!;
        private MountTable         mounts    = null!;
        private TestClock          clock     = null!;
        private VirtualFileSystem  vfs       = null!;
        private FileSystemView     alice     = null!;
        private FileSystemView     bob       = null!;
        private FileSystemView     admin     = null!;

        [SetUp]
        public void SetUp()
        {

            root      = Path.Combine(Path.GetTempPath(), "mimir-versions-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "team"));
            Directory.CreateDirectory(Path.Combine(root, "homes"));

            accounts  = new Accounts(null);
            accounts.Add("alice", null, [ "family" ]);
            accounts.Add("bob",   null);
            accounts.Add("admin", null);

            mounts    = new MountTable(null);
            mounts.Add(P("/team"),   "team",   null, [ new MountGrant("@family", Access.Write), new MountGrant("*", Access.Read) ]);
            mounts.Add(P("/homes"),  "homes",  null, [ new MountGrant("admin",   Access.Write) ]);

            Open();

        }

        private void Open()
        {

            clock  ??= new TestClock();
            vfs      = new VirtualFileSystem(root, accounts, mounts, clock);

            vfs.Versions.KeepFor    = TimeSpan.FromDays(30);
            vfs.Versions.DiskSpace  = _ => (1L << 40, 1L << 41);

            alice    = vfs.For(accounts.Find("alice")!);
            bob      = vfs.For(accounts.Find("bob")!);
            admin    = vfs.For(accounts.Find("admin")!);

        }

        [TearDown]
        public void TearDown()
        {
            clock = null!;
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }

        private static VirtualPath P(String Text)
            => VirtualPath.Parse(Text);

        private static async Task Write(FileSystemView View, String Path, String Text)
            => await View.WriteAsync(P(Path), new MemoryStream(Encoding.UTF8.GetBytes(Text)), Overwrite: true);

        private static async Task<String> Read(FileSystemView View, String Path)
        {
            using var reader = new StreamReader(await View.OpenReadAsync(P(Path)));
            return await reader.ReadToEndAsync();
        }

        private static async Task<String[]> Old(FileSystemView View, String Path)
        {

            var texts = new List<String>();

            foreach (var version in await View.VersionsAsync(P(Path)))
            {
                var (_, content) = await View.OpenVersionAsync(P(Path), version.Item.Id);
                using var reader = new StreamReader(content);
                texts.Add(await reader.ReadToEndAsync());
            }

            return [ .. texts ];

        }

        private static async Task<String[]> Trash(FileSystemView View, String Path = "/")
            => [ .. (await View.TrashAsync(P(Path))).Select(entry => entry.Path.ToString()) ];

        private static async Task<VirtualFileSystemError?> Refused(Func<Task> Action)
        {
            try
            {
                await Action();
                return null;
            }
            catch (VirtualFileSystemException e)
            {
                return e.Error;
            }
        }

        #endregion


        #region Old versions

        [Test]
        public async Task Replacing_KeepsWhatWasThere_TheNewestFirst()
        {

            await Write(alice, "/home/plan.txt", "one");
            clock.Now += TimeSpan.FromMinutes(5);
            await Write(alice, "/home/plan.txt", "two");
            clock.Now += TimeSpan.FromMinutes(5);
            await Write(alice, "/home/plan.txt", "three");

            Assert.That(await Read(alice, "/home/plan.txt"), Is.EqualTo("three"));
            Assert.That(await Old (alice, "/home/plan.txt"), Is.EqualTo(new[] { "two", "one" }));

            var newest = (await alice.VersionsAsync(P("/home/plan.txt")))[0];

            Assert.That(newest.Item.By,      Is.EqualTo("alice"));
            Assert.That(newest.Item.At,      Is.EqualTo(clock.Now));
            Assert.That(newest.Item.Sha256,  Is.Not.Null);

            // Nobody sees where they are.
            Assert.That((await alice.ListAsync(P("/home"))).Select(entry => entry.Name), Is.EqualTo(new[] { "plan.txt" }));
            Assert.That(await Trash(alice), Is.Empty);

        }

        [Test]
        public async Task TheSameContent_AnEmptyFile_AndNoise_KeepNothing()
        {

            await Write(alice, "/home/same.txt", "same");
            await Write(alice, "/home/same.txt", "same");

            await Write(alice, "/home/empty.txt", "");
            await Write(alice, "/home/empty.txt", "something");

            await Write(alice, "/home/.DS_Store", "one");
            await Write(alice, "/home/.DS_Store", "two");
            await alice.DeleteAsync(P("/home/.DS_Store"), Recursive: false);

            Assert.That(await Old(alice, "/home/same.txt"),   Is.Empty);
            Assert.That(await Old(alice, "/home/empty.txt"),  Is.Empty);
            Assert.That(await Trash(alice),                   Is.Empty);

        }

        [Test]
        public async Task Staged_AsSftpAndTheSyncClientWrite_KeepsToo()
        {

            await Write(alice, "/home/plan.txt", "one");

            await using (var staged = await alice.OpenWriteAsync(P("/home/plan.txt"), KeepContent: true))
            {
                staged.Content.Seek(0, SeekOrigin.End);
                await staged.Content.WriteAsync("-two"u8.ToArray());
                await staged.CommitAsync(Overwrite: true);
            }

            Assert.That(await Read(alice, "/home/plan.txt"), Is.EqualTo("one-two"));
            Assert.That(await Old (alice, "/home/plan.txt"), Is.EqualTo(new[] { "one" }));

        }

        [Test]
        public async Task AVersion_BroughtBack_LosesNothing()
        {

            await Write(alice, "/home/plan.txt", "good");
            await Write(alice, "/home/plan.txt", "bad");

            var good = (await alice.VersionsAsync(P("/home/plan.txt"))).Single();

            await alice.RestoreVersionAsync(P("/home/plan.txt"), good.Item.Id);

            Assert.That(await Read(alice, "/home/plan.txt"), Is.EqualTo("good"));
            Assert.That(await Old (alice, "/home/plan.txt"), Is.EquivalentTo(new[] { "bad", "good" }));

        }

        [Test]
        public async Task ARefusedWrite_KeepsNothing()
        {

            await Write(alice, "/home/plan.txt", "one");

            Assert.That(await Refused(async () => await alice.WriteAsync(P("/home/plan.txt"),
                                                                         new MemoryStream([ 1, 2, 3 ]),
                                                                         new WriteConditions { Overwrite = true, Sha256 = new String('0', 64) })),
                        Is.EqualTo(VirtualFileSystemError.DigestMismatch));

            Assert.That(await Read(alice, "/home/plan.txt"), Is.EqualTo("one"));
            Assert.That(await Old (alice, "/home/plan.txt"), Is.Empty);

        }

        [Test]
        public async Task Moved_TheVersionsComeAlong_AlsoWithAFolder()
        {

            await alice.CreateDirectoryAsync(P("/home/old"));
            await Write(alice, "/home/old/a.txt", "one");
            await Write(alice, "/home/old/a.txt", "two");

            clock.Now += TimeSpan.FromSeconds(1);
            await alice.MoveAsync(P("/home/old/a.txt"), P("/home/old/b.txt"), Overwrite: false);

            clock.Now += TimeSpan.FromSeconds(1);
            await alice.MoveAsync(P("/home/old"), P("/home/new"), Overwrite: false);

            clock.Now += TimeSpan.FromMinutes(2);
            await Write(alice, "/home/new/b.txt", "three");

            Assert.That(await Old(alice, "/home/new/b.txt"), Is.EqualTo(new[] { "two", "one" }));

        }

        [Test]
        public async Task MovedOver_IsKeptAsWell()
        {

            await Write(alice, "/home/a.txt", "new");
            await Write(alice, "/home/b.txt", "old");

            await alice.MoveAsync(P("/home/a.txt"), P("/home/b.txt"), Overwrite: true);

            Assert.That(await Read(alice, "/home/b.txt"), Is.EqualTo("new"));
            Assert.That(await Old (alice, "/home/b.txt"), Is.EqualTo(new[] { "old" }));

        }

        [Test]
        public async Task ACopyOver_KeepsWhatWasThere()
        {

            await Write(alice, "/home/a.txt", "new");
            await Write(alice, "/home/b.txt", "old");

            await alice.CopyAsync(P("/home/a.txt"), P("/home/b.txt"), Overwrite: true, Recursive: true);

            Assert.That(await Old  (alice, "/home/b.txt"), Is.EqualTo(new[] { "old" }));
            Assert.That(await Trash(alice), Is.Empty, "it is an old version of a file that is there");

        }

        [Test]
        public async Task AnotherCaseOfTheSameName_RemovesNothing()
        {

            await alice.CreateDirectoryAsync(P("/home/photos"));
            await Write(alice, "/home/photos/a.txt", "a");

            await alice.MoveOverAsync(P("/home/photos"), P("/home/Photos"));
            await alice.MoveAsync    (P("/home/Photos/a.txt"), P("/home/Photos/A.txt"), Overwrite: false);

            Assert.That((await alice.ListAsync(P("/home"))).       Select(entry => entry.Name), Is.EqualTo(new[] { "Photos" }));
            Assert.That((await alice.ListAsync(P("/home/Photos"))).Select(entry => entry.Name), Is.EqualTo(new[] { "A.txt" }));
            Assert.That(await Read(alice, "/home/Photos/A.txt"), Is.EqualTo("a"));

        }

        #endregion

        #region Trash

        [Test]
        public async Task Deleted_AndBroughtBack()
        {

            await Write(alice, "/home/plan.txt", "one");
            await Write(alice, "/home/plan.txt", "two");
            var before = await alice.StatAsync(P("/home/plan.txt"));

            await alice.DeleteAsync(P("/home/plan.txt"), Recursive: false);

            Assert.That(await Trash(alice), Is.EqualTo(new[] { "/home/plan.txt" }));
            Assert.That(await Old  (alice, "/home/plan.txt"), Is.EqualTo(new[] { "two", "one" }).Or.EqualTo(new[] { "one", "two" }), "also of a file that is gone");

            var thing  = (await alice.TrashAsync(P("/"))).Single();
            var back   = await alice.RestoreAsync(P("/"), thing.Item.Id);

            Assert.That(back.Path,          Is.EqualTo(P("/home/plan.txt")));
            Assert.That(back.LastModified,  Is.EqualTo(before.LastModified));
            Assert.That(await Read(alice, "/home/plan.txt"), Is.EqualTo("two"));
            Assert.That(await Trash(alice), Is.Empty);

        }

        [Test]
        public async Task AFolder_IsOneThing_AndComesBackWithAllInIt()
        {

            await alice.CreateDirectoryAsync(P("/team/project"));
            await alice.CreateDirectoryAsync(P("/team/project/src"));
            await Write(alice, "/team/project/src/a.txt", "12345");

            Assert.That(await Refused(async () => await alice.DeleteAsync(P("/team/project"), Recursive: false)), Is.EqualTo(VirtualFileSystemError.NotEmpty));

            await alice.DeleteAsync(P("/team/project"), Recursive: true);

            var thing = (await alice.TrashAsync(P("/team"))).Single();

            Assert.That(thing.Item.IsDirectory,  Is.True);
            Assert.That(thing.Item.Length,       Is.EqualTo(5));

            await alice.RestoreAsync(P("/team"), thing.Item.Id);

            Assert.That(await Read(alice, "/team/project/src/a.txt"), Is.EqualTo("12345"));

        }

        [Test]
        public async Task BroughtBack_WithItsFolders_AndBesideWhatIsThereByNow()
        {

            await alice.CreateDirectoryAsync(P("/home/a"));
            await alice.CreateDirectoryAsync(P("/home/a/b"));
            await Write(alice, "/home/a/b/plan.txt", "old");
            await alice.DeleteAsync(P("/home/a/b/plan.txt"), Recursive: false);
            var id = (await alice.TrashAsync(P("/home"))).Single().Item.Id;
            await alice.DeleteAsync(P("/home/a"), Recursive: true);

            Assert.That((await alice.RestoreAsync(P("/home"), id)).Path, Is.EqualTo(P("/home/a/b/plan.txt")));

            clock.Now += TimeSpan.FromSeconds(1);
            var folder = (await alice.TrashAsync(P("/home"))).SingleOrDefault();

            Assert.That(folder, Is.Not.Null, "the folder held another one");

            Assert.That((await alice.RestoreAsync(P("/home"), folder!.Item.Id)).Path, Is.EqualTo(P("/home/a (restored)")));

        }

        [Test]
        public async Task ReadersSee_ButDoNotRestoreNorRemove()
        {

            await Write(alice, "/team/plan.txt", "one");
            await Write(alice, "/team/plan.txt", "two");

            var version = (await bob.VersionsAsync(P("/team/plan.txt"))).Single();

            Assert.That(version.CanRestore, Is.False);
            Assert.That(await Refused(async () => await bob.RestoreVersionAsync(P("/team/plan.txt"), version.Item.Id)), Is.EqualTo(VirtualFileSystemError.AccessDenied));

            await alice.DeleteAsync(P("/team/plan.txt"), Recursive: false);

            var thing = (await bob.TrashAsync(P("/"))).Single();

            Assert.That(await Refused(async () => await bob.RestoreAsync(P("/"), thing.Item.Id)), Is.EqualTo(VirtualFileSystemError.AccessDenied));
            Assert.That(await Refused(async () => await bob.PurgeAsync  (P("/"), thing.Item.Id)), Is.EqualTo(VirtualFileSystemError.AccessDenied));
            Assert.That(await bob.PurgeAsync(P("/")), Is.Zero);
            Assert.That(await Trash(alice), Is.EqualTo(new[] { "/team/plan.txt" }));

        }

        [Test]
        public async Task PrivateThings_StayPrivate_ButForWhoMaySeeThePrivateDirectories()
        {

            await Write(alice, "/home/diary.txt", "secret");
            await alice.DeleteAsync(P("/home/diary.txt"), Recursive: false);

            var id = (await alice.TrashAsync(P("/"))).Single().Item.Id;

            Assert.That(await Trash(bob),    Is.Empty);
            Assert.That(await Refused(async () => await bob.RestoreAsync(P("/"), id)), Is.EqualTo(VirtualFileSystemError.NotFound));
            Assert.That(await Trash(admin),  Is.EqualTo(new[] { "/homes/alice/diary.txt" }));

            // Removed through the mount above, it is in alice's trash all the same.
            await Write(alice, "/home/other.txt", "other");
            await admin.DeleteAsync(P("/homes/alice/other.txt"), Recursive: false);

            Assert.That(await Trash(alice),  Is.EquivalentTo(new[] { "/home/other.txt", "/home/diary.txt" }));

        }

        [Test]
        public async Task Purged_IsGoneWithItsVersions()
        {

            await Write(alice, "/home/plan.txt", "one");
            await Write(alice, "/home/plan.txt", "two");
            await alice.DeleteAsync(P("/home/plan.txt"), Recursive: false);

            Assert.That(await alice.PurgeAsync(P("/home")), Is.EqualTo(1));

            Assert.That(await Trash(alice), Is.Empty);
            Assert.That(await Old  (alice, "/home/plan.txt"), Is.Empty);
            Assert.That(Directory.EnumerateFiles(Path.Combine(root, "homes", "alice"), "*", SearchOption.AllDirectories), Is.Empty);

        }

        #endregion

        #region How long, and how much

        [Test]
        public async Task AfterARestart_ItIsStillThere_AndHalfOfOneIsDropped()
        {

            await Write(alice, "/home/a.txt", "a");
            await Write(alice, "/home/b.txt", "b");
            await alice.DeleteAsync(P("/home/a.txt"), Recursive: false);
            clock.Now += TimeSpan.FromSeconds(1);
            await alice.DeleteAsync(P("/home/b.txt"), Recursive: false);

            var b = (await alice.TrashAsync(P("/home")))[0];

            // As a crash between the record and the file leaves it.
            var content = Directory.EnumerateFiles(Path.Combine(root, "homes", "alice"), b.Item.Id, SearchOption.AllDirectories).Single();
            File.Delete(content);

            Open();

            Assert.That(await Trash(alice), Is.EqualTo(new[] { "/home/a.txt" }));
            Assert.That(File.Exists(content + ".json"), Is.False);

        }

        [Test]
        public async Task TooOld_IsRemoved()
        {

            await Write(alice, "/home/a.txt", "a");
            await alice.DeleteAsync(P("/home/a.txt"), Recursive: false);

            clock.Now += TimeSpan.FromDays(29);
            await vfs.Versions.SweepAsync();
            Assert.That(await Trash(alice), Has.Length.EqualTo(1));

            clock.Now += TimeSpan.FromDays(2);
            await vfs.Versions.SweepAsync();
            Assert.That(await Trash(alice), Is.Empty);

        }

        [Test]
        public async Task ManyVersions_AreThinned_AndTheOneOfLastNightStays()
        {

            clock.Now = new DateTimeOffset(2026, 12, 13, 23, 59, 0, TimeSpan.Zero);

            await Write(alice, "/home/a.txt", "last night");

            // From 8:00 on, every ten minutes until 12:00.
            clock.Now = new DateTimeOffset(2026, 12, 14, 8, 0, 0, TimeSpan.Zero);

            for (var i = 0; i <= 24; i++)
            {
                await Write(alice, "/home/a.txt", $"version {i}");
                clock.Now += TimeSpan.FromMinutes(10);
            }

            // Two days later: one of that day, and the last.
            clock.Now += TimeSpan.FromDays(2);
            await vfs.Versions.SweepAsync();

            Assert.That(await Old(alice, "/home/a.txt"), Is.EqualTo(new[] { "version 23", "last night" }));

        }

        [Test]
        public async Task AQuota_BoundsWhatIsKept_AndTheOldestGoesFirst()
        {

            accounts.SetQuota("alice", 100);

            foreach (var name in new[] { "a", "b", "c" })
            {
                await Write(alice, $"/home/{name}", new String('x', 40));
                await alice.DeleteAsync(P($"/home/{name}"), Recursive: false);
                clock.Now += TimeSpan.FromSeconds(1);
            }

            Assert.That(await Trash(alice), Is.EqualTo(new[] { "/home/c", "/home/b" }));
            Assert.That((await alice.QuotaAsync()).Used, Is.Zero, "the trash does not count");

        }

        [Test]
        public async Task AFullDisk_TakesTheOldest_ButNotOfTheLastHour()
        {

            await Write(alice, "/home/old", "old");
            await alice.DeleteAsync(P("/home/old"), Recursive: false);

            clock.Now += TimeSpan.FromHours(2);
            vfs.Versions.DiskSpace = _ => (0, 1L << 40);

            await Write(alice, "/home/new", "new");
            await alice.DeleteAsync(P("/home/new"), Recursive: false);

            Assert.That(await Trash(alice), Is.EqualTo(new[] { "/home/new" }));

        }

        [Test]
        public async Task SwitchedOff_NothingIsKept()
        {

            vfs.Versions.KeepFor = TimeSpan.Zero;

            await Write(alice, "/home/a.txt", "a");
            await Write(alice, "/home/a.txt", "b");
            await alice.DeleteAsync(P("/home/a.txt"), Recursive: false);

            Assert.That(await Trash(alice), Is.Empty);
            Assert.That(Directory.EnumerateFileSystemEntries(Path.Combine(root, "homes", "alice")), Is.Empty);

        }

        #endregion

        #region Over HTTP

        [Test]
        public async Task OverHTTP()
        {

            accounts.SetPassword("alice", "alices-password");

            await using var server = await MimirServer.Start(new MimirServerOptions {
                                                                 FileSystem     = vfs,
                                                                 ListenAddress  = IPvXAddress.Localhost,
                                                                 Port           = 0,
                                                                 Clock          = clock
                                                             });

            using var client = new HttpClient { BaseAddress = new Uri($"http://localhost:{server.Port}/api/v1/") };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String("alice:alices-password"u8));

            static StringContent Restore(String Id)
                => new ($"{{\"restore\":\"{Id}\"}}", Encoding.UTF8, "application/json");

            async Task<JsonElement[]> Entries(String Path, String Name)
            {
                using var json = JsonDocument.Parse(await client.GetStringAsync(Path));
                Assert.That(json.RootElement.GetProperty("keepDays").GetDouble(), Is.EqualTo(30));
                return [ .. json.RootElement.GetProperty(Name).EnumerateArray().Select(element => element.Clone()) ];
            }

            foreach (var text in new[] { "one", "two" })
                (await client.PutAsync("files/home/a%20b.txt", new StringContent(text))).EnsureSuccessStatusCode();

            var version = (await Entries("versions/home/a%20b.txt", "versions")).Single();
            var id      = version.GetProperty("id").GetString()!;

            using (var old = await client.GetAsync($"versions/home/a%20b.txt?id={id}"))
            {
                Assert.That(await old.Content.ReadAsStringAsync(), Is.EqualTo("one"));
                Assert.That(old.Content.Headers.ContentDisposition?.DispositionType, Is.EqualTo("attachment"));
                Assert.That(old.Headers.GetValues("Content-Security-Policy").Single(), Does.StartWith("sandbox"));
            }

            (await client.PostAsync("versions/home/a%20b.txt", Restore(id))).EnsureSuccessStatusCode();
            Assert.That(await client.GetStringAsync("files/home/a%20b.txt"), Is.EqualTo("one"));

            Assert.That((await client.DeleteAsync("files/home/a%20b.txt")).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

            var thing = (await Entries("trash", "entries")).Single();
            Assert.That(thing.GetProperty("path").GetString(), Is.EqualTo("/home/a b.txt"));

            (await client.PostAsync("trash", Restore(thing.GetProperty("id").GetString()!))).EnsureSuccessStatusCode();
            Assert.That(await client.GetStringAsync("files/home/a%20b.txt"), Is.EqualTo("one"));

            await client.DeleteAsync("files/home/a%20b.txt");

            Assert.That((await client.DeleteAsync("trash")).            StatusCode,  Is.EqualTo(HttpStatusCode.BadRequest), "everything only for who says so");
            Assert.That((await client.DeleteAsync("trash?id=nothing")). StatusCode,  Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That((await client.DeleteAsync("trash?all")).        StatusCode,  Is.EqualTo(HttpStatusCode.NoContent));
            Assert.That(await Entries("trash", "entries"), Is.Empty);

        }

        #endregion

    }

}
