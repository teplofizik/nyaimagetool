using NyaFsAncientFs;
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class Os9RbfTests
    {
        private static byte[] Fixture(string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "os9", Name);
            return File.Exists(Path) ? File.ReadAllBytes(Path) : null;
        }

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 7) & 0xFF)).ToArray();

        [Fact]
        public void Os9Rbf_ReadsFixture()
        {
            var Data = Fixture("os9-test.os9");
            if (Data == null)
                return;

            Assert.True(Os9RbfReader.IsOs9Rbf(Data, "os9-test.os9"));
            var Reader = new Os9RbfReader(Data, "os9-test.os9");

            var Root = Reader.ReadDir("/");
            Assert.Equal(3, Root.Length);
            Assert.Contains(Root, E => E.Path == "DATA" && E.NodeType ==
                NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory);

            Assert.Equal("HELLO FROM OS-9 RBF\nSECOND LINE\n",
                Encoding.ASCII.GetString(Reader.Read("/HELLO")));
            Assert.Equal(Pattern(3000), Reader.Read("/DATA/BIN"));

            var ReadOnly = Root.First(E => E.Path == "RO");
            Assert.Equal(0x124u, ReadOnly.Mode);
            Assert.Equal("read only\n", Encoding.ASCII.GetString(Reader.Read("/RO")));
        }

        [Fact]
        public void Os9Rbf_ReadsRealSystemDiskWhenCorpusIsPresent()
        {
            var Images = Environment.GetEnvironmentVariable("NYAIMAGETOOL_IMAGES");
            if (string.IsNullOrEmpty(Images))
                return;

            var Path = System.IO.Path.Combine(Images, "public", "ancient", "os9-l1v201b.dsk");
            if (!File.Exists(Path))
                return;

            var Reader = new Os9RbfReader(File.ReadAllBytes(Path), Path);
            Assert.Equal(2, Reader.ReadDir("/").Length);
            Assert.Equal(85, Reader.ReadDir("/MODULES").Length);
            Assert.Equal(5, Reader.ReadDir("/DEFS").Length);

            var Ioman = Reader.Read("/MODULES/ioman");
            Assert.Equal(1802, Ioman.Length);
            Assert.Equal("af750aba24471b79d27bbac0077de5739477b22f902fb677c77289cb2c6a0aba",
                Convert.ToHexString(SHA256.HashData(Ioman)).ToLowerInvariant());
            Assert.Equal(3503, Reader.Read("/MODULES/rbf.mn").Length);
            Assert.Equal(27699, Reader.Read("/DEFS/OS9Defs").Length);
        }

        [Fact]
        public void Os9Rbf_PluginDetectsAndLoads()
        {
            var Data = Fixture("os9-test.os9");
            if (Data == null)
                return;

            var Plugin = new Os9RbfFilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new NyaFs.ImageFormat.ImageData(Data)));

            var Reader = Plugin.GetFilesystemReader(Data);
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Reader.ReadToFs(Fs);

            var Hello = Fs.Fs.Root.Items.First(I => I.ShortFilename == "HELLO");
            Assert.Equal((uint)32, (uint)Hello.Size);
        }
    }
}
