using NyaFs.Filesystem.Hfs;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using FLink = NyaFs.Filesystem.Universal.Items.SymLink;
using FChar = NyaFs.Filesystem.Universal.Items.Char;

namespace NyaFsTests
{
    public class HfsTests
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

        [Fact]
        public void Hfs_ReadSample()
        {
            var Data = ReadFixture("hfs_sample.img.gz");
            if (Data == null)
                return;

            Assert.True(HfsReader.IsHfs(Data));
            Assert.Equal(NyaFs.ImageFormat.Types.FsType.Hfs,
                NyaFs.ImageFormat.Elements.Fs.FilesystemDetector.DetectFs(Data));

            var Reader = new HfsReader(Data);
            var Root = Reader.ReadDir("/");
            Assert.Equal(3, Root.Length);
            Assert.Contains(Root, E => E.ShortName == "hello.txt");
            Assert.Contains(Root, E => E.ShortName == "big.bin");
            Assert.Contains(Root, E => E.ShortName == "src");

            Assert.Equal("hello hfs\n", System.Text.Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Equal("aaa\n", System.Text.Encoding.ASCII.GetString(Reader.Read("/src/a.txt")));
            Assert.Equal("bbb\n", System.Text.Encoding.ASCII.GetString(Reader.Read("/src/b.txt")));
            Assert.Equal(40000, Reader.Read("/big.bin").Length);
            Assert.Equal("605aa5969e7394e1e390130785f40cd920cb4492f5ba4d0160bd489b8b4337e3",
                Convert.ToHexString(SHA256.HashData(Reader.Read("/big.bin"))).ToLowerInvariant());

            var Src = Reader.ReadDir("/src");
            Assert.Equal(2, Src.Length);
            Assert.Contains(Src, E => E.ShortName == "a.txt");
            Assert.Contains(Src, E => E.ShortName == "b.txt");
        }

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 17 + 11) & 0xFF)).ToArray();

        private static LinuxFilesystem SampleTree(int NameLength)
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("hello hfs\n")));
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, Pattern(40000)));
            Fs.Fs.Root.Items.Add(new FFile("empty.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile(new string('n', NameLength), 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("long")));

            var Src = new FDir("src", 0, 0, 0x1ED);
            Src.Items.Add(new FFile("src/a.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("aaa\n")));
            Src.Items.Add(new FFile("src/b.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("bbb\n")));
            var Deep = new FDir("src/deep", 0, 0, 0x1ED);
            Deep.Items.Add(new FFile("src/deep/x.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("xxx\n")));
            Src.Items.Add(Deep);
            Fs.Fs.Root.Items.Add(Src);

            return Fs;
        }

        [Fact]
        public void Hfs_WriterRoundTrip()
        {
            var Fs = SampleTree(31);
            Fs.FsSize = 4L * 1024 * 1024;

            var Builder = new HfsFsBuilder(Fs.FsSize, "NYATEST");
            NyaFs.ImageFormat.Elements.Fs.Writer.BaseFsWriter.Populate(Builder, Fs);
            var Data = Builder.GetFilesystemImage();

            Assert.Equal(4L * 1024 * 1024, Data.Length);
            Assert.True(HfsReader.IsHfs(Data));

            CheckMdb(Data);

            var Reader = new HfsReader(Data);
            var Root = Reader.ReadDir("/");
            Assert.Equal(5, Root.Length);
            Assert.Contains(Root, E => E.ShortName == "hello.txt");
            Assert.Contains(Root, E => E.ShortName == "big.bin");
            Assert.Contains(Root, E => E.ShortName == "empty.txt");
            Assert.Contains(Root, E => E.ShortName == "src");

            Assert.Equal("hello hfs\n", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Equal(Pattern(40000), Reader.Read("/big.bin"));
            Assert.Equal(0, Reader.Read("/empty.txt").Length);
            Assert.Equal("aaa\n", Encoding.ASCII.GetString(Reader.Read("/src/a.txt")));
            Assert.Equal("bbb\n", Encoding.ASCII.GetString(Reader.Read("/src/b.txt")));
            Assert.Equal("xxx\n", Encoding.ASCII.GetString(Reader.Read("/src/deep/x.txt")));
            Assert.Equal("long", Encoding.ASCII.GetString(Reader.Read("/" + new string('n', 31))));

            Assert.Equal(3, Reader.ReadDir("/src").Length);
            Assert.Single(Reader.ReadDir("/src/deep"));
        }

        [Fact]
        public void Hfs_WriterEmptyVolume()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 4L * 1024 * 1024;

            var Builder = new HfsFsBuilder(Fs.FsSize, "EMPTY");
            NyaFs.ImageFormat.Elements.Fs.Writer.BaseFsWriter.Populate(Builder, Fs);
            var Data = Builder.GetFilesystemImage();

            Assert.True(HfsReader.IsHfs(Data));
            CheckMdb(Data);

            var Reader = new HfsReader(Data);
            Assert.Empty(Reader.ReadDir("/"));

            // The alternate MDB sits in the last-but-one 512-byte block.
            int VolumeSectors = Data.Length / 512;
            Assert.Equal(0x4244, Be16(Data, (VolumeSectors - 2) * 512));
            Assert.Equal(Be16(Data, 1024 + 18), Be16(Data, (VolumeSectors - 2) * 512 + 18));

            // hformat's geometry for a 4 MiB volume: bitmap in block 3, allocation from block 5.
            Assert.Equal(3, Be16(Data, 1024 + 14));
            Assert.Equal(5, Be16(Data, 1024 + 28));
            Assert.Equal(8185, Be16(Data, 1024 + 18));
            Assert.Equal(512u, Be32(Data, 1024 + 20));
        }

        [Fact]
        public void Hfs_WriterLargeVolumeUsesBiggerBlocks()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, Pattern(100000)));
            Fs.FsSize = 64L * 1024 * 1024;

            var Builder = new HfsFsBuilder(Fs.FsSize, "BIGVOL");
            NyaFs.ImageFormat.Elements.Fs.Writer.BaseFsWriter.Populate(Builder, Fs);
            var Data = Builder.GetFilesystemImage();

            Assert.Equal(64L * 1024 * 1024, Data.Length);
            Assert.True(HfsReader.IsHfs(Data));

            long BlockSize = Be32(Data, 1024 + 20);
            Assert.True(BlockSize > 512);
            Assert.True(Be16(Data, 1024 + 18) <= 65535);

            // Allocation blocks must fit between the bitmap and the alternate MDB.
            int AlBlSt = Be16(Data, 1024 + 28);
            long Available = (Data.Length - 2L * 512 - AlBlSt * 512) / BlockSize;
            Assert.True(Available >= Be16(Data, 1024 + 18));

            var Reader = new HfsReader(Data);
            Assert.Equal(Pattern(100000), Reader.Read("/big.bin"));
        }

        [Fact]
        public void Hfs_PluginChecksLimits()
        {
            var Plugin = new HfsFilesystemPlugin();
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 4L * 1024 * 1024;
            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 0, 0, 0x1A4, new byte[1]));
            Assert.True(Plugin.CheckFilesystem(Fs));

            var LongName = new LinuxFilesystem();
            LongName.FsSize = Fs.FsSize;
            LongName.Fs.Root.Items.Add(new FFile(new string('x', 32), 0, 0, 0x1A4, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(LongName));

            var Symlink = new LinuxFilesystem();
            Symlink.FsSize = Fs.FsSize;
            Symlink.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "hello.txt"));
            Assert.False(Plugin.CheckFilesystem(Symlink));

            var Device = new LinuxFilesystem();
            Device.FsSize = Fs.FsSize;
            Device.Fs.Root.Items.Add(new FChar("dev", 0, 0, 0x1A4) { Major = 1, Minor = 3 });
            Assert.False(Plugin.CheckFilesystem(Device));

            var VolumeName = new LinuxFilesystem();
            VolumeName.FsSize = Fs.FsSize;
            VolumeName.SetFilesystemOption("hfs", "name", new string('v', 28));
            Assert.False(Plugin.CheckFilesystem(VolumeName));
        }

        [Fact]
        public void Hfs_StoreViaPipeline()
        {
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "nyafs_hfs_pipeline.img");
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                var Fs = SampleTree(20);
                Fs.FsSize = 4L * 1024 * 1024;
                Proc.SetFs(Fs);

                Proc.Process(Parser.ParseScript("t", new[]
                {
                    "set ramfs hfs.name PIPEVOL",
                    "store \"" + Path + "\" ramfs hfs"
                }));

                var Data = File.ReadAllBytes(Path);
                Assert.True(HfsReader.IsHfs(Data));
                var Name = Encoding.ASCII.GetString(Data, 1024 + 37, Data[1024 + 36]);
                Assert.Equal("PIPEVOL", Name);

                var Reader = new HfsReader(Data);
                Assert.Equal(Pattern(40000), Reader.Read("/big.bin"));
                Assert.Equal("aaa\n", Encoding.ASCII.GetString(Reader.Read("/src/a.txt")));
            }
            finally
            {
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
                if (File.Exists(Path))
                    File.Delete(Path);
            }
        }

        private static void CopyDirectory(HfsReader Source, string Path, FDir Target)
        {
            foreach (var Entry in Source.ReadDir(Path))
            {
                string ChildPath = (Path == "/") ? Entry.ShortName : Path + "/" + Entry.ShortName;
                if (Entry.NodeType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory)
                {
                    var Dir = new FDir(ChildPath, 0, 0, 0x1ED);
                    Target.Items.Add(Dir);
                    CopyDirectory(Source, ChildPath, Dir);
                }
                else
                    Target.Items.Add(new FFile(ChildPath, 0, 0, 0x1A4,
                        Source.Read(ChildPath) ?? Array.Empty<byte>()));
            }
        }

        [Fact]
        public void Hfs_WriterRebuildsRealFixture()
        {
            var Fixture = ReadFixture("hfs_sample.img.gz");
            if (Fixture == null)
                return;

            var Source = new HfsReader(Fixture);
            var Fs = new LinuxFilesystem();
            CopyDirectory(Source, "/", Fs.Fs.Root);
            Fs.FsSize = Fixture.Length;

            string Name = Encoding.ASCII.GetString(Fixture, 1024 + 37, Fixture[1024 + 36]);
            var Builder = new HfsFsBuilder(Fs.FsSize, Name);
            NyaFs.ImageFormat.Elements.Fs.Writer.BaseFsWriter.Populate(Builder, Fs);
            var Data = Builder.GetFilesystemImage();

            var Reader = new HfsReader(Data);
            var Expected = Source.ReadDir("/");
            var Actual = Reader.ReadDir("/");
            Assert.Equal(Expected.Length, Actual.Length);
            foreach (var Entry in Expected)
            {
                Assert.Contains(Actual, E => E.ShortName == Entry.ShortName);
                if (Entry.NodeType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory)
                    continue;

                Assert.Equal(Source.Read("/" + Entry.ShortName),
                    Reader.Read("/" + Entry.ShortName));
            }

            Assert.Equal("aaa\n", Encoding.ASCII.GetString(Reader.Read("/src/a.txt")));
            Assert.Equal("bbb\n", Encoding.ASCII.GetString(Reader.Read("/src/b.txt")));
            Assert.Equal(40000, Reader.Read("/big.bin").Length);
        }

        private static void CheckMdb(byte[] Data)
        {
            Assert.Equal(0x4244, Be16(Data, 1024));
            int BlockSize = (int)Be32(Data, 1024 + 20);
            int Blocks = Be16(Data, 1024 + 18);
            int AlBlSt = Be16(Data, 1024 + 28);
            Assert.InRange(BlockSize, 512, 65536);
            Assert.True(Blocks > 0);
            Assert.Equal(3, Be16(Data, 1024 + 14)); // drVBMSt
            Assert.True(AlBlSt >= 4);
            Assert.Equal(0x0100, Be16(Data, 1024 + 10));

            int CatalogSize = (int)Be32(Data, 1024 + 146);
            int ExtentsSize = (int)Be32(Data, 1024 + 130);
            Assert.True(CatalogSize >= 512);
            Assert.True(ExtentsSize >= 512);
            Assert.True(Be16(Data, 1024 + 152) > 0); // catalog extent count
            Assert.True(Be16(Data, 1024 + 136) > 0); // extents extent count

            // Free block count plus the used blocks must cover the volume.
            Assert.True(Be16(Data, 1024 + 34) <= Blocks);
        }

        private static ushort Be16(byte[] Data, int Offset) =>
            (ushort)((Data[Offset] << 8) | Data[Offset + 1]);

        private static uint Be32(byte[] Data, int Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
            ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];
    }
}
