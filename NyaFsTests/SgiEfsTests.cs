using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFsAncientFs;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;
using FBlock = NyaFs.Filesystem.Universal.Items.Block;
using FChar = NyaFs.Filesystem.Universal.Items.Char;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using FFifo = NyaFs.Filesystem.Universal.Items.Fifo;
using FLink = NyaFs.Filesystem.Universal.Items.SymLink;
using FSocket = NyaFs.Filesystem.Universal.Items.Socket;

namespace NyaFsTests
{
    public class SgiEfsTests
    {
        private static byte[] Fixture()
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures",
                "sgi-efs", "cobalt-webservers.img.gz");
            Assert.True(System.IO.File.Exists(Path), "Missing fixture " + Path);
            using var Stream = System.IO.File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static byte[] Pattern(int Length, int Mul = 37, int Add = 11) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * Mul + Add) & 0xFF)).ToArray();

        private static string Sha256Hex(byte[] Data) =>
            Convert.ToHexString(SHA256.HashData(Data)).ToLowerInvariant();

        private static FilesystemEntry Find(SgiEfsReader Reader, string Path)
        {
            string Norm = Path.Trim('/');
            int Slash = Norm.LastIndexOf('/');
            string Dir = Slash < 0 ? "/" : "/" + Norm.Substring(0, Slash);
            string Name = Slash < 0 ? Norm : Norm.Substring(Slash + 1);
            return Reader.ReadDir(Dir).Single(E => E.ShortName == Name);
        }

        private static byte[] WrapVolumeHeader(byte[] Raw, int PartitionType, bool BadChecksum = false)
        {
            byte[] Vh = new byte[512];
            SgiEfsFormat.WriteBe32(Vh, 0, SgiEfsFormat.VolumeHeaderMagic);
            int Ent = SgiEfsFormat.VolumePartitionTableOffset + 7 * 12;
            SgiEfsFormat.WriteBe32(Vh, Ent + 0, (uint)(Raw.Length / SgiEfsFormat.BlockSize));
            SgiEfsFormat.WriteBe32(Vh, Ent + 4, 1);
            SgiEfsFormat.WriteBe32(Vh, Ent + 8, (uint)PartitionType);
            uint Sum = 0;
            for (int I = 0; I < 128; I++)
                Sum += SgiEfsFormat.ReadBe32(Vh, I * 4);
            uint Checksum = unchecked(0u - Sum);
            if (BadChecksum)
                Checksum ^= 1;
            SgiEfsFormat.WriteBe32(Vh, 504, Checksum);
            byte[] Result = new byte[512 + Raw.Length];
            Buffer.BlockCopy(Vh, 0, Result, 0, 512);
            Buffer.BlockCopy(Raw, 0, Result, 512, Raw.Length);
            return Result;
        }

        private static LinuxFilesystem SampleTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.User = 100;
            Fs.Fs.Root.Group = 50;
            Fs.Fs.Root.Mode = 0x1ED; // 0755
            Fs.Fs.Root.Modified = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);

            var Hello = new FFile("hello.txt", 1234, 56, 0x1A4,
                Encoding.ASCII.GetBytes("hello efs\n"))
            {
                Modified = new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc)
            };
            Fs.Fs.Root.Items.Add(Hello);
            Fs.Fs.Root.Items.Add(new FFile("empty.bin", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 10, 20, 0x124, Pattern(300000, 13, 7)));
            Fs.Fs.Root.Items.Add(new FFile("huge.bin", 10, 20, 0x1A4, Pattern(2000000, 37, 13)));
            Fs.Fs.Root.Items.Add(new FFile(new string('L', 200), 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("long name data\n")));
            Fs.Fs.Root.Items.Add(new FFile("café.txt", 0, 0, 0x1B6,
                Encoding.ASCII.GetBytes("latin1\n")));
            Fs.Fs.Root.Items.Add(new FFile("файл.txt", 0, 0, 0x1B6,
                Encoding.ASCII.GetBytes("utf8\n")));
            Fs.Fs.Root.Items.Add(new FLink("short-link", 0, 0, 0x1FF, "subdir/nested.txt"));
            string LongTarget = "subdir/" + new string('d', 180) + "/nested.txt";
            Fs.Fs.Root.Items.Add(new FLink("long-link", 0, 0, 0x1FF, LongTarget));

            var Tty = new FChar("ttyS0", 0, 0, 0x1B6) { Major = 4, Minor = 64 };
            var Disk = new FBlock("sda", 0, 0, 0x1B0) { Major = 8, Minor = 1 };
            var BigDev = new FChar("bigdev", 0, 0, 0x1B0) { Major = 300, Minor = 70000 };
            Fs.Fs.Root.Items.Add(Tty);
            Fs.Fs.Root.Items.Add(Disk);
            Fs.Fs.Root.Items.Add(BigDev);
            Fs.Fs.Root.Items.Add(new FFifo("pipe", 0, 0, 0x1B6));
            Fs.Fs.Root.Items.Add(new FSocket("sock", 0, 0, 0x1B0));
            Fs.Fs.Root.Items.Add(new FDir("empty_dir", 0, 0, 0x1ED));

            var Sub = new FDir("subdir", 0, 0, 0x1ED);
            Sub.Items.Add(new FFile("subdir/nested.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("nested\n")));
            var Deeper = new FDir("subdir/deeper", 0, 0, 0x1ED);
            Deeper.Items.Add(new FFile("subdir/deeper/deep.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("deep\n")));
            Sub.Items.Add(Deeper);
            Fs.Fs.Root.Items.Add(Sub);
            return Fs;
        }

        [Fact]
        public void Reader_ReadsRealIrixCdImage()
        {
            byte[] Data = Fixture();
            Assert.Equal(23465984, Data.Length);
            Assert.True(SgiEfsReader.IsSgiEfs(Data));
            Assert.True(SgiEfsFormat.TryFindVolume(Data, out long Base, out var Sb));
            Assert.Equal(64L * 512L, Base);
            Assert.Equal(44568u, SgiEfsFormat.ReadBe32(Data, SgiEfsFormat.VolumePartitionTableOffset +
                7 * 12));
            Assert.Equal(40032u, Sb.Size);
            Assert.Equal(32u, Sb.FirstCg);
            Assert.Equal(8000u, Sb.CgFsize);
            Assert.Equal(64, Sb.CgIsize);
            Assert.Equal(5, Sb.CgCount);
            Assert.Equal("noname", Sb.FsName);
            Assert.Equal("nopack", Sb.FsPack);

            var Reader = new SgiEfsReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal("noname", Reader.VolumeName);
            Assert.Equal("nopack", Reader.PackName);
            Assert.Equal(SgiEfsFormat.OldMagic, Reader.Magic);
            Assert.False(Reader.IsNewMagic);
            Assert.Equal(40032u, Reader.TotalBlocks);
            Assert.Equal(38156u, Reader.FreeBlocks);
            Assert.Equal(1257u, Reader.FreeInodes);
            Assert.Equal(0, Reader.Dirty);
            Assert.Equal(64u * 512u, (uint)Reader.BaseOffsetBytes);
            Assert.Equal("efs:2", Reader.GetDirectoryIdentity("/"));
            Assert.NotEqual(Reader.GetDirectoryIdentity("/"), Reader.GetDirectoryIdentity("/dist"));

            Assert.True(Reader.TryGetRootFsItem(out uint RootU, out uint RootG, out uint RootMode));
            Assert.Equal(0u, RootU);
            Assert.Equal(0u, RootG);
            Assert.Equal(0x1FDu, RootMode); // 0775
            var Root = Reader.ReadDir("/");
            Assert.Equal(7, Root.Length);
            Assert.Contains(Root, E => E.ShortName == "dist" && E.NodeType == FilesystemItemType.Directory);
            Assert.Contains(Root, E => E.ShortName == "relnotes" && E.NodeType == FilesystemItemType.Directory);
            Assert.Contains(Root, E => E.ShortName == "RELEASE.info" && E.Size == 133);
            Assert.Equal("6576aa77499648b80b2a0f3accdebc5185501ec888d89ba33f1918291d8537da",
                Sha256Hex(Reader.Read("/RELEASE.info")));
            Assert.Equal("757dd602eddb6ee985dacefc7f5a2d6ba14de1e1a72679a66befb1c0aa181262",
                Sha256Hex(Reader.Read("/.IM")));
            Assert.Equal(0x16Du, Find(Reader, "/CDgrelnotes").Mode); // 0555
            Assert.Equal(0x1FDu, Find(Reader, "/dist").Mode); // 0775

            var Dist = Reader.ReadDir("/dist");
            Assert.Equal(5, Dist.Length);
            Assert.Contains(Dist, E => E.ShortName == "pcp_web.man" && E.Size == 386729);
            Assert.Contains(Dist, E => E.ShortName == "pcp_web.sw" && E.Size == 359716);
            Assert.Contains(Dist, E => E.ShortName == ".iscd" && E.Size == 0);
            Assert.Empty(Reader.Read("/dist/.iscd"));
            Assert.Equal("b0b17d3bbca6091f81e0eda3a52122a876a9f1dee137b2239b1a6e6fe1550a2d",
                Sha256Hex(Reader.Read("/dist/pcp_web.man")));
            Assert.Equal("7cb4bbd449dafd8a4057d41003b919e16bf989d4d4f54a45477e5ae579f0eb16",
                Sha256Hex(Reader.Read("/dist/pcp_web.sw")));
            Assert.Equal(386729, Reader.Read("/dist/pcp_web.man").Length);
            Assert.Equal(359716, Reader.Read("/dist/pcp_web.sw").Length);

            var Rel = Reader.ReadDir("/relnotes");
            Assert.Single(Rel);
            Assert.Equal("pcp_web", Rel[0].ShortName);
            var Chapters = Reader.ReadDir("/relnotes/pcp_web");
            Assert.Equal(7, Chapters.Length);
            Assert.Equal("4f58874867b068ade75dcc7e89d73292930d2193fb7e465f75eb0faf50829ca7",
                Sha256Hex(Reader.Read("/relnotes/pcp_web/ch6.z")));
            Assert.Equal(FilesystemItemType.Directory, Reader.ReadDir("/").Single(E => E.ShortName == "dist").NodeType);
            Assert.Equal(2u, Find(Reader, "/dist").LinkCount);
            Assert.Equal(3u, Find(Reader, "/relnotes").LinkCount);
            Assert.Null(Reader.Read("/dist"));
            Assert.Null(Reader.ReadLink("/dist"));
            Assert.Null(Reader.ReadDevice("/dist"));
        }

        [Fact]
        public void Plugin_ImportsRealIrixCdImage()
        {
            byte[] Data = Fixture();
            var Plugin = new SgiEfsFilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[4096])));
            var Fs = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Data).ReadToFs(Fs);
            Assert.True(Fs.ReadComplete);
            Assert.Equal(7, Fs.Fs.Root.Items.Count);
            var Dist = (FDir)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "dist");
            Assert.Equal(5, Dist.Items.Count);
            var Man = (FFile)Dist.Items.Single(I => I.ShortFilename == "pcp_web.man");
            Assert.Equal("b0b17d3bbca6091f81e0eda3a52122a876a9f1dee137b2239b1a6e6fe1550a2d",
                Sha256Hex(Man.Content));
            Assert.Equal(0x1A4u, Man.Mode);
            Assert.Throws<InvalidOperationException>(() => new SgiEfsReader(new byte[65536]));
        }

        [Fact]
        public void Reader_AcceptsSgiVolumeHeaderPartitions()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FFile("vhtest.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("volume header\n")));
            Fs.FsSize = 4096 * 512;
            Fs.SetFilesystemOption("efs", "name", "VHTEST");
            var Writer = new SgiEfsWriter();
            Writer.WriteFs(Fs);
            byte[] Raw = Writer.RawStream;
            foreach (int Type in new[] { SgiEfsFormat.PartitionTypeSysV, SgiEfsFormat.PartitionTypeEfs })
            {
                byte[] Wrapped = WrapVolumeHeader(Raw, Type);
                Assert.True(SgiEfsReader.IsSgiEfs(Wrapped));
                var Reader = new SgiEfsReader(Wrapped);
                Assert.True(Reader.IsComplete);
                Assert.Equal("VHTEST", Reader.VolumeName);
                Assert.Equal(512L, Reader.BaseOffsetBytes);
                Assert.Equal(4096u, Reader.TotalBlocks);
                Assert.Equal("volume header\n", Encoding.ASCII.GetString(Reader.Read("/vhtest.txt")));
            }
            byte[] Bad = WrapVolumeHeader(Raw, SgiEfsFormat.PartitionTypeSysV, true);
            Assert.False(SgiEfsReader.IsSgiEfs(Bad));
            Assert.Throws<InvalidOperationException>(() => new SgiEfsReader(Bad));
        }

        [Fact]
        public void Writer_RoundTripsFullTree_WithIndirectExtentsDevicesAndLinks()
        {
            var Fs = SampleTree();
            Fs.FsSize = 8L * 1024 * 1024;
            Fs.SetFilesystemOption("efs", "name", "TESTFS");
            Fs.SetFilesystemOption("efs", "pack", "PACK01");
            Fs.SetFilesystemOption("efs", "sectors", "64");
            Fs.SetFilesystemOption("efs", "heads", "16");
            var Plugin = new SgiEfsFilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.Equal(8 * 1024 * 1024, Image.Length);
            Assert.True(SgiEfsReader.IsSgiEfs(Image));
            Assert.True(Plugin.DetectFilesystem(new ImageData(Image)));
            Assert.Equal(SgiEfsFormat.OldMagic, SgiEfsFormat.ReadBe32(Image, 512 + 28));
            Assert.Equal(16384u, SgiEfsFormat.ReadBe32(Image, 512));
            uint SuperFree = SgiEfsFormat.ReadBe32(Image, 512 + 48);
            Assert.True(SuperFree > 0);
            Assert.True(SuperFree < 16384u);

            var Reader = new SgiEfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal("TESTFS", Reader.VolumeName);
            Assert.Equal("PACK01", Reader.PackName);
            Assert.Equal(SgiEfsFormat.OldMagic, Reader.Magic);
            Assert.Equal(16384u, Reader.TotalBlocks);
            Assert.Equal(64, Reader.Sectors);
            Assert.Equal(16, Reader.Heads);
            Assert.Equal(0, Reader.Dirty);
            Assert.True(Reader.FreeBlocks > 0);
            Assert.True(Reader.FreeInodes > 0);
            Assert.Equal((long)Reader.TotalBlocks * 512, Reader.VolumeBytes);
            Assert.True(Reader.TryGetRootFsItem(out uint RootU, out uint RootG, out uint RootM));
            Assert.Equal(100u, RootU);
            Assert.Equal(50u, RootG);
            Assert.Equal(0x1EDu, RootM);

            var Root = Reader.ReadDir("/");
            Assert.Equal(16, Root.Length);
            var Hello = Find(Reader, "/hello.txt");
            Assert.Equal(1234u, Hello.User);
            Assert.Equal(56u, Hello.Group);
            Assert.Equal(0x1A4u, Hello.Mode);
            Assert.Equal(10u, Hello.Size);
            Assert.Equal(new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc), Hello.Modified);
            Assert.Equal("hello efs\n", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Empty(Reader.Read("/empty.bin"));
            Assert.Equal(Pattern(300000, 13, 7), Reader.Read("/big.bin"));
            Assert.Equal(Pattern(2000000, 37, 13), Reader.Read("/huge.bin"));
            Assert.Equal(2000000u, Find(Reader, "/huge.bin").Size);
            Assert.Equal("long name data\n",
                Encoding.ASCII.GetString(Reader.Read("/" + new string('L', 200))));
            Assert.Equal("latin1\n", Encoding.ASCII.GetString(Reader.Read("/café.txt")));
            Assert.Equal("utf8\n", Encoding.ASCII.GetString(Reader.Read("/файл.txt")));
            Assert.Equal("subdir/nested.txt", Reader.ReadLink("/short-link"));
            string LongTarget = "subdir/" + new string('d', 180) + "/nested.txt";
            Assert.Equal(LongTarget, Reader.ReadLink("/long-link"));
            Assert.Equal(FilesystemItemType.SymLink, Find(Reader, "/short-link").NodeType);
            Assert.Equal(FilesystemItemType.SymLink, Find(Reader, "/long-link").NodeType);
            Assert.Equal((uint)LongTarget.Length, Find(Reader, "/long-link").Size);

            var Tty = Reader.ReadDevice("/ttyS0");
            Assert.Equal(4u, Tty.Major);
            Assert.Equal(64u, Tty.Minor);
            Assert.Equal(8u, Reader.ReadDevice("/sda").Major);
            Assert.Equal(1u, Reader.ReadDevice("/sda").Minor);
            Assert.Equal(300u, Reader.ReadDevice("/bigdev").Major);
            Assert.Equal(70000u, Reader.ReadDevice("/bigdev").Minor);
            Assert.Equal(FilesystemItemType.Character, Find(Reader, "/ttyS0").NodeType);
            Assert.Equal(FilesystemItemType.Block, Find(Reader, "/sda").NodeType);
            Assert.Equal(FilesystemItemType.Fifo, Find(Reader, "/pipe").NodeType);
            Assert.Equal(FilesystemItemType.Socket, Find(Reader, "/sock").NodeType);
            Assert.Empty(Reader.ReadDir("/empty_dir"));
            Assert.Equal("nested\n", Encoding.ASCII.GetString(Reader.Read("/subdir/nested.txt")));
            Assert.Equal("deep\n", Encoding.ASCII.GetString(Reader.Read("/subdir/deeper/deep.txt")));
            Assert.Equal(3u, Find(Reader, "/subdir").LinkCount);
            Assert.Equal(2u, Find(Reader, "/subdir/deeper").LinkCount);

            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(100u, Imported.Fs.Root.User);
            Assert.Equal(50u, Imported.Fs.Root.Group);
            Assert.Equal(0x1EDu, Imported.Fs.Root.Mode);
            Assert.Equal(Pattern(2000000, 37, 13),
                ((FFile)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "huge.bin")).Content);
            var ImpLongLink = (FLink)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "long-link");
            Assert.Equal(LongTarget, ImpLongLink.Target);
            var ImpBigDev = (FChar)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "bigdev");
            Assert.Equal(300u, ImpBigDev.Major);
            Assert.Equal(70000u, ImpBigDev.Minor);
            var ImpSub = (FDir)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "subdir");
            var ImpDeeper = (FDir)ImpSub.Items.Single(I => I.ShortFilename == "deeper");
            Assert.Equal("deep\n",
                Encoding.ASCII.GetString(((FFile)ImpDeeper.Items.Single(
                    I => I.ShortFilename == "deep.txt")).Content));
        }

        [Fact]
        public void Writer_BuildsLargeDirectoryAndOptions()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 4L * 1024 * 1024;
            Fs.SetFilesystemOption("efs", "name", "BIGDIR");
            for (int I = 0; I < 320; I++)
                Fs.Fs.Root.Items.Add(new FFile($"file_{I:D4}.txt", 0, 0, 0x1A4,
                    new byte[] { (byte)(I & 0xFF) }));
            var Plugin = new SgiEfsFilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.Equal(4 * 1024 * 1024, Image.Length);
            var Reader = new SgiEfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal("BIGDIR", Reader.VolumeName);
            var Root = Reader.ReadDir("/");
            Assert.Equal(320, Root.Length);
            for (int I = 0; I < 320; I++)
                Assert.Equal(new byte[] { (byte)(I & 0xFF) },
                    Reader.Read($"/file_{I:D4}.txt"));

            var Explicit = new LinuxFilesystem();
            Explicit.SetFilesystemOption("efs", "blocks", "2048");
            Explicit.SetFilesystemOption("efs", "name", "EXPLIC");
            Explicit.Fs.Root.Items.Add(new FFile("a.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("explicit\n")));
            Writer = Plugin.GetFilesystemWriter(Explicit);
            Writer.WriteFs(Explicit);
            Assert.Equal(2048 * 512, Writer.RawStream.Length);
            var ExplicitReader = new SgiEfsReader(Writer.RawStream);
            Assert.Equal("EXPLIC", ExplicitReader.VolumeName);
            Assert.Equal(2048u, ExplicitReader.TotalBlocks);
            Assert.Equal("explicit\n", Encoding.ASCII.GetString(ExplicitReader.Read("/a.txt")));

            var Auto = new LinuxFilesystem();
            Auto.Fs.Root.Items.Add(new FFile("auto.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("auto\n")));
            Writer = Plugin.GetFilesystemWriter(Auto);
            Writer.WriteFs(Auto);
            Assert.Equal(4096 * 512, Writer.RawStream.Length);
            Assert.Equal("auto\n", Encoding.ASCII.GetString(new SgiEfsReader(Writer.RawStream).Read("/auto.txt")));
        }

        [Fact]
        public void Writer_RejectsInvalidInput()
        {
            var Plugin = new SgiEfsFilesystemPlugin();

            var Bad = new LinuxFilesystem();
            Bad.FsSize = 4L * 1024 * 1024;
            Bad.Fs.Root.Items.Add(new FFile("Readme.txt", 0, 0, 0x1A4, new byte[1]));
            Bad.Fs.Root.Items.Add(new FFile("Readme.txt", 0, 0, 0x1A4, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.FsSize = 4L * 1024 * 1024;
            Bad.Fs.Root.Items.Add(new FFile(".", 0, 0, 0x1A4, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.FsSize = 4L * 1024 * 1024;
            Bad.Fs.Root.Items.Add(new FFile(new string('a', 256), 0, 0, 0x1A4, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.FsSize = 4L * 1024 * 1024;
            Bad.Fs.Root.Items.Add(new FFile("uid.txt", 70000, 0, 0x1A4, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.FsSize = 4L * 1024 * 1024;
            Bad.SetFilesystemOption("efs", "name", "TOOLONG");
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.FsSize = 16384;
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.FsSize = 4L * 1024 * 1024;
            Bad.Fs.Root.Items.Add(new FChar("baddev", 0, 0, 0x1B0) { Major = 513, Minor = 0 });
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.FsSize = 4L * 1024 * 1024;
            Bad.Fs.Root.Items.Add(new FFile("ok.txt", 0, 0, 0x1A4, new byte[1]));
            var Writer = Plugin.GetFilesystemWriter(Bad);
            var BadWrite = new LinuxFilesystem();
            BadWrite.FsSize = 4L * 1024 * 1024;
            BadWrite.Fs.Root.Items.Add(new FFile(".", 0, 0, 0x1A4, new byte[1]));
            Writer = Plugin.GetFilesystemWriter(BadWrite);
            Assert.Throws<InvalidOperationException>(() => Writer.WriteFs(BadWrite));
        }

        [Fact]
        public void Reader_RejectsInvalidImages()
        {
            byte[] Blank = new byte[65536];
            Assert.False(SgiEfsReader.IsSgiEfs(Blank));
            Assert.False(SgiEfsReader.IsSgiEfs(null));
            Assert.Throws<InvalidOperationException>(() => new SgiEfsReader(Blank));

            byte[] Real = Fixture();
            int EfsEnd = (64 + 40032) * 512;
            byte[] Truncated = Real.Take(EfsEnd - 512).ToArray();
            Assert.False(SgiEfsReader.IsSgiEfs(Truncated));
            Assert.Throws<InvalidOperationException>(() => new SgiEfsReader(Truncated));

            byte[] BadMagic = (byte[])Real.Clone();
            BadMagic[64 * 512 + 512 + 31] = 0;
            Assert.False(SgiEfsReader.IsSgiEfs(BadMagic));

            byte[] BadChecksum = (byte[])Real.Clone();
            BadChecksum[64 * 512 + 512 + 88] ^= 0x01;
            Assert.False(SgiEfsReader.IsSgiEfs(BadChecksum));

            byte[] BadVolumeHeader = (byte[])Real.Clone();
            BadVolumeHeader[504] ^= 1;
            Assert.False(SgiEfsReader.IsSgiEfs(BadVolumeHeader));
        }
    }
}
