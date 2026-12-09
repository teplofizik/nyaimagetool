using NyaFs.Filesystem.Minix;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;
using FChar = NyaFs.Filesystem.Universal.Items.Char;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using FLink = NyaFs.Filesystem.Universal.Items.SymLink;

namespace NyaFsTests
{
    public class MinixTests
    {
        private static byte[] ReadFixture(string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", Name);
            if (!File.Exists(Path))
                return null;

            using (var Stream = File.OpenRead(Path))
            using (var Gzip = new GZipStream(Stream, CompressionMode.Decompress))
            using (var Output = new MemoryStream())
            {
                Gzip.CopyTo(Output);
                return Output.ToArray();
            }
        }

        [Theory]
        [InlineData("minix_v1_sample.img.gz", "abcdefghijklm")]
        [InlineData("minix_v1_30_sample.img.gz", "abcdefghijklmnopqrstuvwxyz123")]
        [InlineData("minix_v2_sample.img.gz", "abcdefghijklm")]
        [InlineData("minix_v2_30_sample.img.gz", "abcdefghijklmnopqrstuvwxyz123")]
        [InlineData("minix_v3_sample.img.gz", "abcdefghijklmnopqrstuvwxyz1234567890")]
        public void Minix_ReadSample(string Fixture, string LongName)
        {
            var Data = ReadFixture(Fixture);
            if (Data == null)
                return;

            Assert.True(MinixReader.IsMinix(Data));
            Assert.Equal(NyaFs.ImageFormat.Types.FsType.Minix,
                NyaFs.ImageFormat.Elements.Fs.FilesystemDetector.DetectFs(Data));

            var Reader = new MinixReader(Data);
            var Root = Reader.ReadDir("/");
            Assert.Equal(4, Root.Length);
            Assert.Contains(Root, E => E.ShortName == "hello.txt");
            Assert.Contains(Root, E => E.ShortName == "dir");
            Assert.Contains(Root, E => E.ShortName == "link");
            Assert.Contains(Root, E => E.ShortName == LongName);

            Assert.Equal("hello", Encoding.UTF8.GetString(Reader.Read("/hello.txt")));
            Assert.Equal("nested", Encoding.UTF8.GetString(Reader.Read("/dir/nested.txt")));
            Assert.Equal("long", Encoding.UTF8.GetString(Reader.Read("/" + LongName)));
            Assert.Equal("../hello.txt", Reader.ReadLink("/link"));
            Assert.Single(Reader.ReadDir("/dir"));
        }

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 31 + 7) & 0xFF)).ToArray();

        /// <summary>Tree used by the writer tests: nested dir, symlink, device, empty and indirect files.</summary>
        private static LinuxFilesystem SampleTree(int NameLength)
        {
            var Fs = new LinuxFilesystem();

            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 1234, 56, 0x1A4,
                Encoding.UTF8.GetBytes("hello")));

            var Dir = new FDir("dir", 0, 0, 0x1ED);
            Dir.Items.Add(new FFile("dir/nested.txt", 0, 0, 0x1A4,
                Encoding.UTF8.GetBytes("nested")));
            Fs.Fs.Root.Items.Add(Dir);

            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "../hello.txt"));
            Fs.Fs.Root.Items.Add(new FFile("empty.bin", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FChar("dev", 0, 0, 0x1A4) { Major = 1, Minor = 3 });
            Fs.Fs.Root.Items.Add(new FFile(new string('n', NameLength), 0, 0, 0x1A4,
                Encoding.UTF8.GetBytes("long")));

            // 520 blocks: more than 7 direct + one indirect block in both v1 (512) and v2/v3 (256).
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, Pattern(520 * 1024)));

            return Fs;
        }

        private static readonly string[] FixtureNames =
        {
            "minix_v1_sample.img.gz",
            "minix_v1_30_sample.img.gz",
            "minix_v2_sample.img.gz",
            "minix_v2_30_sample.img.gz",
            "minix_v3_sample.img.gz"
        };

        private static (int Version, int Names, string Fixture) Case(int Index)
        {
            switch (Index)
            {
                case 0: return (1, 14, FixtureNames[0]);
                case 1: return (1, 30, FixtureNames[1]);
                case 2: return (2, 14, FixtureNames[2]);
                case 3: return (2, 30, FixtureNames[3]);
                default: return (3, 60, FixtureNames[4]);
            }
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public void Minix_WriterRoundTrip(int Index)
        {
            var C = Case(Index);
            var Fs = SampleTree(C.Names);
            Fs.FsSize = 4L * 1024 * 1024;

            var Builder = new MinixFsBuilder(C.Version, C.Names, Fs.FsSize);
            NyaFs.ImageFormat.Elements.Fs.Writer.BaseFsWriter.Populate(Builder, Fs);
            var Data = Builder.GetFilesystemImage();

            Assert.Equal(4L * 1024 * 1024, Data.Length);
            Assert.True(MinixReader.IsMinix(Data));

            int ExpectedFdz = (C.Version == 1) ? 47 : 90;
            CheckSuperblock(Data, C.Version, C.Names, ExpectedFdz);

            var Reader = new MinixReader(Data);
            var Root = Reader.ReadDir("/");
            Assert.Equal(7, Root.Length); // hello.txt, dir, link, empty.bin, dev, long name, big.bin
            Assert.Contains(Root, E => E.ShortName == "hello.txt");

            Assert.Equal("hello", Encoding.UTF8.GetString(Reader.Read("/hello.txt")));
            Assert.Equal("nested", Encoding.UTF8.GetString(Reader.Read("/dir/nested.txt")));
            Assert.Equal("../hello.txt", Reader.ReadLink("/link"));
            Assert.Equal(0, Reader.Read("/empty.bin").Length);
            Assert.Equal(Pattern(520 * 1024), Reader.Read("/big.bin"));
            Assert.Equal("long", Encoding.UTF8.GetString(
                Reader.Read("/" + new string('n', C.Names))));

            var Hello = Root.First(E => E.ShortName == "hello.txt");
            Assert.Equal(1234u, Hello.User);
            Assert.Equal(56u, Hello.Group);
            Assert.Equal(0x1A4u, Hello.Mode);

            var Dev = Reader.ReadDevice("/dev");
            Assert.NotNull(Dev);
            Assert.Equal(1u, Dev.Major);
            Assert.Equal(3u, Dev.Minor);

            Assert.True(Reader.TryGetRootFsItem(out uint RootUser, out uint RootGroup,
                out uint RootMode));
            Assert.Equal(0u, RootUser);
            Assert.Equal(0u, RootGroup);
            Assert.Equal(0x1EDu, RootMode);

            CheckBitmaps(Data, ExpectedFdz);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public void Minix_WriterEmptySuperblockMatchesMkfs(int Index)
        {
            var C = Case(Index);
            var Fixture = ReadFixture(C.Fixture);
            if (Fixture == null)
                return;

            var Builder = new MinixFsBuilder(C.Version, C.Names, Fixture.Length);
            var Fs = new LinuxFilesystem();
            NyaFs.ImageFormat.Elements.Fs.Writer.BaseFsWriter.Populate(Builder, Fs);
            var Data = Builder.GetFilesystemImage();

            Assert.Equal(Fixture.Length, Data.Length);

            // The superblock depends only on the geometry, so it must match mkfs.minix.
            Assert.Equal(Fixture.Skip(1024).Take(32).ToArray(),
                Data.Skip(1024).Take(32).ToArray());

            // Both root directories start with "." and ".." entries for inode 1.
            var FixtureReader = new MinixReader(Fixture);
            var Reader = new MinixReader(Data);
            long Fdz = GetFirstDataZone(Data, C.Version);
            int DirSize = (C.Names == 60) ? 64 : (C.Names + 2);
            Assert.Equal(Fixture.Skip((int)(Fdz * 1024)).Take(2 * DirSize).ToArray(),
                Data.Skip((int)(Fdz * 1024)).Take(2 * DirSize).ToArray());

            Assert.True(Reader.TryGetRootFsItem(out _, out _, out uint Mode));
            Assert.Equal(0x1EDu, Mode);
            Assert.True(FixtureReader.TryGetRootFsItem(out _, out _, out uint FixtureMode));
            Assert.Equal(0x1EDu, FixtureMode);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public void Minix_WriterRebuildsRealFixture(int Index)
        {
            var C = Case(Index);
            var Fixture = ReadFixture(C.Fixture);
            if (Fixture == null)
                return;

            var Source = new MinixReader(Fixture);
            var Fs = new LinuxFilesystem();
            CopyDirectory(Source, "/", Fs.Fs.Root, Fs);

            var Builder = new MinixFsBuilder(C.Version, C.Names, Fixture.Length);
            NyaFs.ImageFormat.Elements.Fs.Writer.BaseFsWriter.Populate(Builder, Fs);
            var Data = Builder.GetFilesystemImage();

            var Reader = new MinixReader(Data);
            var Expected = Source.ReadDir("/");
            var Actual = Reader.ReadDir("/");
            Assert.Equal(Expected.Length, Actual.Length);

            foreach (var Entry in Expected)
            {
                Assert.Contains(Actual, E => E.ShortName == Entry.ShortName);

                if (Entry.NodeType == FilesystemItemType.Directory)
                    continue;

                if (Entry.NodeType == FilesystemItemType.SymLink)
                    Assert.Equal(Source.ReadLink("/" + Entry.ShortName),
                        Reader.ReadLink("/" + Entry.ShortName));
                else
                    Assert.Equal(Source.Read("/" + Entry.ShortName),
                        Reader.Read("/" + Entry.ShortName));

                Assert.Equal(Entry.Mode, Actual.First(E => E.ShortName == Entry.ShortName).Mode);
            }
        }

        [Fact]
        public void Minix_WriterRejectsBadInput()
        {
            // Name longer than the 14-character limit.
            var LongName = new LinuxFilesystem();
            LongName.Fs.Root.Items.Add(new FFile("abcdefghijklmno", 0, 0, 0x1A4,
                Array.Empty<byte>()));
            var Builder = new MinixFsBuilder(1, 14, 1024 * 1024);
            NyaFs.ImageFormat.Elements.Fs.Writer.BaseFsWriter.Populate(Builder, LongName);
            Assert.Throws<InvalidOperationException>(() => Builder.GetFilesystemImage());

            // Too little space for the data.
            var Full = new LinuxFilesystem();
            Full.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, new byte[64 * 1024]));
            var Small = new MinixFsBuilder(3, 60, 10 * 1024);
            NyaFs.ImageFormat.Elements.Fs.Writer.BaseFsWriter.Populate(Small, Full);
            Assert.Throws<InvalidOperationException>(() => Small.GetFilesystemImage());
        }

        [Fact]
        public void Minix_PluginChecksLimits()
        {
            var Plugin = new MinixFilesystemPlugin();

            var V1 = new LinuxFilesystem();
            V1.FsSize = 4L * 1024 * 1024;
            V1.Fs.Root.Items.Add(new FFile("hello.txt", 0, 0, 0x1A4, new byte[1]));
            Assert.True(Plugin.CheckFilesystem(V1));

            V1.SetFilesystemOption("minix", "version", "1");
            V1.SetFilesystemOption("minix", "names", "14");
            Assert.True(Plugin.CheckFilesystem(V1));

            // v1 names are 14 characters at most.
            var Long = new LinuxFilesystem();
            Long.FsSize = V1.FsSize;
            Long.SetFilesystemOption("minix", "version", "1");
            Long.SetFilesystemOption("minix", "names", "30");
            Long.Fs.Root.Items.Add(new FFile(new string('x', 31), 0, 0, 0x1A4, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Long));

            // v1 gid is 8 bits, v2 is 16.
            var Gid = new LinuxFilesystem();
            Gid.FsSize = V1.FsSize;
            Gid.Fs.Root.Items.Add(new FFile("hello.txt", 0, 300, 0x1A4, new byte[1]));
            Gid.SetFilesystemOption("minix", "version", "1");
            Assert.False(Plugin.CheckFilesystem(Gid));
            Gid.SetFilesystemOption("minix", "version", "2");
            Assert.True(Plugin.CheckFilesystem(Gid));

            // v1 zone numbers are 16 bits, so the image is limited to 65535 blocks.
            var Huge = new LinuxFilesystem();
            Huge.FsSize = 80L * 1024 * 1024;
            Huge.SetFilesystemOption("minix", "version", "1");
            Assert.False(Plugin.CheckFilesystem(Huge));
            Huge.SetFilesystemOption("minix", "version", "2");
            Assert.True(Plugin.CheckFilesystem(Huge));
        }

        [Fact]
        public void Minix_StoreViaPipeline()
        {
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "nyafs_minix_pipeline.img");
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                var Fs = SampleTree(14);
                Fs.FsSize = 4L * 1024 * 1024;
                Proc.SetFs(Fs);

                Proc.Process(Parser.ParseScript("t", new[]
                {
                    "set ramfs minix.version 1",
                    "set ramfs minix.names 14",
                    "store \"" + Path + "\" ramfs minix"
                }));

                var Data = File.ReadAllBytes(Path);
                Assert.True(MinixReader.IsMinix(Data));
                Assert.Equal(0x137F, BitConverter.ToUInt16(Data, 1024 + 16));

                var Reader = new MinixReader(Data);
                Assert.Equal("hello", Encoding.UTF8.GetString(Reader.Read("/hello.txt")));
                Assert.Equal(Pattern(520 * 1024), Reader.Read("/big.bin"));
            }
            finally
            {
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
                if (File.Exists(Path))
                    File.Delete(Path);
            }
        }

        private static void CopyDirectory(MinixReader Source, string Path, FDir Target,
            LinuxFilesystem Fs)
        {
            foreach (var Entry in Source.ReadDir(Path))
            {
                string ChildPath = (Path == "/") ? Entry.ShortName : Path + "/" + Entry.ShortName;
                if (Entry.NodeType == FilesystemItemType.Directory)
                {
                    var Dir = new FDir(ChildPath, Entry.User, Entry.Group, Entry.Mode);
                    Target.Items.Add(Dir);
                    CopyDirectory(Source, ChildPath, Dir, Fs);
                }
                else if (Entry.NodeType == FilesystemItemType.SymLink)
                {
                    Target.Items.Add(new FLink(ChildPath, Entry.User, Entry.Group, Entry.Mode,
                        Source.ReadLink(ChildPath)));
                }
                else
                {
                    Target.Items.Add(new FFile(ChildPath, Entry.User, Entry.Group, Entry.Mode,
                        Source.Read(ChildPath) ?? Array.Empty<byte>()));
                }
            }
        }

        private static long GetFirstDataZone(byte[] Data, int Version)
        {
            int Offset = 1024 + ((Version == 3) ? 10 : 8);
            return BitConverter.ToUInt16(Data, Offset);
        }

        private static void CheckSuperblock(byte[] Data, int Version, int Names, int ExpectedFdz)
        {
            const int Sb = 1024;
            ushort Magic;
            if (Version == 3)
                Magic = 0x4D5A;
            else if (Version == 1)
                Magic = (Names == 30) ? (ushort)0x138F : (ushort)0x137F;
            else
                Magic = (Names == 30) ? (ushort)0x2478 : (ushort)0x2468;

            Assert.Equal(Magic, BitConverter.ToUInt16(Data, Sb + ((Version == 3) ? 24 : 16)));

            long Ninodes = (Version == 3)
                ? BitConverter.ToUInt32(Data, Sb)
                : BitConverter.ToUInt16(Data, Sb);
            Assert.Equal(1376, Ninodes);
            Assert.Equal(1, BitConverter.ToUInt16(Data, Sb + ((Version == 3) ? 6 : 4)));
            Assert.Equal(1, BitConverter.ToUInt16(Data, Sb + ((Version == 3) ? 8 : 6)));
            Assert.Equal(ExpectedFdz,
                BitConverter.ToUInt16(Data, Sb + ((Version == 3) ? 10 : 8)));
            Assert.Equal(0, BitConverter.ToUInt16(Data, Sb + ((Version == 3) ? 12 : 10)));

            if (Version == 3)
            {
                Assert.Equal(4096u, BitConverter.ToUInt32(Data, Sb + 20));
                Assert.Equal(1024, BitConverter.ToUInt16(Data, Sb + 28));
            }
            else
            {
                Assert.Equal(1, BitConverter.ToUInt16(Data, Sb + 18));
                if (Version == 1)
                {
                    Assert.Equal(4096, BitConverter.ToUInt16(Data, Sb + 2));
                    Assert.Equal(268966912u, BitConverter.ToUInt32(Data, Sb + 12));
                }
                else
                {
                    Assert.Equal(0, BitConverter.ToUInt16(Data, Sb + 2));
                    Assert.Equal(4096u, BitConverter.ToUInt32(Data, Sb + 20));
                    Assert.Equal(0x7FFFFFFFu, BitConverter.ToUInt32(Data, Sb + 12));
                }
            }
        }

        private static void CheckBitmaps(byte[] Data, int FirstDataZone)
        {
            const int Imap = 2 * 1024;
            const int Zmap = 3 * 1024;

            // Inode bitmap: bit 0 is reserved, bits 1..1376 are free or used,
            // everything past the inode count stays 0xFF.
            Assert.Equal(0xFF, Data[Imap]);
            Assert.Equal(0x03, Data[Imap + 1]); // nine inodes: 1..9 -> bits 1..9
            Assert.Equal(0xFF, Data[Imap + 173]);

            // Zone bitmap: bit 0 reserved, the root data zone is used,
            // a zone well past the allocated area is free, the tail stays 0xFF.
            Assert.True((Data[Zmap] & 0x01) != 0);
            Assert.True((Data[Zmap] & 0x02) != 0);

            int FreeBit = 3000 - FirstDataZone + 1;
            Assert.Equal(0, (Data[Zmap + (FreeBit >> 3)] >> (FreeBit & 7)) & 1);
            Assert.Equal(0xFF, Data[Zmap + 1023]);
        }
    }
}
