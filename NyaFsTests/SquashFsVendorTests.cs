using NyaFs.Filesystem.SquashFs;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    /// <summary>
    /// Regression tests for the pre-4.0 / big-endian SquashFS support.
    /// </summary>
    public class SquashFsVendorTests
    {
        private static string Fixture(string Name) =>
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "squashfs", Name);

        private static byte[] Slice(string Path, int Offset)
        {
            var Data = File.ReadAllBytes(Path);
            var Result = new byte[Data.Length - Offset];
            Array.Copy(Data, Offset, Result, 0, Result.Length);
            return Result;
        }

        private static string CorpusFile(string Relative)
        {
            var Path = TestCorpus.Resolve(Relative);
            return File.Exists(Path) ? Path : null;
        }

        private static string SampleFile(params string[] Parts)
        {
            var Path = System.IO.Path.Combine(TestCorpus.Sample(Parts[0]), Parts[1]);
            return File.Exists(Path) ? Path : null;
        }

        private static byte[] BuildLegacy(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs,
            NyaFs.Filesystem.SquashFs.Types.SqCompressionType Compression, uint BlockSize, bool BigEndian) =>
            BuildWith(new SquashFs3Builder(Compression, BlockSize, BigEndian), Fs);

        private static byte[] BuildLegacy2(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs, bool BigEndian) =>
            BuildWith(new SquashFs2Builder(NyaFs.Filesystem.SquashFs.Types.SqCompressionType.Gzip, 65536, BigEndian), Fs);

        private static byte[] BuildWith(NyaFs.Filesystem.Universal.IFilesystemBuilder Builder,
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            void Add(NyaFs.Filesystem.Universal.Items.Dir Dir)
            {
                foreach (var Item in Dir.Items)
                {
                    if (Item is NyaFs.Filesystem.Universal.Items.Dir D)
                    {
                        Builder.Directory(Item.Filename, Item.User, Item.Group, Item.Mode);
                        Add(D);
                    }
                    else if (Item is NyaFs.Filesystem.Universal.Items.File F)
                        Builder.File(Item.Filename, F.Content, Item.User, Item.Group, Item.Mode);
                    else if (Item is NyaFs.Filesystem.Universal.Items.SymLink S)
                        Builder.SymLink(Item.Filename, S.Target, Item.User, Item.Group, Item.Mode);
                    else if (Item is NyaFs.Filesystem.Universal.Items.Char C)
                        Builder.Char(Item.Filename, C.Major, C.Minor, Item.User, Item.Group, Item.Mode);
                    else if (Item is NyaFs.Filesystem.Universal.Items.Block B)
                        Builder.Block(Item.Filename, B.Major, B.Minor, Item.User, Item.Group, Item.Mode);
                    else if (Item is NyaFs.Filesystem.Universal.Items.Fifo)
                        Builder.Fifo(Item.Filename, Item.User, Item.Group, Item.Mode);
                    else if (Item is NyaFs.Filesystem.Universal.Items.Socket)
                        Builder.Socket(Item.Filename, Item.User, Item.Group, Item.Mode);
                }
            }

            Add(Fs.Fs.Root);
            return Builder.GetFilesystemImage();
        }

        [Fact]
        public void Writes_Legacy_2_Gzip()
        {
            var Source = File.ReadAllBytes(Fixture("min4be.sqfs"));
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            new NyaFs.ImageFormat.Elements.Fs.Reader.SquashFsReader(Source).ReadToFs(Fs);

            foreach (var Be in new[] { false, true })
            {
                var Data = BuildLegacy2(Fs, Be);
                var Reader = new SquashFs3Reader(Data);

                Assert.Equal(2, Reader.Version);
                Assert.Equal(Be, Reader.IsBigEndian);
                Assert.Equal(NyaFs.Filesystem.SquashFs.Types.SqCompressionType.Gzip, Reader.Compression);
                Assert.Equal(65536u, Reader.BlockSize);

                Assert.Equal("hello squashfs\n", Encoding.ASCII.GetString(Reader.Read("a.txt")));
                Assert.Equal(4096, Reader.Read("b.bin").Length);
                Assert.Equal("a.txt", Reader.ReadLink("link"));
                Assert.Equal("sub!\n", Encoding.ASCII.GetString(Reader.Read("sub/c.txt")));
            }
        }

        [Fact]
        public void Rewrites_Real_DLink_2_0_As_2_2()
        {
            var Path = CorpusFile("router-quirks/dlink-dir300a1-wrgg/dir300a1.bin");
            if (Path == null)
                return;

            var Source = Slice(Path, 0x80080);
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            new NyaFs.ImageFormat.Elements.Fs.Reader.SquashFsReader(Source).ReadToFs(Fs);
            Assert.Equal(2, Fs.SquashFsVersion);
            Assert.True(Fs.SquashFsBigEndian);

            var Out = BuildWith(new SquashFs2Builder(NyaFs.Filesystem.SquashFs.Types.SqCompressionType.Gzip,
                65536, true), Fs);
            var Reader = new SquashFs3Reader(Out);
            Assert.Equal(2, Reader.Version);
            Assert.True(Reader.IsBigEndian);

            Assert.Equal(new byte[] { (byte)'s', (byte)'q', (byte)'s', (byte)'h' }, Out.Take(4).ToArray());
            Assert.Equal(93, Reader.Read("/www/index.html").Length);
            Assert.Contains("index.php", Encoding.ASCII.GetString(Reader.Read("/www/index.html")));
        }

        [Fact]
        public void Writes_Legacy_3_Gzip_And_Lzma()
        {
            var Source = File.ReadAllBytes(Fixture("min4be.sqfs"));
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            new NyaFs.ImageFormat.Elements.Fs.Reader.SquashFsReader(Source).ReadToFs(Fs);

            foreach (var Config in new[]
            {
                new { Comp = NyaFs.Filesystem.SquashFs.Types.SqCompressionType.Gzip, Block = 32768u, Be = false },
                new { Comp = NyaFs.Filesystem.SquashFs.Types.SqCompressionType.Gzip, Block = 32768u, Be = true },
                new { Comp = NyaFs.Filesystem.SquashFs.Types.SqCompressionType.Lzma, Block = 65536u, Be = false },
                new { Comp = NyaFs.Filesystem.SquashFs.Types.SqCompressionType.Lzma, Block = 65536u, Be = true }
            })
            {
                var Data = BuildLegacy(Fs, Config.Comp, Config.Block, Config.Be);
                var Reader = new SquashFs3Reader(Data);

                Assert.Equal(3, Reader.Version);
                Assert.Equal(Config.Be, Reader.IsBigEndian);
                Assert.Equal(Config.Comp, Reader.Compression);
                Assert.Equal(Config.Block <= 32768 ? Config.Block : 65536u, Reader.BlockSize);

                Assert.Equal("hello squashfs\n", Encoding.ASCII.GetString(Reader.Read("a.txt")));
                Assert.Equal(4096, Reader.Read("b.bin").Length);
                Assert.Equal("a.txt", Reader.ReadLink("link"));
                Assert.Equal("sub!\n", Encoding.ASCII.GetString(Reader.Read("sub/c.txt")));
            }
        }

        [Fact]
        public void WriteBits_RoundTrips_Both_Endians()
        {
            var Values = new uint[] { 0, 1, 2, 0x5A, 0x123, 0x1FFF, 0xFFFF, 0x12345, 0x7FFFF, 0xFFFFFF, 0xFFFFFFFF };
            var Positions = new long[] { 0, 3, 4, 7, 8, 13, 16, 24, 32, 51, 96, 128, 147, 155, 168, 200, 224 };
            var Counts = new[] { 3, 4, 8, 13, 16, 19, 24, 27, 32 };

            foreach (var Be in new[] { false, true })
                foreach (var Pos in Positions)
                    foreach (var Bits in Counts)
                    {
                        if (Pos + Bits > 248)
                            continue;

                        var Data = new byte[64];
                        var Value = Values[(int)((Pos + Bits) % Values.Length)] & ((Bits == 32) ? 0xFFFFFFFFu : ((1u << Bits) - 1));
                        NyaFs.Filesystem.SquashFs.Types.SqStruct.WriteBits(Data, Pos, Bits, Value, Be);
                        var Read = NyaFs.Filesystem.SquashFs.Types.SqStruct.ReadBits(Data, Pos, Bits, Be);
                        Assert.Equal(Value, Read);
                    }
        }

        [Fact]
        public void Writes_BigEndian_4_0()
        {
            var Data = File.ReadAllBytes(Fixture("min4be.sqfs"));
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            new NyaFs.ImageFormat.Elements.Fs.Reader.SquashFsReader(Data).ReadToFs(Fs);
            Assert.True(Fs.SquashFsBigEndian);

            var Writer = new NyaFs.ImageFormat.Elements.Fs.Writer.SquashFsWriter(
                Fs.SquashFsCompression, Fs.SquashFsBlockSize, Fs.SquashFsBigEndian);
            Writer.WriteFs(Fs);

            var Out = Writer.RawStream;
            Assert.NotNull(Out);
            Assert.Equal(new byte[] { (byte)'s', (byte)'q', (byte)'s', (byte)'h' }, Out.Take(4).ToArray());
            Assert.True(SquashFsReader.DetectBigEndian(Out));

            var Reader = new SquashFsReader(Out);
            Assert.Equal("hello squashfs\n", Encoding.ASCII.GetString(Reader.Read("a.txt")));
            Assert.Equal(4096, Reader.Read("b.bin").Length);
            Assert.Equal("a.txt", Reader.ReadLink("link"));
            Assert.Equal("sub!\n", Encoding.ASCII.GetString(Reader.Read("sub/c.txt")));
        }

        [Fact]
        public void Reads_BigEndian_4_0_Fixture()
        {
            var Data = File.ReadAllBytes(Fixture("min4be.sqfs"));
            Assert.True(SquashFsReader.DetectBigEndian(Data));

            var Reader = new SquashFsReader(Data);
            var Root = Reader.ReadDir("/");
            Assert.Equal(4, Root.Length);

            var Sub = Reader.ReadDir("/sub");
            Assert.Single(Sub);

            Assert.Equal("hello squashfs\n", Encoding.ASCII.GetString(Reader.Read("a.txt")));
            Assert.Equal(4096, Reader.Read("b.bin").Length);
            Assert.Equal("a.txt", Reader.ReadLink("link"));
            Assert.Equal("sub!\n", Encoding.ASCII.GetString(Reader.Read("sub/c.txt")));
        }

        [Fact]
        public void Reads_DdWrt_3_1_Lzma_If_Available()
        {
            var Path = SampleFile("tplink2", "ddwrt-wr1043ndv1.bin");
            if (Path == null)
                return;

            var Reader = new SquashFs3Reader(Slice(Path, 0x120200));

            Assert.Contains(Reader.ReadDir("/"), E => E.Path == "etc");
            Assert.Equal(13, Encoding.ASCII.GetString(Reader.Read("/etc/issue")).Length);
            Assert.Equal(283668, Reader.Read("/bin/busybox").Length);
            Assert.Equal("bin/busybox", Reader.ReadLink("/linuxrc"));
        }

        [Fact]
        public void Reads_Netgear_3_0_RawLzma_If_Available()
        {
            var Path = CorpusFile("router-quirks/netgear-wndr3700-img/WNDR3700-V1.0.16.98NA.img");
            if (Path == null)
                return;

            var Reader = new SquashFs3Reader(Slice(Path, 0xC0));

            Assert.Contains(Reader.ReadDir("/"), E => E.Path == "etc");
            Assert.Equal(162, Reader.Read("/etc/inittab").Length);
            Assert.Equal(409452, Reader.Read("/bin/busybox").Length);
        }

        [Fact]
        public void Reads_DLink_2_0_7zip_Lzma_If_Available()
        {
            var Path = CorpusFile("router-quirks/dlink-dir300a1-wrgg/dir300a1.bin");
            if (Path == null)
                return;

            var Reader = new SquashFs3Reader(Slice(Path, 0x80080));

            var Root = Reader.ReadDir("/");
            Assert.Contains(Root, E => E.Path == "www");

            var Index = Reader.Read("/www/index.html");
            Assert.NotNull(Index);
            Assert.Equal(93, Index.Length);
            Assert.Contains("index.php", Encoding.ASCII.GetString(Index));
        }

        [Fact]
        public void Legacy_Versions_Are_Detected_By_Plugin()
        {
            var Plugin = new NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins.SquashFsFilesystemPlugin();

            // 3.1 BE LZMA
            var DdWrt = SampleFile("tplink2", "ddwrt-wr1043ndv1.bin");
            if (DdWrt != null)
                Assert.True(Plugin.DetectFilesystem(new NyaFs.ImageFormat.ImageData(Slice(DdWrt, 0x120200))));

            // 2.0 BE
            var DLink = CorpusFile("router-quirks/dlink-dir300a1-wrgg/dir300a1.bin");
            if (DLink != null)
                Assert.True(Plugin.DetectFilesystem(new NyaFs.ImageFormat.ImageData(Slice(DLink, 0x80080))));

            // 4.0 BE
            Assert.True(Plugin.DetectFilesystem(new NyaFs.ImageFormat.ImageData(File.ReadAllBytes(Fixture("min4be.sqfs")))));
        }
    }
}
