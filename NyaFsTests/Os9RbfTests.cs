using NyaFsAncientFs;
using System;
using System.IO;
using System.IO.Compression;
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

        private static byte[] GzFixture(string Name)
        {
            var Gz = Fixture(Name);
            if (Gz == null)
                return null;
            using var Stream = new MemoryStream(Gz);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 7) & 0xFF)).ToArray();

        private static byte[] BigPattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 37 + 11) & 0xFF)).ToArray();

        private static void WriteBe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 24);
            Data[Offset + 1] = (byte)(Value >> 16);
            Data[Offset + 2] = (byte)(Value >> 8);
            Data[Offset + 3] = (byte)Value;
        }

        private static byte[] WithBootSector(byte[] Image)
        {
            byte[] Result = new byte[512 + Image.Length];
            Buffer.BlockCopy(Image, 0, Result, 512, Image.Length);
            return Result;
        }

        private static byte[] WithMbr(byte[] Image, uint StartLba, byte Type = 0x09)
        {
            int Head = checked((int)StartLba * 512);
            byte[] Result = new byte[Head + 512 + Image.Length];
            Result[0x1BE] = 0x80;
            Result[0x1BE + 4] = Type;
            Result[0x1BE + 8] = (byte)StartLba;
            Result[0x1BE + 9] = (byte)(StartLba >> 8);
            Result[0x1BE + 10] = (byte)(StartLba >> 16);
            Result[0x1BE + 11] = (byte)(StartLba >> 24);
            uint Sectors = (uint)(1 + Image.Length / 512);
            Result[0x1BE + 12] = (byte)Sectors;
            Result[0x1BE + 13] = (byte)(Sectors >> 8);
            Result[0x1BE + 14] = (byte)(Sectors >> 16);
            Result[0x1BE + 15] = (byte)(Sectors >> 24);
            Result[510] = 0x55;
            Result[511] = 0xAA;
            // Head is the partition start; one reserved/boot sector, then the volume.
            Buffer.BlockCopy(Image, 0, Result, Head + 512, Image.Length);
            return Result;
        }

        private static byte[] ToHalfSectors(byte[] Image)
        {
            byte[] Result = new byte[Image.Length * 2];
            for (int I = 0; I < Image.Length; I += 256)
                Buffer.BlockCopy(Image, I, Result, I * 2, 256);
            return Result;
        }

        private static byte[] MinimalOs9000(int Blocks, bool Little, string Name = "Vol9K")
        {
            byte[] Id = new byte[512];
            Id[0] = 0xAD; Id[1] = 0xB0; Id[2] = 0xB0; Id[3] = 0xAD;
            Action<int, uint> Put32 = (Off, Value) =>
            {
                if (Little)
                {
                    Id[Off] = (byte)Value; Id[Off + 1] = (byte)(Value >> 8);
                    Id[Off + 2] = (byte)(Value >> 16); Id[Off + 3] = (byte)(Value >> 24);
                }
                else
                {
                    Id[Off] = (byte)(Value >> 24); Id[Off + 1] = (byte)(Value >> 16);
                    Id[Off + 2] = (byte)(Value >> 8); Id[Off + 3] = (byte)Value;
                }
            };
            Action<int, int> Put16 = (Off, Value) =>
            {
                if (Little) { Id[Off] = (byte)Value; Id[Off + 1] = (byte)(Value >> 8); }
                else { Id[Off] = (byte)(Value >> 8); Id[Off + 1] = (byte)Value; }
            };
            Put32(8, (uint)Blocks);
            Put16(20, 512);
            Put32(28, 1);
            Put32(40, 2);
            byte[] NameBytes = Encoding.ASCII.GetBytes(Name);
            Buffer.BlockCopy(NameBytes, 0, Id, 56, NameBytes.Length);
            Id[88] = (byte)(Little ? 'L' : 'B');
            byte[] Result = new byte[Blocks * 512];
            Buffer.BlockCopy(Id, 0, Result, 0, 512);
            return Result;
        }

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
        public void Os9Rbf_ReadsOs968k512Fixture()
        {
            byte[] Data = GzFixture("os9-68k-512.img.gz");
            if (Data == null)
                return;

            Assert.True(Os9RbfReader.IsOs9Rbf(Data, "os9-68k-512.img"));
            var Reader = new Os9RbfReader(Data, "os9-68k-512.img");
            Assert.Equal(Os9RbfFormat.Os9_68k, Reader.Format);
            Assert.Equal("OS9 68K", Reader.VolumeName);
            Assert.Equal(512, Reader.SectorSize);
            Assert.Equal(2048, Reader.TotalBlocks);
            Assert.Equal(0L, Reader.BaseOffset);
            Assert.False(Reader.HalfSectors);
            Assert.False(Reader.HasBootSector);

            var Root = Reader.ReadDir("/");
            Assert.Equal(5, Root.Length);
            Assert.Contains(Root, E => E.Path == "HELLO.txt" && E.Size == 34);
            Assert.Contains(Root, E => E.Path == "SUBDIR" &&
                E.NodeType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory);
            Assert.Equal("Hello from OS-9/68k!\nSecond line.\n",
                Encoding.ASCII.GetString(Reader.Read("/HELLO.txt")));
            Assert.Equal("nested 68k\n", Encoding.ASCII.GetString(Reader.Read("/SUBDIR/NESTED.txt")));
            Assert.Equal(BigPattern(70000), Reader.Read("/BIG.bin"));
            Assert.Empty(Reader.Read("/EMPTY.bin"));
            Assert.Equal("long filename 68k\n",
                Encoding.ASCII.GetString(Reader.Read("/ABCDEFGHIJKLMNOPQRSTUV12.bin")));

            var Plugin = new Os9RbfFilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new NyaFs.ImageFormat.ImageData(Data)));
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Plugin.GetFilesystemReader(Data).ReadToFs(Fs);
            Assert.True(Fs.ReadComplete);
            Assert.Equal(5, Fs.Fs.Root.Items.Count);
            Assert.Equal(BigPattern(70000),
                ((FsFile)Fs.Fs.Root.Items.First(I => I.ShortFilename == "BIG.bin")).Content);
        }

        [Theory]
        [InlineData("os9k-le-512.img.gz", Os9RbfFormat.Os9000LittleEndian, "OS9K LE", 512, 1024, 5)]
        [InlineData("os9k-be-1024.img.gz", Os9RbfFormat.Os9000BigEndian, "OS9K BE", 1024, 1024, 4)]
        public void Os9Rbf_ReadsOs9000Fixture(string File, Os9RbfFormat Format, string Name,
            int BlockSize, int TotalBlocks, int RootCount)
        {
            byte[] Data = GzFixture(File);
            if (Data == null)
                return;

            Assert.True(Os9RbfReader.IsOs9Rbf(Data, File));
            var Reader = new Os9RbfReader(Data, File);
            Assert.Equal(Format, Reader.Format);
            Assert.Equal(Name, Reader.VolumeName);
            Assert.Equal(BlockSize, Reader.SectorSize);
            Assert.Equal(TotalBlocks, Reader.TotalBlocks);
            Assert.Equal(0L, Reader.BaseOffset);
            Assert.False(Reader.HalfSectors);

            var Root = Reader.ReadDir("/");
            Assert.Equal(RootCount, Root.Length);
            Assert.Contains(Root, E => E.Path == "HELLO.txt" && E.Size == 34);
            var Hello = Root.First(E => E.Path == "HELLO.txt");
            Assert.Equal(0x1B6u, Hello.Mode);
            Assert.Equal("Hello from OS-9/68k!\nSecond line.\n",
                Encoding.ASCII.GetString(Reader.Read("/HELLO.txt")));
            Assert.Equal("nested 68k\n", Encoding.ASCII.GetString(Reader.Read("/SUBDIR/NESTED.txt")));
            Assert.Equal(BigPattern(70000), Reader.Read("/BIG.bin"));
            Assert.Empty(Reader.Read("/EMPTY.bin"));
            if (RootCount == 5)
                Assert.Equal("long filename 68k\n",
                    Encoding.ASCII.GetString(Reader.Read("/LONG_FILENAME_OS9000_0123456789.txt")));

            var Plugin = new Os9RbfFilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new NyaFs.ImageFormat.ImageData(Data)));
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Plugin.GetFilesystemReader(Data).ReadToFs(Fs);
            Assert.True(Fs.ReadComplete);
            Assert.Equal(BigPattern(70000),
                ((FsFile)Fs.Fs.Root.Items.First(I => I.ShortFilename == "BIG.bin")).Content);
        }

        [Fact]
        public void Os9Rbf_DetectsHalfSectorLayout()
        {
            byte[] Source = (byte[])Fixture("os9-test.os9").Clone();
            // ToolShed records DD_LSNSIZE=256; real CoCo 6809 disks usually
            // leave it zero, which is the layout that may be half-sector.
            Source[0x68] = 0;
            Source[0x69] = 0;
            byte[] Half = ToHalfSectors(Source);
            Assert.True(Os9RbfReader.IsOs9Rbf(Half, "half.dsk"));
            var Reader = new Os9RbfReader(Half, "half.dsk");
            Assert.Equal(Os9RbfFormat.Os9_6809, Reader.Format);
            Assert.True(Reader.HalfSectors);
            Assert.Equal(256, Reader.SectorSize);
            Assert.Equal(630, Reader.TotalBlocks);
            Assert.Equal(3, Reader.ReadDir("/").Length);
            Assert.Equal("HELLO FROM OS-9 RBF\nSECOND LINE\n",
                Encoding.ASCII.GetString(Reader.Read("/HELLO")));
            Assert.Equal(Pattern(3000), Reader.Read("/DATA/BIN"));
            Assert.Equal("read only\n", Encoding.ASCII.GetString(Reader.Read("/RO")));
        }

        [Fact]
        public void Os9Rbf_DetectsOs9000AfterBootSectorAndInMbrPartition()
        {
            byte[] MinimalLe = MinimalOs9000(64, true);
            byte[] MinimalBe = MinimalOs9000(64, false);
            Assert.True(Os9RbfReader.IsOs9Rbf(MinimalLe, "id.img"));
            Assert.True(Os9RbfReader.IsOs9Rbf(MinimalBe, "id.img"));
            Assert.True(Os9RbfReader.IsOs9Rbf(WithBootSector(MinimalLe), "boot.img"));
            Assert.True(Os9RbfReader.IsOs9Rbf(WithMbr(MinimalLe, 63), "mbr.img"));
            Assert.False(Os9RbfReader.IsOs9Rbf(WithMbr(MinimalLe, 63, 0x76), "rdb.img"));

            byte[] Data = GzFixture("os9k-le-512.img.gz");
            if (Data == null)
                return;

            byte[] Boot = WithBootSector(Data);
            var BootReader = new Os9RbfReader(Boot, "os9k-boot.img");
            Assert.True(BootReader.HasBootSector);
            Assert.Equal(512L, BootReader.BaseOffset);
            Assert.Equal("Hello from OS-9/68k!\nSecond line.\n",
                Encoding.ASCII.GetString(BootReader.Read("/HELLO.txt")));

            byte[] Mbr = WithMbr(Data, 64);
            var MbrReader = new Os9RbfReader(Mbr, "os9k-mbr.img");
            Assert.True(MbrReader.HasBootSector);
            Assert.Equal(0, MbrReader.MbrIndex);
            Assert.Equal(65L * 512L, MbrReader.BaseOffset);
            Assert.Equal("Hello from OS-9/68k!\nSecond line.\n",
                Encoding.ASCII.GetString(MbrReader.Read("/HELLO.txt")));
            Assert.Equal(BigPattern(70000), MbrReader.Read("/BIG.bin"));
        }

        [Fact]
        public void Os9Rbf_RejectsInvalidImages()
        {
            Assert.False(Os9RbfReader.IsOs9Rbf(new byte[32768], "blank.img"));
            Assert.False(Os9RbfReader.IsOs9Rbf(null, "null.img"));
            byte[] Minimal = MinimalOs9000(32, true);
            Assert.True(Os9RbfReader.IsOs9Rbf(Minimal, "id.img"));
            byte[] Short = Minimal.AsSpan(0, 16 * 512).ToArray();
            Assert.False(Os9RbfReader.IsOs9Rbf(Short, "short.img"));
            byte[] BadSync = MinimalOs9000(64, true);
            BadSync[0] = 0;
            Assert.False(Os9RbfReader.IsOs9Rbf(BadSync, "bad.img"));
            Assert.Throws<InvalidOperationException>(() => new Os9RbfReader(new byte[32768]));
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
