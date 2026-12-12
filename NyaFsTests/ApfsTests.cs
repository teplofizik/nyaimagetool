using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.Filesystem.Apfs;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Types;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;

namespace NyaFsTests
{
    public class ApfsTests
    {
        private const long TestSize = 1L << 20;

        private static byte[] ReadFixture(string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "apfs", Name);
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

        /// <summary>Optionally dump generated images for external apfsck runs.</summary>
        private static void MaybeDump(byte[] Data, string Name)
        {
            var Dir = Environment.GetEnvironmentVariable("NYA_APFS_DUMP");
            if (string.IsNullOrEmpty(Dir))
                return;

            Directory.CreateDirectory(Dir);
            File.WriteAllBytes(System.IO.Path.Combine(Dir, Name), Data);
        }

        private static byte[] Build(LinuxFilesystem Fs, string Label = "NYATEST")
        {
            var Builder = new ApfsFsBuilder(Fs.FsSize, Label);
            return Builder.GetFilesystemImage();
        }

        private static NyaFs.ImageFormat.Plugins.Base.FilesystemPlugin CreatePlugin() =>
            new NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins.ApfsFilesystemPlugin();

        // ------------------------------------------------------------- fixtures

        [Fact]
        public void Apfs_ReadMkapfsFixture1M()
        {
            var Data = ReadFixture("apfs-empty-1m.img.gz");
            if (Data == null)
                return;

            Assert.True(ApfsReader.IsApfs(Data));
            var Reader = new ApfsReader(Data);
            Assert.Equal(4096, Reader.BlockSizeValue);
            Assert.Equal(256UL, Reader.BlockCountValue);
            Assert.Equal("NYATEST", Reader.VolumeName);
            Assert.Equal(2UL, Reader.RootInode);
            Assert.Equal(3UL, Reader.PrivateDirInode);
            Assert.True(Reader.HasPrivateDir);
            Assert.Equal(2, Reader.InodeCount);
            Assert.Equal(2, Reader.DirectoryEntryCount);

            var Root = Reader.ReadDir("/");
            Assert.Contains(Root, E => (E.Path == "/root") && (E.NodeType == FilesystemItemType.Directory));
            Assert.Contains(Root, E => (E.Path == "/private-dir") && (E.NodeType == FilesystemItemType.Directory));
            Assert.Empty(Reader.ReadDir("/root"));
            Assert.Empty(Reader.ReadDir("/private-dir"));
            Assert.Null(Reader.Read("/root"));
            Assert.Null(Reader.ReadLink("/root"));

            Assert.True(Reader.TryGetRootFsItem(out uint User, out uint Group, out uint Mode));
            Assert.Equal(0u, User);
            Assert.Equal(0u, Group);
            Assert.Equal(0x1EDu, Mode);
            Assert.Equal("apfs:2", Reader.GetDirectoryIdentity("/"));
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Apfs_ReadMkapfsFixture4M()
        {
            var Data = ReadFixture("apfs-empty-4m.img.gz");
            if (Data == null)
                return;

            Assert.True(ApfsReader.IsApfs(Data));
            var Reader = new ApfsReader(Data);
            Assert.Equal(1024UL, Reader.BlockCountValue);
            Assert.Equal("APFS4M", Reader.VolumeName);
            Assert.Equal(2, Reader.ReadDir("/").Length);
            Assert.Equal(2, Reader.InodeCount);
            Assert.True(Reader.IsComplete);
        }

        // --------------------------------------------------------------- writer

        [Fact]
        public void Apfs_WriterEmptyContainer()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = ApfsFsBuilder.MinimumBytes;

            var Builder = new ApfsFsBuilder(Fs.FsSize, "TESTVOL");
            Assert.True(Builder.CheckFilesystem(Fs));

            var Data = Build(Fs, "TESTVOL");
            MaybeDump(Data, "empty.img");
            Assert.Equal(ApfsFsBuilder.MinimumBytes, Data.LongLength);
            Assert.True(ApfsReader.IsApfs(Data));
            Assert.Equal("NXSB", Encoding.ASCII.GetString(Data, 0x20, 4));
            Assert.Equal("APSB", Encoding.ASCII.GetString(Data, 63 * 4096 + 0x20, 4));

            var Reader = new ApfsReader(Data);
            Assert.Equal(4096, Reader.BlockSizeValue);
            Assert.Equal(128UL, Reader.BlockCountValue);
            Assert.Equal("TESTVOL", Reader.VolumeName);
            Assert.True(Reader.HasPrivateDir);
            Assert.Equal(2, Reader.InodeCount);
            Assert.Equal(2, Reader.ReadDir("/").Length);
            Assert.True(Reader.TryGetRootFsItem(out uint User, out uint Group, out uint Mode));
            Assert.Equal(0u, User);
            Assert.Equal(0u, Group);
            Assert.Equal(0x1EDu, Mode);
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Apfs_WriterAutoSize()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 0;

            var Data = Build(Fs, "AUTO");
            Assert.True(Data.LongLength >= ApfsFsBuilder.MinimumBytes);
            Assert.Equal(0, Data.LongLength % 4096);
            Assert.True(ApfsReader.IsApfs(Data));
            Assert.Equal("AUTO", new ApfsReader(Data).VolumeName);
        }

        [Fact]
        public void Apfs_WriterLargerContainer()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 4L << 20;

            var Data = Build(Fs, "FOUR");
            MaybeDump(Data, "four.img");
            Assert.Equal(4L << 20, Data.LongLength);
            var Reader = new ApfsReader(Data);
            Assert.Equal(1024UL, Reader.BlockCountValue);
            Assert.Equal("FOUR", Reader.VolumeName);
            Assert.Equal(2, Reader.ReadDir("/").Length);
            Assert.True(Reader.IsComplete);
        }

        // ----------------------------------------------------------- rejections

        [Fact]
        public void Apfs_WriterRejectsTooSmall()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 256 * 1024;
            Assert.False(new ApfsFsBuilder(Fs.FsSize, "SMALL").CheckFilesystem(Fs));

            var Plugin = CreatePlugin();
            Fs.FsSize = 300 * 1024;
            Assert.False(Plugin.CheckFilesystem(Fs));
        }

        [Fact]
        public void Apfs_WriterRejectsBadLabel()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;

            Assert.False(new ApfsFsBuilder(Fs.FsSize, new string('L', 256)).CheckFilesystem(Fs));
            Assert.False(new ApfsFsBuilder(Fs.FsSize, "bad\0label").CheckFilesystem(Fs));
        }

        [Fact]
        public void Apfs_WriterRejectsContent()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;
            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("not supported yet")));
            Assert.False(new ApfsFsBuilder(Fs.FsSize, "VOL").CheckFilesystem(Fs));

            var WithDir = new LinuxFilesystem();
            WithDir.FsSize = TestSize;
            WithDir.Fs.Root.Items.Add(new FDir("sub", 0, 0, 0x1ED));
            Assert.False(new ApfsFsBuilder(WithDir.FsSize, "VOL").CheckFilesystem(WithDir));
        }

        // ------------------------------------------------------------- plugins

        [Fact]
        public void Apfs_PluginStorePipeline()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;

            var Plugin = CreatePlugin();
            Assert.Equal(FsType.Apfs, Plugin.FsType);
            Assert.Equal("apfs", Plugin.Format);
            Assert.Equal("APFS", Plugin.DisplayName);
            Assert.Contains("apple-apfs", Plugin.Aliases);
            Assert.True(Plugin.SupportRead);
            Assert.True(Plugin.SupportWrite);
            Assert.True(Plugin.CheckFilesystem(Fs));

            Assert.True(Plugin.TryApplyOption(Fs, "name", "MYVOL", out string Error));
            Assert.Equal("MYVOL", Fs.GetFilesystemOption("apfs", "name"));
            Assert.False(Plugin.TryApplyOption(Fs, "bogus", "x", out Error));
            Assert.Contains("bogus", Error);

            var Writer = Plugin.GetFilesystemWriter(Fs);
            Assert.NotNull(Writer);
            Writer.WriteFs(Fs);

            var Image = Writer.RawStream;
            Assert.NotNull(Image);
            MaybeDump(Image, "store.img");
            Assert.True(ApfsReader.IsApfs(Image));
            Assert.Equal("MYVOL", new ApfsReader(Image).VolumeName);

            var Reader = Plugin.GetFilesystemReader(Image);
            var Loaded = new LinuxFilesystem();
            Reader.ReadToFs(Loaded);
            Assert.Equal(FsType.Apfs, Loaded.FilesystemType);
        }

        [Fact]
        public void Apfs_PluginDetectFromFixture()
        {
            var Data = ReadFixture("apfs-empty-1m.img.gz");
            if (Data == null)
                return;

            var Plugin = FilesystemDetector.DetectFilesystemPlugin(Data);
            Assert.NotNull(Plugin);
            Assert.Equal(FsType.Apfs, Plugin.FsType);
            Assert.Equal("APFS", FilesystemDetector.GetFilesystemType(FsType.Apfs));

            var Loaded = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Data).ReadToFs(Loaded);
            Assert.Equal(FsType.Apfs, Loaded.FilesystemType);
            Assert.Contains(Loaded.Fs.Root.Items, I => I.ShortFilename == "private-dir");
        }
    }
}
