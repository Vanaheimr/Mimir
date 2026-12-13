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

namespace org.GraphDefined.Vanaheimr.Mimir.Tests
{

    /// <summary>
    /// What a path may be: everything a protocol hands in passes through
    /// VirtualPath.TryParse, so what it lets through is what the storages see.
    /// </summary>
    [TestFixture]
    public class VirtualPathTests
    {

        [TestCase("/",                      "/")]
        [TestCase("",                       "/")]
        [TestCase("home",                   "/home")]
        [TestCase("/home/",                 "/home")]
        [TestCase("//shared///photos//",    "/shared/photos")]
        [TestCase("/a b/Ünïcödé.txt",       "/a b/Ünïcödé.txt")]
        [TestCase("/.gitignore",            "/.gitignore")]
        public void Parse_Normalises(String Text, String Expected)
        {
            Assert.That(VirtualPath.Parse(Text).ToString(), Is.EqualTo(Expected));
        }

        [TestCase("/..")]
        [TestCase("/home/../etc/passwd")]
        [TestCase("/home/./notes.txt")]
        [TestCase("/home\\..\\secret")]
        [TestCase("/C:")]
        [TestCase("/file.txt:stream")]
        [TestCase("/a*b")]
        [TestCase("/what?")]
        [TestCase("/<tag>")]
        [TestCase("/pipe|name")]
        [TestCase("/quote\"name")]
        [TestCase("/trailing.")]
        [TestCase("/trailing ")]
        [TestCase("/NUL")]
        [TestCase("/nul.txt")]
        [TestCase("/com1.log")]
        [TestCase("/LPT9")]
        [TestCase("/.mimir-0123.part")]
        [TestCase("/null\0byte")]
        [TestCase("/new\nline")]
        public void TryParse_Refuses(String Text)
        {

            Assert.That(VirtualPath.TryParse(Text, out _, out var problem), Is.False);
            Assert.That(problem, Is.Not.Null.And.Not.Empty);

            Assert.That(() => VirtualPath.Parse(Text),
                        Throws.TypeOf<VirtualFileSystemException>().
                               With.Property(nameof(VirtualFileSystemException.Error)).EqualTo(VirtualFileSystemError.InvalidPath));

        }

        [Test]
        public void TryParse_RefusesNamesThatAreTooLong()
        {

            Assert.That(VirtualPath.TryParse("/" + new String('x', 255), out _, out _), Is.True);
            Assert.That(VirtualPath.TryParse("/" + new String('x', 256), out _, out _), Is.False);

        }

        [TestCase("console")]
        [TestCase("nullable.txt")]
        [TestCase("com10")]
        [TestCase("auxiliary")]
        public void TryParse_AllowsNamesThatOnlyLookLikeDevices(String Name)
        {
            Assert.That(VirtualPath.TryParse("/" + Name, out _, out _), Is.True);
        }

        [Test]
        public void Properties_DescribeThePath()
        {

            var path = VirtualPath.Parse("/shared/photos/2026");

            Assert.That(path.Depth,                  Is.EqualTo(3));
            Assert.That(path.Name,                   Is.EqualTo("2026"));
            Assert.That(path.Parent.ToString(),      Is.EqualTo("/shared/photos"));
            Assert.That(path.Segments,               Is.EqualTo(new[] { "shared", "photos", "2026" }));

            Assert.That(VirtualPath.Root.IsRoot,     Is.True);
            Assert.That(VirtualPath.Root.Name,       Is.Empty);
            Assert.That(VirtualPath.Root.Parent,     Is.EqualTo(VirtualPath.Root));

        }

        [Test]
        public void StartsWith_ComparesWholeNames()
        {

            var shared = VirtualPath.Parse("/shared");

            Assert.That(VirtualPath.Parse("/shared").          StartsWith(shared),  Is.True);
            Assert.That(VirtualPath.Parse("/shared/a").        StartsWith(shared),  Is.True);
            Assert.That(VirtualPath.Parse("/sharedother").     StartsWith(shared),  Is.False);
            Assert.That(VirtualPath.Parse("/Shared").          StartsWith(shared),  Is.False);
            Assert.That(shared.StartsWith(VirtualPath.Root),                         Is.True);

        }

        [Test]
        public void RelativeTo_And_Append_AreInverse()
        {

            var full      = VirtualPath.Parse("/shared/photos/2026");
            var mount     = VirtualPath.Parse("/shared");
            var relative  = full.RelativeTo(mount);

            Assert.That(relative.ToString(),          Is.EqualTo("/photos/2026"));
            Assert.That(mount.Append(relative),       Is.EqualTo(full));
            Assert.That(full.RelativeTo(full).IsRoot, Is.True);

            Assert.That(() => full.RelativeTo(VirtualPath.Parse("/other")), Throws.ArgumentException);

        }

        [Test]
        public void Combine_RefusesWhatIsNoName()
        {

            Assert.That(VirtualPath.Root.Combine("home").ToString(), Is.EqualTo("/home"));

            Assert.That(() => VirtualPath.Root.Combine("a/b"), Throws.TypeOf<VirtualFileSystemException>());
            Assert.That(() => VirtualPath.Root.Combine(".."),  Throws.TypeOf<VirtualFileSystemException>());

        }

        [Test]
        public void Equality_IsOrdinal()
        {

            Assert.That(VirtualPath.Parse("/a/b"),  Is.EqualTo(VirtualPath.Parse("a//b/")));
            Assert.That(VirtualPath.Parse("/a/b"),  Is.Not.EqualTo(VirtualPath.Parse("/A/b")));
            var hash = VirtualPath.Parse("/a/b").GetHashCode();
            Assert.That(VirtualPath.Parse("a//b/").GetHashCode(), Is.EqualTo(hash));

            Assert.That(VirtualPath.Parse("/a") == VirtualPath.Parse("/a"), Is.True);
            Assert.That(VirtualPath.Parse("/a") != VirtualPath.Parse("/b"), Is.True);

        }

    }

}
