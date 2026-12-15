using NyaFsAncientFs;
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;
using FsDir = NyaFs.Filesystem.Universal.Items.Dir;
using FsFile = NyaFs.Filesystem.Universal.Items.File;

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

        [Fact]
        public void Os9Rbf_WriterRoundTrip()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("HELLO", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("HELLO FROM OS-9 WRITER\nSECOND LINE\n")));
            Fs.Fs.Root.Items.Add(new FsFile("RO", 0, 0, 0x124,
                Encoding.ASCII.GetBytes("read only\n")));
            Fs.Fs.Root.Items.Add(new FsFile("EMPTY", 0, 0, 0x1A4, Array.Empty<byte>()));

            var Data = new FsDir("DATA", 0, 0, 0x1ED);
            Data.Items.Add(new FsFile("BIN", 0, 0, 0x1A4, Pattern(3000)));
            Fs.Fs.Root.Items.Add(Data);

            var Deep = new FsDir("DEEP", 0, 0, 0x1ED);
            var A = new FsDir("A", 0, 0, 0x1ED);
            var B = new FsDir("B", 0, 0, 0x1ED);
            B.Items.Add(new FsFile("FILE", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("deep file\n")));
            A.Items.Add(B);
            Deep.Items.Add(A);
            Fs.Fs.Root.Items.Add(Deep);

            Fs.SetFilesystemOption("os9", "name", "NYAFS OS9");

            var Writer = new Os9RbfWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal(161280, Image.Length);
            Assert.Equal(630, (Image[0] << 16) | (Image[1] << 8) | Image[2]);
            Assert.Equal(18, Image[3]);
            Assert.Equal(0x02, Image[0x10]);
            Assert.Equal((byte)'N', Image[0x1F]);
            Assert.Equal((byte)((byte)'9' | 0x80), Image[0x27]);
            Assert.Equal(0xFF, Image[256 + 79]); // padding/nonexistent bitmap bits

            var Reader = new Os9RbfReader(Image, "written.os9");
            var Root = Reader.ReadDir("/");
            Assert.Equal(5, Root.Length);
            Assert.Contains(Root, E => (E.Path == "DATA") &&
                (E.NodeType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory));

            Assert.Equal("HELLO FROM OS-9 WRITER\nSECOND LINE\n",
                Encoding.ASCII.GetString(Reader.Read("/HELLO")));
            Assert.Equal(Pattern(3000), Reader.Read("/DATA/BIN"));
            Assert.Equal("deep file\n",
                Encoding.ASCII.GetString(Reader.Read("/DEEP/A/B/FILE")));
            Assert.Equal(10u, Root.First(E => E.Path == "RO").Size);
            Assert.Equal(0x124u, Root.First(E => E.Path == "RO").Mode);
            Assert.Equal(0, Reader.Read("/EMPTY").Length);
        }

        [Theory]
        [InlineData(184320, 40, 256)]
        [InlineData(368640, 80, 256)]
        [InlineData(322560, 35, 512)]
        public void Os9Rbf_WriterGeometries(int Size, int Tracks, int SectorSize)
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("ONE", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("first")));
            Fs.Fs.Root.Items.Add(new FsFile("TWO", 0, 0, 0x1A4, Pattern(1000)));
            Fs.FsSize = Size;
            Fs.SetFilesystemOption("os9", "tracks", Tracks.ToString());
            Fs.SetFilesystemOption("os9", "sector-size", SectorSize.ToString());

            var Writer = new Os9RbfWriter();
            Writer.WriteFs(Fs);
            Assert.Equal(Size, Writer.RawStream.Length);
            Assert.Equal(Tracks, (Writer.RawStream[0x44] << 8) | Writer.RawStream[0x45]);

            var Reader = new Os9RbfReader(Writer.RawStream, "written.os9");
            Assert.Equal(2, Reader.ReadDir("/").Length);
            Assert.Equal("first", Encoding.ASCII.GetString(Reader.Read("/ONE")));
            Assert.Equal(Pattern(1000), Reader.Read("/TWO"));
        }

        [Fact]
        public void Os9Rbf_WriterRebuildsFixture()
        {
            var Source = Fixture("os9-test.os9");
            if (Source == null)
                return;

            var Reader = new Os9RbfReader(Source, "os9-test.os9");
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.FsSize = Source.Length;
            ImportDirectory(Reader, Fs.Fs.Root, "/");

            var Writer = new Os9RbfWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            var Rebuilt = new Os9RbfReader(Writer.RawStream, "rebuilt.os9");
            Assert.Equal("HELLO FROM OS-9 RBF\nSECOND LINE\n",
                Encoding.ASCII.GetString(Rebuilt.Read("/HELLO")));
            Assert.Equal(Pattern(3000), Rebuilt.Read("/DATA/BIN"));
            Assert.Equal(0x124u, Rebuilt.ReadDir("/").First(E => E.Path == "RO").Mode);
            Assert.Equal("read only\n", Encoding.ASCII.GetString(Rebuilt.Read("/RO")));
        }

        private static void ImportDirectory(Os9RbfReader Reader, FsDir Target, string Path)
        {
            foreach (var Entry in Reader.ReadDir(Path))
            {
                if (Entry.NodeType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory)
                {
                    var Child = new FsDir(Entry.ShortName, Entry.User, Entry.Group, Entry.Mode);
                    Target.Items.Add(Child);
                    ImportDirectory(Reader, Child, "/" + Entry.Path);
                }
                else
                {
                    Target.Items.Add(new FsFile(Entry.ShortName, Entry.User, Entry.Group,
                        Entry.Mode, Reader.Read("/" + Entry.Path)));
                }
            }
        }
    }
}
