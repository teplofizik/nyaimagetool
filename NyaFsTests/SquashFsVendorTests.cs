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
