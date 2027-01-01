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
    /// What every storage promises, checked against each of them: the same
    /// answers for the same mistakes, so that what is tested against memory
    /// holds for the disk.
    /// </summary>
    public abstract class StorageContract
    {

        protected IStorage Storage = null!;

        protected abstract IStorage Create();

        [SetUp]
        public void SetUpStorage()
        {
            Storage = Create();
        }

        protected static VirtualPath P(String Text)
            => VirtualPath.Parse(Text);

        protected static MemoryStream Bytes(String Text)
            => new (Encoding.UTF8.GetBytes(Text));

        protected async Task<String> Read(String Path)
        {
            await using var stream = await Storage.OpenReadAsync(P(Path));
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return await reader.ReadToEndAsync();
        }

        protected static void ThrowsVfs(VirtualFileSystemError Expected, Func<Task> Action)
        {
            // NUnit 5 answers with a task; the tests that call this stay synchronous.
            var e = Assert.ThrowsAsync<VirtualFileSystemException>(Action).GetAwaiter().GetResult();
            Assert.That(e!.Error, Is.EqualTo(Expected), e.Message);
        }


        /// <summary>
        /// The ways one file takes the place of another.
        /// </summary>
        public enum Replacing { Write, Commit, Move }

        protected async Task Replace(String Path, Byte[] Content, Replacing How)
        {
            switch (How)
            {

                case Replacing.Write:
                    await Storage.WriteAsync(P(Path), new MemoryStream(Content), Overwrite: true);
                    break;

                case Replacing.Commit:
                    await using (var staged = await Storage.StageAsync(P(Path), KeepContent: false))
                    {
                        await staged.Content.WriteAsync(Content);
                        await staged.CommitAsync(Overwrite: true);
                    }
                    break;

                case Replacing.Move:
                    await Storage.WriteAsync(P(Path + ".new"), new MemoryStream(Content), Overwrite: false);
                    await Storage.MoveAsync (P(Path + ".new"), P(Path), Overwrite: true);
                    break;

            }
        }

        [Test]
        public async Task AFileBeingRead_CanBeReplaced_AndItsReaderGoesOnWithWhatItWas([Values] Replacing How)
        {

            var before = new Byte[500_000];
            var after  = new Byte[300_000];
            new Random(1).NextBytes(before);
            new Random(2).NextBytes(after);

            await Storage.WriteAsync(P("/film.bin"), new MemoryStream(before), Overwrite: false);

            await using var first   = await Storage.OpenReadAsync(P("/film.bin"));
            await using var second  = await Storage.OpenReadAsync(P("/film.bin"));
            var             begun   = new Byte[1000];
            await first.ReadExactlyAsync(begun);

            await Replace("/film.bin", after, How);
            await Replace("/film.bin", after, How);

            var rest = new MemoryStream();
            await first.CopyToAsync(rest);

            Assert.Multiple(async () => {
                Assert.That(begun.Concat(rest.ToArray()).SequenceEqual(before),  Is.True, "the reader goes on with what it was");
                Assert.That(second.Length,                                       Is.EqualTo(before.Length));
                Assert.That((await Storage.StatAsync(P("/film.bin")))!.Length,   Is.EqualTo(after.Length));
            });

            await using var anew = await Storage.OpenReadAsync(P("/film.bin"));
            var now = new MemoryStream();
            await anew.CopyToAsync(now);
            Assert.That(now.ToArray().SequenceEqual(after), Is.True);

            Assert.That((await Storage.ListAsync(VirtualPath.Root)).Select(entry => entry.Name), Is.EqualTo(new[] { "film.bin" }));

        }

        [Test]
        public async Task Write_Then_Read_RoundTrips()
        {

            var entry = await Storage.WriteAsync(P("/notes.txt"), Bytes("hello"), Overwrite: false);

            Assert.That(entry.Name,         Is.EqualTo("notes.txt"));
            Assert.That(entry.IsDirectory,  Is.False);
            Assert.That(entry.Length,       Is.EqualTo(5));
            Assert.That(await Read("/notes.txt"), Is.EqualTo("hello"));

        }

        [Test]
        public async Task Write_DoesNotOverwrite_UnlessAsked()
        {

            await Storage.WriteAsync(P("/a.txt"), Bytes("one"), Overwrite: false);

            ThrowsVfs(VirtualFileSystemError.AlreadyExists, async () => await Storage.WriteAsync(P("/a.txt"), Bytes("two"), Overwrite: false));
            Assert.That(await Read("/a.txt"), Is.EqualTo("one"));

            await Storage.WriteAsync(P("/a.txt"), Bytes("three"), Overwrite: true);
            Assert.That(await Read("/a.txt"), Is.EqualTo("three"));

        }

        [Test]
        public void Write_NeedsTheParentDirectory()
        {
            ThrowsVfs(VirtualFileSystemError.ParentMissing, async () => await Storage.WriteAsync(P("/missing/a.txt"), Bytes("x"), Overwrite: false));
        }

        [Test]
        public async Task Write_DoesNotReplaceADirectory()
        {

            await Storage.CreateDirectoryAsync(P("/dir"));

            ThrowsVfs(VirtualFileSystemError.IsADirectory, async () => await Storage.WriteAsync(P("/dir"), Bytes("x"), Overwrite: true));

        }

        [Test]
        public async Task Write_IntoAFile_IsNotADirectory()
        {

            await Storage.WriteAsync(P("/file"), Bytes("x"), Overwrite: false);

            ThrowsVfs(VirtualFileSystemError.NotADirectory, async () => await Storage.WriteAsync(P("/file/inner"), Bytes("x"), Overwrite: false));

        }

        [Test]
        public async Task Write_ThatFails_LeavesTheOldFile()
        {

            await Storage.WriteAsync(P("/keep.txt"), Bytes("old"), Overwrite: false);

            await Assert.ThrowsAsync<IOException>(async () => await Storage.WriteAsync(P("/keep.txt"), new BrokenStream(), Overwrite: true));

            Assert.That(await Read("/keep.txt"), Is.EqualTo("old"));
            Assert.That((await Storage.ListAsync(VirtualPath.Root)).Select(entry => entry.Name), Is.EqualTo(new[] { "keep.txt" }));

        }

        [Test]
        public async Task List_ShowsFilesAndDirectories()
        {

            await Storage.CreateDirectoryAsync(P("/photos"));
            await Storage.WriteAsync(P("/photos/a.jpg"), Bytes("aaa"), Overwrite: false);
            await Storage.WriteAsync(P("/readme.md"),    Bytes("#"),   Overwrite: false);

            var root = (await Storage.ListAsync(VirtualPath.Root)).OrderBy(entry => entry.Name).ToArray();

            Assert.That(root.Select(entry => entry.Name),         Is.EqualTo(new[] { "photos", "readme.md" }));
            Assert.That(root.Select(entry => entry.IsDirectory),  Is.EqualTo(new[] { true, false }));

            var photos = await Storage.ListAsync(P("/photos"));

            Assert.That(photos.Single().Length, Is.EqualTo(3));

        }

        [Test]
        public async Task List_OfAFile_OrOfNothing_Fails()
        {

            await Storage.WriteAsync(P("/file"), Bytes("x"), Overwrite: false);

            ThrowsVfs(VirtualFileSystemError.NotADirectory, async () => await Storage.ListAsync(P("/file")));
            ThrowsVfs(VirtualFileSystemError.NotFound,      async () => await Storage.ListAsync(P("/nothing")));

        }

        [Test]
        public async Task Stat_SaysWhatIsThere()
        {

            await Storage.CreateDirectoryAsync(P("/dir"));

            Assert.That((await Storage.StatAsync(P("/dir")))!.IsDirectory, Is.True);
            Assert.That( await Storage.StatAsync(P("/nothing")),           Is.Null);
            Assert.That((await Storage.StatAsync(VirtualPath.Root))!.IsDirectory, Is.True);

        }

        [Test]
        public async Task OpenRead_OfADirectory_OrOfNothing_Fails()
        {

            await Storage.CreateDirectoryAsync(P("/dir"));

            ThrowsVfs(VirtualFileSystemError.IsADirectory, async () => await Storage.OpenReadAsync(P("/dir")));
            ThrowsVfs(VirtualFileSystemError.NotFound,     async () => await Storage.OpenReadAsync(P("/nothing")));

        }

        [Test]
        public async Task CreateDirectory_Twice_Fails()
        {

            await Storage.CreateDirectoryAsync(P("/dir"));

            ThrowsVfs(VirtualFileSystemError.AlreadyExists, async () => await Storage.CreateDirectoryAsync(P("/dir")));
            ThrowsVfs(VirtualFileSystemError.AlreadyExists, async () => await Storage.CreateDirectoryAsync(VirtualPath.Root));
            ThrowsVfs(VirtualFileSystemError.ParentMissing, async () => await Storage.CreateDirectoryAsync(P("/a/b")));

        }

        [Test]
        public async Task Delete_RemovesFiles_AndDirectoriesOnlyWhenAskedTo()
        {

            await Storage.CreateDirectoryAsync(P("/dir"));
            await Storage.WriteAsync(P("/dir/a.txt"), Bytes("x"), Overwrite: false);

            ThrowsVfs(VirtualFileSystemError.NotEmpty, async () => await Storage.DeleteAsync(P("/dir"), Recursive: false));

            await Storage.DeleteAsync(P("/dir/a.txt"), Recursive: false);
            await Storage.DeleteAsync(P("/dir"),       Recursive: false);

            Assert.That(await Storage.StatAsync(P("/dir")), Is.Null);

            await Storage.CreateDirectoryAsync(P("/tree"));
            await Storage.CreateDirectoryAsync(P("/tree/branch"));
            await Storage.WriteAsync(P("/tree/branch/leaf"), Bytes("x"), Overwrite: false);

            await Storage.DeleteAsync(P("/tree"), Recursive: true);

            Assert.That(await Storage.StatAsync(P("/tree")), Is.Null);

        }

        [Test]
        public void Delete_OfNothing_OrOfTheRoot_Fails()
        {
            ThrowsVfs(VirtualFileSystemError.NotFound,     async () => await Storage.DeleteAsync(P("/nothing"), Recursive: true));
            ThrowsVfs(VirtualFileSystemError.AccessDenied, async () => await Storage.DeleteAsync(VirtualPath.Root, Recursive: true));
        }

        [Test]
        public async Task Move_RenamesFilesAndDirectories()
        {

            await Storage.CreateDirectoryAsync(P("/old"));
            await Storage.WriteAsync(P("/old/a.txt"), Bytes("a"), Overwrite: false);

            await Storage.MoveAsync(P("/old"), P("/new"), Overwrite: false);

            Assert.That(await Storage.StatAsync(P("/old")), Is.Null);
            Assert.That(await Read("/new/a.txt"), Is.EqualTo("a"));

            await Storage.MoveAsync(P("/new/a.txt"), P("/b.txt"), Overwrite: false);

            Assert.That(await Read("/b.txt"), Is.EqualTo("a"));

        }

        [Test]
        public async Task Move_ReplacesOnlyFiles_AndOnlyWhenAsked()
        {

            await Storage.WriteAsync(P("/a"), Bytes("a"), Overwrite: false);
            await Storage.WriteAsync(P("/b"), Bytes("b"), Overwrite: false);
            await Storage.CreateDirectoryAsync(P("/dir"));

            ThrowsVfs(VirtualFileSystemError.AlreadyExists, async () => await Storage.MoveAsync(P("/a"), P("/b"),   Overwrite: false));
            ThrowsVfs(VirtualFileSystemError.AlreadyExists, async () => await Storage.MoveAsync(P("/a"), P("/dir"), Overwrite: true));
            ThrowsVfs(VirtualFileSystemError.AlreadyExists, async () => await Storage.MoveAsync(P("/dir"), P("/b"), Overwrite: true));

            await Storage.MoveAsync(P("/a"), P("/b"), Overwrite: true);

            Assert.That(await Read("/b"), Is.EqualTo("a"));
            Assert.That(await Storage.StatAsync(P("/a")), Is.Null);

        }

        [Test]
        public async Task Move_IntoItself_Fails()
        {

            await Storage.CreateDirectoryAsync(P("/dir"));

            ThrowsVfs(VirtualFileSystemError.InvalidPath,   async () => await Storage.MoveAsync(P("/dir"), P("/dir/inner"), Overwrite: false));
            ThrowsVfs(VirtualFileSystemError.NotFound,      async () => await Storage.MoveAsync(P("/nothing"), P("/x"), Overwrite: false));
            ThrowsVfs(VirtualFileSystemError.ParentMissing, async () => await Storage.MoveAsync(P("/dir"), P("/missing/x"), Overwrite: false));

        }


        /// <summary>
        /// A stream that breaks after the first few bytes - an upload that was cut off.
        /// </summary>
        private sealed class BrokenStream : Stream
        {

            private Int32 reads;

            public override Boolean CanRead   => true;
            public override Boolean CanSeek   => false;
            public override Boolean CanWrite  => false;
            public override Int64   Length    => throw new NotSupportedException();
            public override Int64   Position  { get => 0; set => throw new NotSupportedException(); }

            public override Int32 Read(Byte[] Buffer, Int32 Offset, Int32 Count)
            {

                if (reads++ > 0)
                    throw new IOException("The connection was cut off.");

                Buffer[Offset] = (Byte) 'n';
                return 1;

            }

            public override void Flush() { }
            public override Int64 Seek(Int64 Offset, SeekOrigin Origin) => throw new NotSupportedException();
            public override void SetLength(Int64 Value) => throw new NotSupportedException();
            public override void Write(Byte[] Buffer, Int32 Offset, Int32 Count) => throw new NotSupportedException();

        }

    }


    [TestFixture]
    public class MemoryStorageTests : StorageContract
    {

        protected override IStorage Create()
            => new MemoryStorage();

        [Test]
        public void Unavailable_SaysSo()
        {

            ((MemoryStorage) Storage).IsAvailable = false;

            ThrowsVfs(VirtualFileSystemError.Unavailable, async () => await Storage.ListAsync(VirtualPath.Root));

        }

    }


    [TestFixture]
    public class LocalStorageTests : StorageContract
    {

        private String root = null!;

        protected override IStorage Create()
        {
            root = Path.Combine(Path.GetTempPath(), "mimir-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            return new LocalStorage(root);
        }

        [TearDown]
        public void RemoveRoot()
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }


        [Test]
        public void MissingRoot_IsUnavailable_AndIsNotMade()
        {

            var gone = Path.Combine(root, "not-mounted");
            var storage = new LocalStorage(gone);

            Assert.That(storage.IsAvailable, Is.False);
            ThrowsVfs(VirtualFileSystemError.Unavailable, async () => await storage.ListAsync(VirtualPath.Root));
            ThrowsVfs(VirtualFileSystemError.Unavailable, async () => await storage.WriteAsync(P("/a"), Bytes("x"), Overwrite: false));

            Assert.That(Directory.Exists(gone), Is.False);

        }

        [Test]
        public async Task MissingRoot_IsMade_WhereItIsToBe()
        {

            var home    = Path.Combine(root, "homes", "alice");
            var storage = new LocalStorage(home, CreateRoot: true);

            Assert.That(await storage.ListAsync(VirtualPath.Root), Is.Empty);
            Assert.That(Directory.Exists(home), Is.True);

        }

        [Test]
        public async Task Write_LeavesNoTemporaryFiles()
        {

            await Storage.WriteAsync(P("/a.bin"), new MemoryStream(new Byte[200_000]), Overwrite: false);

            Assert.That(Directory.GetFiles(root).Select(Path.GetFileName), Is.EqualTo(new[] { "a.bin" }));

        }

        [Test]
        public async Task AFileBeingRead_CanBeReplaced_WithALongPath([Values] Replacing How)
        {

            var folder = "";

            for (var i = 0; i < 4; i++)
            {
                folder += "/" + new String((Char) ('a' + i), 80);
                await Storage.CreateDirectoryAsync(P(folder));
            }

            var file = $"{folder}/\u00e4\u4e2d.txt";

            await Storage.WriteAsync(P(file), Bytes("old"), Overwrite: false);

            await using (await Storage.OpenReadAsync(P(file)))
                await Replace(file, "new"u8.ToArray(), How);

            Assert.That(await Read(file), Is.EqualTo("new"));

        }

        [Test]
        [Platform("Win")]
        public async Task WhatWindowsProtects_IsNotReplaced([Values] Replacing How)
        {

            var file = Path.Combine(root, "a.txt");

            await Storage.WriteAsync(P("/a.txt"), Bytes("old"), Overwrite: false);

            File.SetAttributes(file, FileAttributes.ReadOnly);
            await using (await Storage.OpenReadAsync(P("/a.txt")))
                ThrowsVfs(VirtualFileSystemError.AccessDenied, () => Replace("/a.txt", "new"u8.ToArray(), How));
            File.SetAttributes(file, FileAttributes.Normal);

            File.Delete(file + ".new");

            // Another program that lets nobody replace what it has open.
            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.That(async () => await Replace("/a.txt", "new"u8.ToArray(), How), Throws.Exception);

            Assert.That(await Read("/a.txt"), Is.EqualTo("old"));
            Assert.That(Directory.GetFiles(root, "*.part"), Is.Empty);

        }

        [Test]
        public void List_HidesWhatNoPathCouldName()
        {

            File.WriteAllText(Path.Combine(root, "fine.txt"), "x");
            File.WriteAllText(Path.Combine(root, $"{VirtualPath.ReservedPrefix}leftover.part"), "x");

            var names = Storage.ListAsync(VirtualPath.Root).AsTask().Result.Select(entry => entry.Name);

            Assert.That(names, Is.EqualTo(new[] { "fine.txt" }));

        }

        [Test]
        public async Task WhatACrashLeftOfAnUpload_IsRemoved_AndKeepsNoFolder()
        {

            await Storage.CreateDirectoryAsync(P("/folder"));
            await Storage.CreateDirectoryAsync(P("/other"));

            String Leftover(String Folder, DateTime Written)
            {
                var file = Path.Combine(root, Folder, $"{VirtualPath.ReservedPrefix}{Guid.NewGuid():N}.part");
                File.WriteAllText(file, "half of it");
                File.SetLastWriteTimeUtc(file, Written);
                return file;
            }

            // Of a server killed a moment ago, of one long gone - and one being written right now.
            var old      = Leftover("folder", DateTime.UtcNow.AddSeconds(-4));
            var listed   = Leftover("other",  DateTime.UtcNow.AddDays(-1));
            var current  = Leftover("other",  DateTime.UtcNow);

            await Storage.DeleteAsync(P("/folder"), Recursive: false);

            Assert.That(File.Exists(old), Is.False);

            Assert.That(await Storage.ListAsync(P("/other")), Is.Empty);
            Assert.That(File.Exists(listed),   Is.False);
            Assert.That(File.Exists(current),  Is.True, "somebody writes it");

            ThrowsVfs(VirtualFileSystemError.NotEmpty, async () => await Storage.DeleteAsync(P("/other"), Recursive: false));

            // An upload of this server that nothing arrived for since is none.
            await Storage.CreateDirectoryAsync(P("/mine"));
            await using var staged = await Storage.StageAsync(P("/mine/file.txt"), KeepContent: false);

            var mine     = Directory.GetFiles(Path.Combine(root, "mine")).Single();
            File.SetLastWriteTimeUtc(mine, DateTime.UtcNow.AddHours(-1));

            Assert.That(await Storage.ListAsync(P("/mine")), Is.Empty);
            Assert.That(File.Exists(mine), Is.True);

        }

        [Test]
        public async Task Links_AreNeitherListedNorFollowed()
        {

            var outside = Path.Combine(Path.GetTempPath(), "mimir-tests", $"outside-{Guid.NewGuid():N}");
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "secret.txt"), "secret");

            try
            {

                try
                {
                    Directory.CreateSymbolicLink(Path.Combine(root, "escape"), outside);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Assert.Ignore($"Symbolic links cannot be made here: {e.Message}");
                }

                Assert.That((await Storage.ListAsync(VirtualPath.Root)).Select(entry => entry.Name), Is.Empty);

                ThrowsVfs(VirtualFileSystemError.NotFound, async () => await Storage.ListAsync    (P("/escape")));
                ThrowsVfs(VirtualFileSystemError.NotFound, async () => await Storage.OpenReadAsync(P("/escape/secret.txt")));
                ThrowsVfs(VirtualFileSystemError.NotFound, async () => await Storage.WriteAsync   (P("/escape/planted.txt"), Bytes("x"), Overwrite: false));

                Assert.That(File.Exists(Path.Combine(outside, "planted.txt")), Is.False);

            }
            finally
            {
                Directory.Delete(outside, recursive: true);
            }

        }

    }

}
