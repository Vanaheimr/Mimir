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

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Hermod.SSH.SFTP;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir.Tests
{

    /// <summary>
    /// The virtual file system over SFTP, without the SSH around it: paths,
    /// uploads in any order that become the file only when closed, what a
    /// login may, locks, and attributes.
    /// </summary>
    [TestFixture]
    public class MimirSftpFileSystemTests
    {

        #region Data

        private const SftpOpenFlags Upload = SftpOpenFlags.Write | SftpOpenFlags.Create | SftpOpenFlags.Truncate;

        private String             root        = null!;
        private Accounts           accounts    = null!;
        private VirtualFileSystem  fileSystem  = null!;

        #endregion

        #region SetUp() / TearDown()

        [SetUp]
        public void SetUp()
        {

            root = Path.Combine(Path.GetTempPath(), "mimir-sftp-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "photos", "album"));
            Directory.CreateDirectory(Path.Combine(root, "team"));
            File.WriteAllText(Path.Combine(root, "photos", "album", "one.txt"), "one");
            File.WriteAllText(Path.Combine(root, "photos", "notes.txt"),        "0123456789");

            accounts = new Accounts(null);
            accounts.Add("alice", "a long password", [ "family" ]);
            accounts.Add("bob",   "a long password");

            var mounts = new MountTable(null);
            mounts.Add(VirtualPath.Parse("/photos"), Path.Combine(root, "photos"), null, [ new MountGrant("@family", Access.Write), new MountGrant("*", Access.Read) ]);
            mounts.Add(VirtualPath.Parse("/team"),   Path.Combine(root, "team"),   null, [ new MountGrant("@family", Access.Write) ]);

            fileSystem = new VirtualFileSystem(accounts,
                                               mounts,
                                               login => new LocalStorage(Path.Combine(root, "homes", login), CreateRoot: true),
                                               mount => new LocalStorage(mount.Directory));

        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }

        #endregion

        #region Helpers

        private MimirSftpFileSystem Sftp(String Login)
            => new (fileSystem, Login);

        private String OnDisk(params String[] Path)
            => File.ReadAllText(System.IO.Path.Combine([ root, .. Path ]));

        private IEnumerable<String> Leftovers()
            => Directory.EnumerateFiles(root, $"{VirtualPath.ReservedPrefix}*", SearchOption.AllDirectories);

        private static async Task<SftpStatusCode> Refused(Func<Task> Operation)
        {
            try
            {
                await Operation();
            }
            catch (SftpException e)
            {
                return e.Code;
            }
            throw new AssertionException("It was not refused.");
        }

        #endregion


        [Test]
        public async Task Paths_BeginInTheHomeDirectory_AndClimbNoHigherThanTheRoot()
        {

            await using var sftp = Sftp("alice");

            Assert.Multiple(async () => {
                Assert.That(await sftp.RealPathAsync("."),                       Is.EqualTo("/home"));
                Assert.That(await sftp.RealPathAsync(""),                        Is.EqualTo("/home"));
                Assert.That(await sftp.RealPathAsync("docs/./a.txt"),            Is.EqualTo("/home/docs/a.txt"));
                Assert.That(await sftp.RealPathAsync(".."),                      Is.EqualTo("/"));
                Assert.That(await sftp.RealPathAsync("../../../photos//album/"), Is.EqualTo("/photos/album"));
                Assert.That(await sftp.RealPathAsync("/team/../photos"),         Is.EqualTo("/photos"));
            });

            Assert.That(await Refused(async () => await sftp.StatAsync("/photos/a:b")),        Is.EqualTo(SftpStatusCode.NoSuchFile));
            Assert.That(await Refused(async () => await sftp.MakeDirectoryAsync("/home/a:b")), Is.EqualTo(SftpStatusCode.Failure));

        }

        [Test]
        public async Task AQuota_IsKept_WhileAnUploadGrows_AndWhenItIsClosed()
        {

            accounts.SetQuota("alice", 1536 * 1024);

            await using var sftp = Sftp("alice");

            var small  = await sftp.OpenAsync("/home/small.bin", Upload);
            await sftp.WriteAsync(small, 0, new Byte[1024 * 1024]);
            await sftp.CloseAsync(small);

            var big    = await sftp.OpenAsync("/home/big.bin", Upload);

            // Asked for room up to 1 MiB ahead: 256 KiB fit, and so do 512 KiB more.
            await sftp.WriteAsync(big, 0,          new Byte[256 * 1024]);
            await sftp.WriteAsync(big, 256 * 1024, new Byte[512 * 1024]);

            Assert.That(await Refused(async () => await sftp.WriteAsync(big, 768 * 1024, new Byte[768 * 1024])), Is.EqualTo(SftpStatusCode.Failure),
                        "beyond what was asked for, 1.5 MiB more do not fit");

            Assert.That(await Refused(async () => await sftp.CloseAsync(big)), Is.EqualTo(SftpStatusCode.Failure),
                        "1 MiB and 768 KiB are more than 1.5 MiB - checked once more when it becomes the file");

            Assert.That(File.Exists(Path.Combine(root, "homes", "alice", "big.bin")), Is.False);
            Assert.That(Leftovers(), Is.Empty);

            var photos = await sftp.OpenAsync("/photos/big.bin", Upload);
            await sftp.WriteAsync(photos, 0, new Byte[2 * 1024 * 1024]);
            await sftp.CloseAsync(photos);

        }

        [Test]
        public async Task AnUpload_WrittenInAnyOrder_BecomesTheFileOnlyWhenClosed()
        {

            await using var sftp   = Sftp("alice");
            await using var other  = Sftp("alice");

            var handle = await sftp.OpenAsync("/photos/notes.txt", Upload);

            await sftp.WriteAsync(handle, 5, "world"u8.ToArray());
            await sftp.WriteAsync(handle, 0, "hello"u8.ToArray());

            Assert.Multiple(async () => {
                Assert.That(OnDisk("photos", "notes.txt"),                           Is.EqualTo("0123456789"), "everybody else reads what it was");
                Assert.That((await other.StatAsync("/photos/notes.txt")).Size,       Is.EqualTo(10));
                Assert.That((await sftp. StatAsync("/photos/notes.txt")).Size,       Is.EqualTo(10), "the session itself sees how far it got");
                Assert.That(Leftovers().Count(),                                     Is.EqualTo(1));
            });

            await sftp.CloseAsync(handle);

            Assert.Multiple(() => {
                Assert.That(OnDisk("photos", "notes.txt"), Is.EqualTo("helloworld"));
                Assert.That(Leftovers(),                   Is.Empty);
                Assert.That(sftp.OpenHandles,              Is.EqualTo(0));
            });

        }

        [Test]
        public async Task AnUploadLeftOpen_WhenTheSessionEnds_IsThrownAway()
        {

            var sftp    = Sftp("alice");
            var handle  = await sftp.OpenAsync("/photos/notes.txt", Upload);

            await sftp.WriteAsync(handle, 0, "half"u8.ToArray());

            var created = await sftp.OpenAsync("/home/new.txt", Upload);
            await sftp.WriteAsync(created, 0, "new"u8.ToArray());

            var ended = false;
            await using (var withEnd = new MimirSftpFileSystem(fileSystem, "alice", Ended: () => ended = true))
            { }

            await sftp.DisposeAsync();

            Assert.Multiple(() => {
                Assert.That(OnDisk("photos", "notes.txt"),                              Is.EqualTo("0123456789"));
                Assert.That(File.Exists(Path.Combine(root, "homes", "alice", "new.txt")), Is.False);
                Assert.That(Leftovers(),                                                Is.Empty);
                Assert.That(ended,                                                      Is.True);
            });

        }

        [Test]
        public async Task OpeningWithoutTruncate_KeepsWhatIsThere_AndAppendWritesAtTheEnd()
        {

            await using var sftp = Sftp("alice");

            var handle = await sftp.OpenAsync("/photos/notes.txt", SftpOpenFlags.Read | SftpOpenFlags.Write);
            await sftp.WriteAsync(handle, 2, "ab"u8.ToArray());
            Assert.That(Encoding.UTF8.GetString(await sftp.ReadAsync(handle, 0, 100)), Is.EqualTo("01ab456789"));
            await sftp.CloseAsync(handle);

            handle = await sftp.OpenAsync("/photos/notes.txt", SftpOpenFlags.Write | SftpOpenFlags.Append);
            await sftp.WriteAsync(handle, 0, "!"u8.ToArray());
            await sftp.CloseAsync(handle);

            Assert.That(OnDisk("photos", "notes.txt"), Is.EqualTo("01ab456789!"));

            Assert.That(await Refused(async () => await sftp.OpenAsync("/photos/notes.txt", Upload | SftpOpenFlags.Exclusive)), Is.EqualTo(SftpStatusCode.Failure));
            Assert.That(await Refused(async () => await sftp.OpenAsync("/photos/nothing.txt", SftpOpenFlags.Write)),           Is.EqualTo(SftpStatusCode.NoSuchFile));
            Assert.That(await Refused(async () => await sftp.OpenAsync("/photos/album", Upload)),                             Is.EqualTo(SftpStatusCode.Failure));

        }

        [Test]
        public async Task AFileOpenedOnlyToBeRead_IsLeftAsItWas()
        {

            var before = File.GetLastWriteTimeUtc(Path.Combine(root, "photos", "notes.txt"));

            await using var sftp = Sftp("alice");

            var handle = await sftp.OpenAsync("/photos/notes.txt", SftpOpenFlags.Read | SftpOpenFlags.Write);
            await sftp.CloseAsync(handle);

            Assert.That(File.GetLastWriteTimeUtc(Path.Combine(root, "photos", "notes.txt")), Is.EqualTo(before));

        }

        [Test]
        public async Task Reading_GivesRangesAndThenTheEnd()
        {

            await using var sftp = Sftp("bob");

            var handle = await sftp.OpenAsync("/photos/notes.txt", SftpOpenFlags.Read);

            Assert.Multiple(async () => {
                Assert.That(Encoding.UTF8.GetString(await sftp.ReadAsync(handle, 3, 4)),   Is.EqualTo("3456"));
                Assert.That(Encoding.UTF8.GetString(await sftp.ReadAsync(handle, 8, 100)), Is.EqualTo("89"));
                Assert.That(await sftp.ReadAsync(handle, 10, 100),                         Is.Empty);
            });

            Assert.That(await Refused(async () => await sftp.WriteAsync(handle, 0, "x"u8.ToArray())), Is.EqualTo(SftpStatusCode.PermissionDenied));

            await sftp.CloseAsync(handle);

            Assert.That(await Refused(async () => await sftp.CloseAsync(handle)), Is.EqualTo(SftpStatusCode.Failure));

        }

        [Test]
        public async Task Listings_ShowWhatTheLoginSees_AndWhetherItMayWrite()
        {

            await using var alice  = Sftp("alice");
            await using var bob    = Sftp("bob");

            async Task<IReadOnlyList<SftpDirectoryEntry>> List(MimirSftpFileSystem Sftp, String Path)
            {
                var handle  = await Sftp.OpenDirectoryAsync(Path);
                var entries = await Sftp.ReadDirectoryAsync(handle);
                Assert.That(await Sftp.ReadDirectoryAsync(handle), Is.Empty);
                await Sftp.CloseAsync(handle);
                return entries;
            }

            Assert.That((await List(alice, "/")).Select(entry => entry.Name), Is.EqualTo(new[] { "home", "photos", "team" }));
            Assert.That((await List(bob,   "/")).Select(entry => entry.Name), Is.EqualTo(new[] { "home", "photos" }));

            var forBob = await List(bob, "/photos");

            Assert.Multiple(() => {
                Assert.That(forBob.Select(entry => entry.Name),                         Is.EqualTo(new[] { "album", "notes.txt" }));
                Assert.That(forBob[0].Attributes.IsDirectory,                           Is.True);
                Assert.That(forBob[0].Attributes.Permissions,                           Is.EqualTo(0x416D), "040555");
                Assert.That(forBob[1].Attributes.Permissions,                           Is.EqualTo(0x8124), "0100444");
                Assert.That(forBob[1].Attributes.Size,                                  Is.EqualTo(10));
            });

            Assert.That((await List(alice, "/photos"))[1].Attributes.Permissions, Is.EqualTo(0x81A4), "0100644");

            Assert.That(await Refused(async () => await bob.OpenAsync("/photos/new.txt", Upload)), Is.EqualTo(SftpStatusCode.PermissionDenied));
            Assert.That(await Refused(async () => await bob.StatAsync("/team")),                   Is.EqualTo(SftpStatusCode.NoSuchFile));
            Assert.That(await Refused(async () => await bob.MakeDirectoryAsync("/new")),           Is.EqualTo(SftpStatusCode.PermissionDenied));

        }

        [Test]
        public async Task RemovingAndRenaming_GoAsSftpHasIt()
        {

            await using var sftp = Sftp("alice");

            Assert.That(await Refused(async () => await sftp.RemoveAsync("/photos/album")),          Is.EqualTo(SftpStatusCode.Failure), "remove is for files");
            Assert.That(await Refused(async () => await sftp.RemoveDirectoryAsync("/photos/album")), Is.EqualTo(SftpStatusCode.Failure), "not empty");
            Assert.That(await Refused(async () => await sftp.RemoveDirectoryAsync("/photos/notes.txt")), Is.EqualTo(SftpStatusCode.Failure));

            await sftp.RemoveAsync("/photos/album/one.txt");
            await sftp.RemoveDirectoryAsync("/photos/album");

            await sftp.MakeDirectoryAsync("/photos/new");

            var handle = await sftp.OpenAsync("/photos/other.txt", Upload);
            await sftp.WriteAsync(handle, 0, "other"u8.ToArray());
            await sftp.CloseAsync(handle);

            Assert.That(await Refused(async () => await sftp.RenameAsync("/photos/other.txt", "/photos/notes.txt")), Is.EqualTo(SftpStatusCode.Failure), "SFTP's rename does not replace");
            Assert.That(await Refused(async () => await sftp.RenameAsync("/photos/other.txt", "/team/other.txt")),   Is.EqualTo(SftpStatusCode.Failure), "another mount");

            await sftp.RenameReplacingAsync("/photos/other.txt", "/photos/notes.txt");
            await sftp.RenameAsync("/photos/notes.txt", "/photos/new/notes.txt");

            Assert.That(OnDisk("photos", "new", "notes.txt"), Is.EqualTo("other"));

            Assert.That(await Refused(async () => await sftp.RemoveDirectoryAsync("/photos")), Is.EqualTo(SftpStatusCode.PermissionDenied), "a mount point");

        }

        [Test]
        public async Task Attributes_SetTheTimeAndTheSize_AndNothingMimirDoesNotKeep()
        {

            await using var sftp = Sftp("alice");

            var then = new DateTimeOffset(2020, 2, 2, 12, 0, 0, TimeSpan.Zero);

            await sftp.SetAttributesAsync("/photos/notes.txt", new SftpFileAttributes { ModifyTime = then });
            Assert.That((await sftp.StatAsync("/photos/notes.txt")).ModifyTime, Is.EqualTo(then));

            await sftp.SetAttributesAsync("/photos/notes.txt", new SftpFileAttributes { Size = 4, Permissions = 0x81A4 });
            Assert.That(OnDisk("photos", "notes.txt"), Is.EqualTo("0123"));

            // As "put -p" does it: the times set on the open file, before it is closed.
            var handle = await sftp.OpenAsync("/home/kept.txt", Upload);
            await sftp.WriteAsync(handle, 0, "kept"u8.ToArray());
            await sftp.SetAttributesAsync("/home/kept.txt", new SftpFileAttributes { ModifyTime = then, Size = 3 });
            await sftp.CloseAsync(handle);

            Assert.Multiple(async () => {
                Assert.That(OnDisk("homes", "alice", "kept.txt"),                     Is.EqualTo("kep"));
                Assert.That((await sftp.StatAsync("/home/kept.txt")).ModifyTime,     Is.EqualTo(then));
            });

            Assert.That(await Refused(async () => await sftp.SetAttributesAsync("/photos/notes.txt", new SftpFileAttributes { UserId = 0, GroupId = 0 })),     Is.EqualTo(SftpStatusCode.OpUnsupported));
            Assert.That(await Refused(async () => await sftp.SetAttributesAsync("/photos/notes.txt", new SftpFileAttributes { Size = 0, UserId = 0, GroupId = 0 })), Is.EqualTo(SftpStatusCode.OpUnsupported));
            Assert.That(OnDisk("photos", "notes.txt"), Is.EqualTo("0123"), "all or nothing");

            await using var bob = Sftp("bob");
            Assert.That(await Refused(async () => await bob.SetAttributesAsync("/photos/notes.txt", new SftpFileAttributes { ModifyTime = then })), Is.EqualTo(SftpStatusCode.PermissionDenied));

        }

        [Test]
        public async Task AnotherMode_IsPassedOver_WhereTheLoginMayWrite()
        {

            await using var sftp = Sftp("alice");

            var then = new DateTimeOffset(2020, 2, 2, 12, 0, 0, TimeSpan.Zero);

            // As "put -p" of a file with the mode 0600 does it, before the close.
            var handle = await sftp.OpenAsync("/home/private.txt", Upload);
            await sftp.WriteAsync(handle, 0, "private"u8.ToArray());
            await sftp.SetAttributesAsync("/home/private.txt", new SftpFileAttributes { Permissions = 0x8180, AccessTime = then, ModifyTime = then });
            await sftp.CloseAsync(handle);

            // On a file and a directory that are there already.
            await sftp.SetAttributesAsync("/photos/notes.txt", new SftpFileAttributes { Permissions = 0x81FF, Size = 4, ModifyTime = then });
            await sftp.SetAttributesAsync("/photos/album",     new SftpFileAttributes { Permissions = 0x41C0, ModifyTime = then });

            // The mode alone: "scp -r" for every directory, Midnight Commander for
            // every file - while it is being written and after it.
            await sftp.SetAttributesAsync("/photos/notes.txt", new SftpFileAttributes { Permissions = 0x8180 });
            await sftp.SetAttributesAsync("/photos/album",     new SftpFileAttributes { Permissions = 0x41C0 });

            var open = await sftp.OpenAsync("/home/open.txt", Upload);
            await sftp.SetAttributesAsync("/home/open.txt", new SftpFileAttributes { Permissions = 0x8180 });
            await sftp.CloseAsync(open);

            var written    = await sftp.StatAsync("/home/private.txt");
            var file       = await sftp.StatAsync("/photos/notes.txt");
            var directory  = await sftp.StatAsync("/photos/album");

            Assert.Multiple(() => {
                Assert.That(OnDisk("homes", "alice", "private.txt"),  Is.EqualTo("private"));
                Assert.That(OnDisk("photos", "notes.txt"),            Is.EqualTo("0123"));
                Assert.That(written.  ModifyTime,                     Is.EqualTo(then));
                Assert.That(file.     ModifyTime,                     Is.EqualTo(then));
                Assert.That(directory.ModifyTime,                     Is.EqualTo(then));
                Assert.That(written.  Permissions & 0xFFF,            Is.EqualTo(0x1A4), "the mode is the one Mimir shows");
                Assert.That(file.     Permissions & 0xFFF,            Is.EqualTo(0x1A4));
                Assert.That(directory.Permissions & 0xFFF,            Is.EqualTo(0x1ED));
            });

            // An owner that comes with it is refused all the same.
            Assert.That(await Refused(async () => await sftp.SetAttributesAsync("/photos/album", new SftpFileAttributes { Permissions = 0x41C0, UserId = 0, GroupId = 0 })), Is.EqualTo(SftpStatusCode.OpUnsupported));

            // Who may not write may not change the mode either, only name the one shown.
            await using var bob = Sftp("bob");
            await bob.SetAttributesAsync("/photos/notes.txt", new SftpFileAttributes { Permissions = 0x8124 });
            Assert.That(await Refused(async () => await bob.SetAttributesAsync("/photos/notes.txt", new SftpFileAttributes { Permissions = 0x8180 })),                    Is.EqualTo(SftpStatusCode.PermissionDenied));
            Assert.That(await Refused(async () => await bob.SetAttributesAsync("/photos/album",     new SftpFileAttributes { Permissions = 0x41C0 })),                    Is.EqualTo(SftpStatusCode.PermissionDenied));
            Assert.That(await Refused(async () => await bob.SetAttributesAsync("/",                 new SftpFileAttributes { Permissions = 0x41C0 })),                    Is.EqualTo(SftpStatusCode.PermissionDenied));
            Assert.That(await Refused(async () => await bob.SetAttributesAsync("/team",             new SftpFileAttributes { Permissions = 0x41C0 })),                    Is.EqualTo(SftpStatusCode.NoSuchFile), "a name is not given away");
            Assert.That(await Refused(async () => await bob.SetAttributesAsync("/photos/notes.txt", new SftpFileAttributes { Permissions = 0x8180, ModifyTime = then })), Is.EqualTo(SftpStatusCode.PermissionDenied));
            Assert.That(await Refused(async () => await bob.SetAttributesAsync("/photos/notes.txt", new SftpFileAttributes { Permissions = 0x8180, Size = 0 })),          Is.EqualTo(SftpStatusCode.PermissionDenied));
            Assert.That(OnDisk("photos", "notes.txt"), Is.EqualTo("0123"));

        }

        [Test]
        public async Task WhatIsLockedOverWebDAV_IsLockedOverSftp()
        {

            var alice = fileSystem.For(accounts.Find("alice")!);
            await alice.LockAsync(VirtualPath.Parse("/photos/notes.txt"), Exclusive: true, Infinite: false, Owner: null, Timeout: TimeSpan.FromMinutes(5));

            await using var sftp = Sftp("alice");

            Assert.That(await Refused(async () => await sftp.OpenAsync("/photos/notes.txt", Upload)), Is.EqualTo(SftpStatusCode.PermissionDenied));
            Assert.That(await Refused(async () => await sftp.RemoveAsync("/photos/notes.txt")),       Is.EqualTo(SftpStatusCode.PermissionDenied));

            // Locked while it was being written: the close is refused, and the file stays.
            var handle = await sftp.OpenAsync("/photos/album/one.txt", Upload);
            await sftp.WriteAsync(handle, 0, "changed"u8.ToArray());
            await alice.LockAsync(VirtualPath.Parse("/photos/album/one.txt"), Exclusive: true, Infinite: false, Owner: null, Timeout: TimeSpan.FromMinutes(5));

            Assert.That(await Refused(async () => await sftp.CloseAsync(handle)), Is.EqualTo(SftpStatusCode.PermissionDenied));
            Assert.That(OnDisk("photos", "album", "one.txt"), Is.EqualTo("one"));
            Assert.That(Leftovers(), Is.Empty);

        }

        #region A file being written, for the session that writes it

        private static SftpOpenFlags Writing
            => SftpOpenFlags.Write | SftpOpenFlags.Create;

        private static async Task<String> Content(MimirSftpFileSystem Sftp, String Path)
        {

            var handle = await Sftp.OpenAsync(Path, SftpOpenFlags.Read);

            try
            {
                return Encoding.UTF8.GetString(await Sftp.ReadAsync(handle, 0, 1000));
            }
            finally
            {
                await Sftp.CloseAsync(handle);
            }

        }

        private static async Task<String> Begin(MimirSftpFileSystem Sftp, String Path, String Text, SftpOpenFlags Flags = Upload)
        {
            var handle = await Sftp.OpenAsync(Path, Flags);
            await Sftp.WriteAsync(handle, 0, Encoding.UTF8.GetBytes(Text));
            return handle;
        }

        private static async Task<Dictionary<String, Int64?>> Listed(MimirSftpFileSystem Sftp, String Path)
        {
            var handle   = await Sftp.OpenDirectoryAsync(Path);
            var entries  = await Sftp.ReadDirectoryAsync(handle);
            await Sftp.CloseAsync(handle);
            return entries.ToDictionary(entry => entry.Name, entry => entry.Attributes.Size);
        }

        private String InHome(String Name)
            => OnDisk("homes", "alice", Name);

        private Boolean IsInHome(String Name)
            => File.Exists(Path.Combine(root, "homes", "alice", Name));


        [Test]
        public async Task AFileBeingWritten_IsThere_ForItsSession_AndForNobodyElse()
        {

            await using var sftp   = Sftp("alice");
            await using var other  = Sftp("alice");

            var created   = await Begin(sftp, "/home/new.txt",     "one");
            var replaced  = await Begin(sftp, "/photos/notes.txt", "new");

            Assert.Multiple(async () => {

                Assert.That(await Content(sftp, "/home/new.txt"),                Is.EqualTo("one"));
                Assert.That(await Content(sftp, "/photos/notes.txt"),            Is.EqualTo("new"));
                Assert.That((await sftp.StatAsync("/home/new.txt")).Size,        Is.EqualTo(3));
                Assert.That(await Listed(sftp, "/home"),                         Is.EqualTo(new Dictionary<String, Int64?> { ["new.txt"] = 3 }));
                Assert.That((await Listed(sftp, "/photos"))["notes.txt"],        Is.EqualTo(3));

                Assert.That(await Content(other, "/photos/notes.txt"),           Is.EqualTo("0123456789"));
                Assert.That((await Listed(other, "/photos"))["notes.txt"],       Is.EqualTo(10));
                Assert.That(await Listed(other, "/home"),                        Is.Empty);

            });

            Assert.That(await Refused(async () => await other.OpenAsync("/home/new.txt", SftpOpenFlags.Read)),                            Is.EqualTo(SftpStatusCode.NoSuchFile));
            Assert.That(await Refused(async () => await sftp. OpenAsync("/home/new.txt", Writing | SftpOpenFlags.Exclusive)),             Is.EqualTo(SftpStatusCode.Failure));
            Assert.That(await Refused(async () => await sftp. MakeDirectoryAsync("/home/new.txt")),                                       Is.EqualTo(SftpStatusCode.Failure));

            await sftp.CloseAsync(created);
            await sftp.CloseAsync(replaced);

            Assert.Multiple(() => {
                Assert.That(InHome("new.txt"),              Is.EqualTo("one"));
                Assert.That(OnDisk("photos", "notes.txt"),  Is.EqualTo("new"));
                Assert.That(sftp.OpenHandles,               Is.EqualTo(0));
                Assert.That(Leftovers(),                    Is.Empty);
            });

        }

        [Test]
        public async Task TwoWritersOfOneSession_WriteTheSameFile_WhicheverClosesFirst([Values] Boolean FirstClosesFirst)
        {

            await using var sftp = Sftp("alice");

            var first   = await Begin(sftp, "/home/log.txt", "one\n", Writing);
            var second  = await sftp.OpenAsync("/home/log.txt", Writing | SftpOpenFlags.Append);

            // As sshfs sends "printf one > t; printf two >> t": WRITE, OPEN, CLOSE, WRITE.
            if (FirstClosesFirst)
            {
                await sftp.CloseAsync(first);
                Assert.That(InHome("log.txt"), Is.EqualTo("one\n"), "closed, and so there for everybody");
            }

            await sftp.WriteAsync(second, 0, "two\n"u8.ToArray());
            Assert.That(await Content(sftp, "/home/log.txt"), Is.EqualTo("one\ntwo\n"));

            await sftp.CloseAsync(second);
            Assert.That(InHome("log.txt"), Is.EqualTo("one\ntwo\n"));

            if (!FirstClosesFirst)
                await sftp.CloseAsync(first);

            Assert.Multiple(() => {
                Assert.That(InHome("log.txt"),  Is.EqualTo("one\ntwo\n"));
                Assert.That(sftp.OpenHandles,   Is.EqualTo(0));
                Assert.That(Leftovers(),        Is.Empty);
            });

        }

        [Test]
        public async Task AReader_GoesOn_WhenTheFileItReadsIsClosed()
        {

            await using var sftp = Sftp("alice");

            var writer  = await Begin(sftp, "/home/new.txt", "0123456789");
            var reader  = await sftp.OpenAsync("/home/new.txt", SftpOpenFlags.Read);

            Assert.That(await sftp.ReadAsync(reader, 0, 5), Is.EqualTo("01234"u8.ToArray()));
            await sftp.CloseAsync(writer);
            Assert.That(await sftp.ReadAsync(reader, 5, 5), Is.EqualTo("56789"u8.ToArray()));

            // Written anew, and given up: the reader keeps what it had.
            var again   = await Begin(sftp, "/home/new.txt", "x");
            await sftp.AbandonAsync(again);
            Assert.That(await sftp.ReadAsync(reader, 0, 5), Is.EqualTo("01234"u8.ToArray()));

            await sftp.CloseAsync(reader);

            // Nothing was ever closed: nothing to go on reading.
            writer  = await Begin(sftp, "/home/never.txt", "never");
            reader  = await sftp.OpenAsync("/home/never.txt", SftpOpenFlags.Read);
            await sftp.AbandonAsync(writer);
            Assert.That(await Refused(async () => await sftp.ReadAsync(reader, 0, 5)), Is.EqualTo(SftpStatusCode.Failure));
            await sftp.CloseAsync(reader);

            Assert.Multiple(() => {
                Assert.That(IsInHome("never.txt"),  Is.False);
                Assert.That(sftp.OpenHandles,       Is.EqualTo(0));
                Assert.That(Leftovers(),            Is.Empty);
            });

        }

        [Test]
        public async Task WhatWasClosed_Stays_WhenAnotherHandleIsLeftOpen()
        {

            var sftp    = Sftp("alice");
            var first   = await Begin(sftp, "/home/log.txt", "one", Writing);
            var second  = await sftp.OpenAsync("/home/log.txt", Writing | SftpOpenFlags.Append);

            await sftp.CloseAsync(first);
            await sftp.WriteAsync(second, 0, "two"u8.ToArray());
            await sftp.DisposeAsync();

            Assert.Multiple(() => {
                Assert.That(InHome("log.txt"),  Is.EqualTo("one"));
                Assert.That(Leftovers(),        Is.Empty);
            });

        }

        [Test]
        public async Task WhatSomebodyElseMadeOfAClosedFile_Counts_ThoughAHandleIsStillOpen()
        {

            await using var sftp   = Sftp("alice");
            await using var other  = Sftp("alice");

            var first  = await Begin(sftp, "/photos/notes.txt", "one");
            var idle   = await sftp.OpenAsync("/photos/notes.txt", SftpOpenFlags.Read | SftpOpenFlags.Write);
            await sftp.CloseAsync(first);

            await other.CloseAsync(await Begin(other, "/photos/notes.txt", "somebody else's "));

            Assert.That((await sftp.StatAsync("/photos/notes.txt")).Size,        Is.EqualTo(16));
            Assert.That((await Listed(sftp, "/photos"))["notes.txt"],            Is.EqualTo(16));
            Assert.That(await Content(sftp, "/photos/notes.txt"),                Is.EqualTo("somebody else's "));
            Assert.That(await Refused(async () => await sftp.ReadAsync (idle, 0, 100)),             Is.EqualTo(SftpStatusCode.Failure));
            Assert.That(await Refused(async () => await sftp.WriteAsync(idle, 0, "x"u8.ToArray())), Is.EqualTo(SftpStatusCode.Failure), "not into somebody else's file");

            await sftp.CloseAsync(await Begin(sftp, "/photos/notes.txt", "and more", SftpOpenFlags.Write | SftpOpenFlags.Append));
            await sftp.CloseAsync(idle);
            Assert.That(OnDisk("photos", "notes.txt"),                           Is.EqualTo("somebody else's and more"));

            // And removed by somebody else.
            first  = await Begin(sftp, "/home/f", "one");
            idle   = await sftp.OpenAsync("/home/f", SftpOpenFlags.Write);
            await sftp. CloseAsync(first);
            await other.RemoveAsync("/home/f");

            Assert.That(await Refused(async () => await sftp.StatAsync("/home/f")),                     Is.EqualTo(SftpStatusCode.NoSuchFile));
            Assert.That(await Refused(async () => await sftp.OpenAsync("/home/f", SftpOpenFlags.Read)), Is.EqualTo(SftpStatusCode.NoSuchFile));
            Assert.That(await Listed(sftp, "/home"),                                                    Is.Empty);

            await sftp.CloseAsync(idle);

            Assert.Multiple(() => {
                Assert.That(IsInHome("f"),     Is.False);
                Assert.That(sftp.OpenHandles,  Is.EqualTo(0));
                Assert.That(Leftovers(),       Is.Empty);
            });

        }

        [Test]
        public async Task AFileSomebodyReads_CanBeReplaced()
        {

            await using var sftp   = Sftp("alice");
            await using var other  = Sftp("bob");

            var reader = await other.OpenAsync("/photos/notes.txt", SftpOpenFlags.Read);

            await sftp.CloseAsync(await Begin(sftp, "/photos/notes.txt", "new"));
            Assert.That(OnDisk("photos", "notes.txt"), Is.EqualTo("new"));

            await sftp.CloseAsync(await Begin(sftp, "/photos/notes.tmp", "newer"));
            await sftp.RenameReplacingAsync("/photos/notes.tmp", "/photos/notes.txt");

            Assert.That(OnDisk("photos", "notes.txt"),         Is.EqualTo("newer"));
            Assert.That(await other.ReadAsync(reader, 0, 100), Is.EqualTo("0123456789"u8.ToArray()));

        }

        [Test]
        public async Task AFileBegunAnew_IsNotPublishedHalfWritten_ByTheCloseOfTheOldWriter()
        {

            await using var sftp = Sftp("alice");

            var first   = await Begin(sftp, "/photos/notes.txt", "first");
            var second  = await Begin(sftp, "/photos/notes.txt", "sec");

            await sftp.CloseAsync(first);
            Assert.That(OnDisk("photos", "notes.txt"), Is.EqualTo("0123456789"), "half of the second is nobody's file");

            await sftp.WriteAsync(second, 3, "ond"u8.ToArray());
            await sftp.CloseAsync(second);
            Assert.That(OnDisk("photos", "notes.txt"), Is.EqualTo("second"));

        }

        [Test]
        public async Task AFileRenamedBeforeItsCloseArrives_IsThereUnderItsNewNameOnly()
        {

            await using var sftp = Sftp("alice");

            // As an editor saves: a new file, renamed over the old one.
            var handle  = await Begin(sftp, "/photos/notes.tmp", "saved");
            await sftp.RenameReplacingAsync("/photos/notes.tmp", "/photos/notes.txt");
            await sftp.CloseAsync(handle);

            Assert.That(OnDisk("photos", "notes.txt"),                       Is.EqualTo("saved"));
            Assert.That(File.Exists(Path.Combine(root, "photos", "notes.tmp")), Is.False);

            // The old one's close is late, too, and must not win.
            var old     = await Begin(sftp, "/home/b", "old");
            var fresh   = await Begin(sftp, "/home/a", "new");
            Assert.That(await Refused(async () => await sftp.RenameAsync("/home/a", "/home/b")), Is.EqualTo(SftpStatusCode.Failure), "SFTP's rename does not replace");
            await sftp.RenameReplacingAsync("/home/a", "/home/b");
            Assert.That(await Refused(async () => await sftp.WriteAsync(old, 0, "x"u8.ToArray())), Is.EqualTo(SftpStatusCode.Failure));
            await sftp.CloseAsync(fresh);
            await sftp.CloseAsync(old);

            Assert.That(InHome("b"),    Is.EqualTo("new"));
            Assert.That(IsInHome("a"),  Is.False);

            // Opened, renamed, and only then written to.
            handle = await sftp.OpenAsync("/home/b", SftpOpenFlags.Read | SftpOpenFlags.Write);
            await sftp.RenameAsync("/home/b", "/home/c");
            await sftp.WriteAsync(handle, 3, "er"u8.ToArray());
            await sftp.CloseAsync(handle);

            Assert.That(InHome("c"),    Is.EqualTo("newer"));
            Assert.That(IsInHome("b"),  Is.False);

            // With its directory - and written on afterwards.
            await sftp.MakeDirectoryAsync("/home/dir");
            handle = await Begin(sftp, "/home/dir/f", "one");
            await sftp.RenameAsync("/home/dir", "/home/other");
            await sftp.WriteAsync(handle, 3, "two"u8.ToArray());
            Assert.That(await Content(sftp, "/home/other/f"), Is.EqualTo("onetwo"));
            await sftp.CloseAsync(handle);

            Assert.Multiple(() => {
                Assert.That(OnDisk("homes", "alice", "other", "f"),                              Is.EqualTo("onetwo"));
                Assert.That(Directory.Exists(Path.Combine(root, "homes", "alice", "dir")),       Is.False);
                Assert.That(sftp.OpenHandles,                                                    Is.EqualTo(0));
                Assert.That(Leftovers(),                                                         Is.Empty);
            });

        }

        [Test]
        public async Task AFileRemovedBeforeItsCloseArrives_StaysRemoved()
        {

            await using var sftp = Sftp("alice");

            await sftp.MakeDirectoryAsync("/home/dir");

            var created   = await Begin(sftp, "/home/dir/new.txt",  "new");
            var replaced  = await Begin(sftp, "/photos/notes.txt",  "new");

            Assert.That(await Refused(async () => await sftp.RemoveDirectoryAsync("/home/dir")), Is.EqualTo(SftpStatusCode.Failure), "not empty");

            await sftp.RemoveAsync("/home/dir/new.txt");
            await sftp.RemoveAsync("/photos/notes.txt");
            await sftp.RemoveDirectoryAsync("/home/dir");

            Assert.That(await Refused(async () => await sftp.StatAsync("/photos/notes.txt")), Is.EqualTo(SftpStatusCode.NoSuchFile));

            await sftp.CloseAsync(created);
            await sftp.CloseAsync(replaced);

            Assert.Multiple(() => {
                Assert.That(File.Exists(Path.Combine(root, "photos", "notes.txt")),  Is.False);
                Assert.That(sftp.OpenHandles,                                        Is.EqualTo(0));
                Assert.That(Leftovers(),                                             Is.Empty);
            });

        }

        [Test]
        public async Task ALock_HoldsForOneMoreWriter_AndTheRefusedCloseLosesNothingOfTheOther()
        {

            var alice = fileSystem.For(accounts.Find("alice")!);

            await using var sftp = Sftp("alice");

            var first   = await Begin(sftp, "/photos/notes.txt", "one");
            var second  = await sftp.OpenAsync("/photos/notes.txt", SftpOpenFlags.Write | SftpOpenFlags.Append);

            var held    = await alice.LockAsync(VirtualPath.Parse("/photos/notes.txt"), Exclusive: true, Infinite: false, Owner: null, Timeout: TimeSpan.FromMinutes(5));

            Assert.That(await Refused(async () => await sftp.OpenAsync("/photos/notes.txt", SftpOpenFlags.Write)), Is.EqualTo(SftpStatusCode.PermissionDenied));
            Assert.That(await Refused(async () => await sftp.CloseAsync(first)),                                   Is.EqualTo(SftpStatusCode.PermissionDenied));
            Assert.That(OnDisk("photos", "notes.txt"),                                                             Is.EqualTo("0123456789"));

            fileSystem.Locks.Remove(held.Lock.Token);

            await sftp.WriteAsync(second, 0, "two"u8.ToArray());
            await sftp.CloseAsync(second);

            Assert.That(OnDisk("photos", "notes.txt"), Is.EqualTo("onetwo"));

        }

        [Test]
        public async Task TimeAndSize_SetOnAClosedFile_AreDoneAtOnce_ThoughAnotherHandleIsOpen()
        {

            await using var sftp = Sftp("alice");

            var then    = new DateTimeOffset(2020, 2, 2, 12, 0, 0, TimeSpan.Zero);
            var first   = await Begin(sftp, "/home/f.txt", "0123456789");
            var second  = await sftp.OpenAsync("/home/f.txt", SftpOpenFlags.Read | SftpOpenFlags.Write);

            // As "put -p" sets it, before the close: kept for the close.
            await sftp.SetAttributesAsync("/home/f.txt", new SftpFileAttributes { ModifyTime = then });
            await sftp.CloseAsync(first);
            Assert.That(File.GetLastWriteTimeUtc(Path.Combine(root, "homes", "alice", "f.txt")), Is.EqualTo(then.UtcDateTime));

            await sftp.SetAttributesAsync("/home/f.txt", new SftpFileAttributes { Size = 4, ModifyTime = then.AddYears(1) });

            Assert.Multiple(async () => {
                Assert.That(InHome("f.txt"),                                                           Is.EqualTo("0123"));
                Assert.That(File.GetLastWriteTimeUtc(Path.Combine(root, "homes", "alice", "f.txt")),   Is.EqualTo(then.AddYears(1).UtcDateTime));
                Assert.That((await sftp.StatAsync("/home/f.txt")).ModifyTime,                          Is.EqualTo(then.AddYears(1)));
                Assert.That(Encoding.UTF8.GetString(await sftp.ReadAsync(second, 0, 100)),             Is.EqualTo("0123"));
            });

            await sftp.CloseAsync(second);
            Assert.That(File.GetLastWriteTimeUtc(Path.Combine(root, "homes", "alice", "f.txt")), Is.EqualTo(then.AddYears(1).UtcDateTime), "nothing was written since");

        }

        #endregion

        [Test]
        public async Task ALoginRemovedWhileWriting_WritesNothing()
        {

            await using var sftp = Sftp("alice");

            var handle = await sftp.OpenAsync("/photos/notes.txt", Upload);
            await sftp.WriteAsync(handle, 0, "gone"u8.ToArray());

            accounts.Remove("alice");

            Assert.That(await Refused(async () => await sftp.CloseAsync(handle)), Is.EqualTo(SftpStatusCode.PermissionDenied));
            Assert.That(OnDisk("photos", "notes.txt"), Is.EqualTo("0123456789"));
            Assert.That(await Refused(async () => await sftp.StatAsync("/photos")), Is.EqualTo(SftpStatusCode.PermissionDenied));

        }

    }

}
