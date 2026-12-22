using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAncientFs;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using FLink = NyaFs.Filesystem.Universal.Items.SymLink;

namespace NyaFsTests
{
    public class Nilfs2Tests
    {
        private static byte[] Fixture(string Name)
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "nilfs2", Name);
            Assert.True(System.IO.File.Exists(Path), "Missing fixture " + Path);
            using var Stream = System.IO.File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        [Fact]
        public void Plugin_Aliases_ReserveNilfsForVersion1()
        {
            var Plugin = new Nilfs2FilesystemPlugin();
            Assert.Equal("nilfs2", Plugin.Format);
            Assert.Contains("nilfs2", Plugin.Aliases);
            Assert.Contains("nilfs-2", Plugin.Aliases);
            Assert.Contains("linux-nilfs2", Plugin.Aliases);
            Assert.DoesNotContain("nilfs", Plugin.Aliases);
        }

        [Fact]
        public void Reader_ReadsRealMkfsFixtures_BlockSizes4096And1024()
        {
            foreach (var Item in new[] { ("nilfs2-mkfs.img.gz", 4096, 16 * 1024 * 1024L, "TESTVOL"),
                                         ("nilfs2-mkfs-1k.img.gz", 1024, 16 * 1024 * 1024L, "NILFS1K") })
            {
                byte[] Data = Fixture(Item.Item1);
                Assert.True(Nilfs2Reader.IsNilfs2(Data));
                Assert.False(Nilfs2Reader.IsNilfs2(new byte[Data.Length]));
                var R = new Nilfs2Reader(Data);
                Assert.True(R.IsComplete);
                Assert.Equal(Item.Item2, R.BlockSizeBytes);
                Assert.Equal(Item.Item3, R.VolumeBytes);
                Assert.Equal(Item.Item4, R.VolumeName);
                Assert.True(R.IsValidState);
                Assert.Equal(1uL, R.CheckpointNumber);
                Assert.Empty(R.ReadDir("/"));
                Assert.True(R.TryGetRootFsItem(out uint U, out uint G, out uint M));
                Assert.Equal(0u, U);
                Assert.Equal(0u, G);
                Assert.Equal(0x1EDu, M);
            }
        }

        private static byte[] Pattern(int Length, int Mul = 37, int Add = 11) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * Mul + Add) & 0xFF)).ToArray();

        private static readonly byte[] FixedUuid = new byte[]
        {
            0x00, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77,
            0x88, 0x99, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF
        };

        private static readonly DateTime RootTime = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        private static readonly DateTime HelloTime = new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc);

        private static LinuxFilesystem WriterTree(long FsSize = 8L * 1024 * 1024, string BlockSize = "4096", string Bps = "32")
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = FsSize;
            Fs.SetFilesystemOption("nilfs2", "uuid", "00112233-4455-6677-8899-aabbccddeeff");
            Fs.SetFilesystemOption("nilfs2", "label", "NYATEST");
            Fs.SetFilesystemOption("nilfs2", "block-size", BlockSize);
            Fs.SetFilesystemOption("nilfs2", "blocks-per-segment", Bps);
            Fs.Fs.Root.User = 1;
            Fs.Fs.Root.Group = 2;
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Created = RootTime;
            Fs.Fs.Root.Modified = RootTime;

            var Hello = new FFile("hello.txt", 123, 456, 0x1A4, Encoding.UTF8.GetBytes("hello nilfs2\n"));
            Hello.Created = HelloTime;
            Hello.Modified = HelloTime;
            Fs.Fs.Root.Items.Add(Hello);
            Fs.Fs.Root.Items.Add(new FFile("empty.bin", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("six.bin", 0, 0, 0x1A4, Pattern(6 * 4096)));
            Fs.Fs.Root.Items.Add(new FFile("seven.bin", 0, 0, 0x1A4, Pattern(7 * 4096 + 13)));
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, Pattern(400000)));
            Fs.Fs.Root.Items.Add(new FFile("caf\u00E9.txt", 0, 0, 0x1A4, Encoding.UTF8.GetBytes("utf8\n")));
            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "sub/nested.txt"));
            var Sub = new FDir("sub", 3, 4, 0x1ED);
            Sub.Created = RootTime;
            Sub.Modified = RootTime;
            Sub.Items.Add(new FFile("nested.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("nested\n")));
            var Deep = new FDir("deep", 0, 0, 0x1ED);
            Deep.Items.Add(new FFile("deep.bin", 0, 0, 0x1A4, Pattern(1000, 13, 5)));
            Sub.Items.Add(Deep);
            Fs.Fs.Root.Items.Add(Sub);
            var Many = new FDir("many", 0, 0, 0x1ED);
            for (int I = 0; I < 80; I++)
                Many.Items.Add(new FFile("long-name-" + I.ToString("D3") + "-" + new string('x', 70),
                    0, 0, 0x1A4, new byte[] { (byte)I }));
            Fs.Fs.Root.Items.Add(Many);
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Char("tmpdev", 0, 0, 0x1B6) { Major = 1, Minor = 3 });
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Block("blkdev", 0, 0, 0x1B6) { Major = 8, Minor = 1 });
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Fifo("pipe", 0, 0, 0x1A4));
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Socket("sock", 0, 0, 0x1A4));
            Fs.Fs.Root.Items.Add(new FFile("hard1.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("hardlink\n")) { HardlinkId = 42 });
            Fs.Fs.Root.Items.Add(new FFile("hard2.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("ignored\n")) { HardlinkId = 42 });
            return Fs;
        }

        [Fact]
        public void Writer_RoundtripsFullTree_WithBTreeFilesDirsSpecialFilesAndHardlinks()
        {
            var Plugin = new Nilfs2FilesystemPlugin();
            var Fs = WriterTree();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.NotNull(Image);

            Assert.Equal(8 * 1024 * 1024, Image.Length);
            Assert.True(Nilfs2Reader.IsNilfs2(Image));
            Assert.True(Plugin.DetectFilesystem(new ImageData(Image)));
            var R = new Nilfs2Reader(Image);
            Assert.True(R.IsComplete);
            Assert.Equal(8 * 1024 * 1024L, R.VolumeBytes);
            Assert.Equal(4096, R.BlockSizeBytes);
            Assert.Equal("NYATEST", R.VolumeName);
            Assert.Equal(FixedUuid, R.UuidBytes);
            Assert.True(R.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(1u, U);
            Assert.Equal(2u, G);
            Assert.Equal(0x1EDu, M);
            var Root = R.ReadDir("/");
            Assert.Equal(15, Root.Length);
            var Hello = Root.Single(E => E.ShortName == "hello.txt");
            Assert.Equal(123u, Hello.User);
            Assert.Equal(456u, Hello.Group);
            Assert.Equal(0x1A4u, Hello.Mode);
            Assert.Equal(HelloTime, Hello.Modified);
            Assert.Equal("hello nilfs2\n", Encoding.UTF8.GetString(R.Read("hello.txt")));
            Assert.Empty(R.Read("empty.bin"));
            Assert.Equal(Pattern(6 * 4096), R.Read("six.bin"));
            Assert.Equal(Pattern(7 * 4096 + 13), R.Read("seven.bin"));
            Assert.Equal(Pattern(400000), R.Read("big.bin"));
            Assert.Equal("utf8\n", Encoding.UTF8.GetString(R.Read("caf\u00E9.txt")));
            Assert.Equal("sub/nested.txt", R.ReadLink("link"));
            Assert.Equal("nested\n", Encoding.UTF8.GetString(R.Read("sub/nested.txt")));
            Assert.Equal(Pattern(1000, 13, 5), R.Read("sub/deep/deep.bin"));
            Assert.Equal(80, R.ReadDir("many").Length);
            for (int I = 0; I < 80; I += 17)
            {
                string Name = "many/long-name-" + I.ToString("D3") + "-" + new string('x', 70);
                Assert.Equal(new byte[] { (byte)I }, R.Read(Name));
            }
            Assert.Equal(new byte[] { 79 }, R.Read("many/long-name-079-" + new string('x', 70)));
            var CharDev = R.ReadDevice("tmpdev");
            Assert.NotNull(CharDev);
            Assert.Equal(1u, CharDev.Major);
            Assert.Equal(3u, CharDev.Minor);
            var BlkDev = R.ReadDevice("blkdev");
            Assert.NotNull(BlkDev);
            Assert.Equal(8u, BlkDev.Major);
            Assert.Equal(1u, BlkDev.Minor);
            Assert.Contains(Root, E => E.ShortName == "pipe" && E.NodeType == FilesystemItemType.Fifo);
            Assert.Contains(Root, E => E.ShortName == "sock" && E.NodeType == FilesystemItemType.Socket);
            var Hard1 = Root.Single(E => E.ShortName == "hard1.txt");
            var Hard2 = Root.Single(E => E.ShortName == "hard2.txt");
            Assert.Equal(Hard1.InodeId, Hard2.InodeId);
            Assert.Equal(2u, Hard1.LinkCount);
            Assert.Equal("hardlink\n", Encoding.UTF8.GetString(R.Read("hard1.txt")));
            Assert.Equal("hardlink\n", Encoding.UTF8.GetString(R.Read("hard2.txt")));
            Assert.True(R.IsComplete);

            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(Pattern(400000),
                ((FFile)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "big.bin")).Content);
            var ImpHard1 = Imported.Fs.Root.Items.Single(I => I.ShortFilename == "hard1.txt");
            var ImpHard2 = Imported.Fs.Root.Items.Single(I => I.ShortFilename == "hard2.txt");
            Assert.NotNull(ImpHard1.HardlinkId);
            Assert.Equal(ImpHard1.HardlinkId, ImpHard2.HardlinkId);
        }

        [Fact]
        public void Reader_ReadsIndependentFixture_WithBTreeFilesDirectoriesSymlinksAndHardlinks()
        {
            byte[] Data = Fixture("nilfs2-sample.img.gz");
            Assert.Equal(8 * 1024 * 1024, Data.Length);
            Assert.True(Nilfs2Reader.IsNilfs2(Data));
            var Plugin = new Nilfs2FilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));
            var R = new Nilfs2Reader(Data);
            Assert.True(R.IsComplete);
            Assert.Equal(8 * 1024 * 1024L, R.VolumeBytes);
            Assert.Equal(4096, R.BlockSizeBytes);
            Assert.Equal("NILFS2FIX", R.VolumeName);
            Assert.Equal(FixedUuid, R.UuidBytes);
            Assert.Equal(63uL, R.NSegments);
            Assert.Equal(32u, R.BlocksPerSegment);
            Assert.Equal(1uL, R.CheckpointNumber);
            Assert.Equal(1120uL, R.LastPseg);
            Assert.Equal(35uL, R.LastSeq);
            Assert.Equal(864uL, R.FreeBlocksCount);
            Assert.True(R.IsValidState);
            Assert.True(R.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(1u, U);
            Assert.Equal(2u, G);
            Assert.Equal(0x1EDu, M);
            Assert.Equal("nilfs2:2", R.GetDirectoryIdentity("/"));
            var Root = R.ReadDir("/");
            Assert.Equal(16, Root.Length);
            var Hello = Root.Single(E => E.ShortName == "hello.txt");
            Assert.Equal(123u, Hello.User);
            Assert.Equal(456u, Hello.Group);
            Assert.Equal(0x1A4u, Hello.Mode);
            Assert.Equal(new DateTime(2020, 9, 13, 12, 26, 40, DateTimeKind.Utc), Hello.Modified);
            Assert.Equal("Hello from independent NILFS2 fixture!\n",
                Encoding.UTF8.GetString(R.Read("hello.txt")));
            Assert.Empty(R.Read("empty.bin"));
            Assert.Equal(Enumerable.Range(0, 1234).Select(I => (byte)((I * 37 + 11) & 0xFF)), R.Read("small.bin"));
            Assert.Equal(Enumerable.Range(0, 7 * 4096 + 13).Select(I => (byte)((I * 37 + 11) & 0xFF)),
                R.Read("seven.bin"));
            Assert.Equal(Enumerable.Range(0, 300000).Select(I => (byte)((I * 13 + 5) & 0xFF)), R.Read("big.bin"));
            Assert.Equal(Enumerable.Range(0, 3_500_000).Select(I => (byte)((I * 29 + 7) & 0xFF)),
                R.Read("huge.bin"));
            Assert.Equal("utf8\n", Encoding.UTF8.GetString(R.Read("caf\u00E9.txt")));
            Assert.Equal("sub/nested.txt", R.ReadLink("link"));
            Assert.Equal("nested\n", Encoding.UTF8.GetString(R.Read("sub/nested.txt")));
            Assert.Equal(Enumerable.Range(0, 1000).Select(I => (byte)((I * 13 + 5) & 0xFF)),
                R.Read("sub/deep/deep.bin"));
            Assert.Equal(80, R.ReadDir("many").Length);
            for (int I = 0; I < 80; I += 11)
            {
                string Name = "many/long-name-" + I.ToString("D3") + "-" + new string('x', 70);
                Assert.Equal(new byte[] { (byte)I }, R.Read(Name));
            }
            Assert.Equal(new byte[] { 79 }, R.Read("many/long-name-079-" + new string('x', 70)));
            var CharDev = R.ReadDevice("tmpdev");
            Assert.Equal(1u, CharDev.Major);
            Assert.Equal(3u, CharDev.Minor);
            var BlkDev = R.ReadDevice("blkdev");
            Assert.Equal(8u, BlkDev.Major);
            Assert.Equal(1u, BlkDev.Minor);
            Assert.Contains(Root, E => E.ShortName == "pipe" && E.NodeType == FilesystemItemType.Fifo);
            Assert.Contains(Root, E => E.ShortName == "sock" && E.NodeType == FilesystemItemType.Socket);
            var Hard1 = Root.Single(E => E.ShortName == "hard1.txt");
            var Hard2 = Root.Single(E => E.ShortName == "hard2.txt");
            Assert.Equal(Hard1.InodeId, Hard2.InodeId);
            Assert.Equal(2u, Hard1.LinkCount);
            Assert.Equal("hardlink fixture\n", Encoding.UTF8.GetString(R.Read("hard1.txt")));
            Assert.Equal("hardlink fixture\n", Encoding.UTF8.GetString(R.Read("hard2.txt")));
            Assert.True(R.IsComplete);

            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Data).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(3_500_000,
                ((FFile)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "huge.bin")).Content.Length);
            var ImpHard1 = Imported.Fs.Root.Items.Single(I => I.ShortFilename == "hard1.txt");
            var ImpHard2 = Imported.Fs.Root.Items.Single(I => I.ShortFilename == "hard2.txt");
            Assert.NotNull(ImpHard1.HardlinkId);
            Assert.Equal(ImpHard1.HardlinkId, ImpHard2.HardlinkId);
        }

        [Fact]
        public void Writer_SupportsBlockSizes1024And2048_AndAutoSizeEmptyVolume()
        {
            var Plugin = new Nilfs2FilesystemPlugin();
            foreach (var Cfg in new[] { ("1024", "64", 8L * 1024 * 1024), ("2048", "64", 8L * 1024 * 1024) })
            {
                var Fs = WriterTree(Cfg.Item3, Cfg.Item1, Cfg.Item2);
                Assert.True(Plugin.CheckFilesystem(Fs));
                var Writer = Plugin.GetFilesystemWriter(Fs);
                Writer.WriteFs(Fs);
                byte[] Image = Writer.RawStream;
                Assert.Equal(Cfg.Item3, Image.Length);

                var R = new Nilfs2Reader(Image);
                Assert.True(R.IsComplete);
                Assert.Equal(Int32.Parse(Cfg.Item1), R.BlockSizeBytes);
                Assert.Equal(Int32.Parse(Cfg.Item2), (int)R.BlocksPerSegment);
                Assert.Equal("NYATEST", R.VolumeName);
                Assert.Equal(FixedUuid, R.UuidBytes);
                Assert.Equal("hello nilfs2\n", Encoding.UTF8.GetString(R.Read("hello.txt")));
                Assert.Equal(Pattern(400000), R.Read("big.bin"));
                Assert.Equal("sub/nested.txt", R.ReadLink("link"));
                Assert.Equal(Pattern(1000, 13, 5), R.Read("sub/deep/deep.bin"));
                Assert.Equal(80, R.ReadDir("many").Length);
                Assert.Equal(2u, R.ReadDir("/").Single(E => E.ShortName == "hard1.txt").LinkCount);
                Assert.True(R.IsComplete);
            }

            // Auto-size volume with minimal content and no explicit geometry.
            var Auto = new LinuxFilesystem();
            Auto.Fs.Root.Items.Add(new FFile("auto.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("auto\n")));
            Assert.True(Plugin.CheckFilesystem(Auto));
            var AutoWriter = Plugin.GetFilesystemWriter(Auto);
            AutoWriter.WriteFs(Auto);
            byte[] AutoImage = AutoWriter.RawStream;
            Assert.True(AutoImage.Length >= 1024 * 1024);
            Assert.Equal(0, AutoImage.Length % 4096);
            var AutoR = new Nilfs2Reader(AutoImage);
            Assert.True(AutoR.IsComplete);
            Assert.Equal("auto\n", Encoding.ASCII.GetString(AutoR.Read("auto.txt")));
            Assert.Equal(16, AutoR.UuidBytes.Length);

            // Empty volume must still contain a valid root directory.
            var Empty = new LinuxFilesystem();
            Empty.FsSize = 4L * 1024 * 1024;
            Assert.True(Plugin.CheckFilesystem(Empty));
            var EmptyWriter = Plugin.GetFilesystemWriter(Empty);
            EmptyWriter.WriteFs(Empty);
            var EmptyR = new Nilfs2Reader(EmptyWriter.RawStream);
            Assert.True(EmptyR.IsComplete);
            Assert.Empty(EmptyR.ReadDir("/"));
        }

        [Fact]
        public void Writer_SupportsLargeFileWithLevel3BTree()
        {
            byte[] Content = new byte[4_100_000];
            for (int I = 0; I < Content.Length; I++)
                Content[I] = (byte)((I * 29 + 7) & 0xFF);
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 16L * 1024 * 1024;
            Fs.SetFilesystemOption("nilfs2", "block-size", "4096");
            Fs.SetFilesystemOption("nilfs2", "blocks-per-segment", "128");
            Fs.Fs.Root.Items.Add(new FFile("huge.bin", 0, 0, 0x1A4, Content));
            var Plugin = new Nilfs2FilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;

            var R = new Nilfs2Reader(Image);
            Assert.True(R.IsComplete);
            Assert.Equal(Content, R.Read("huge.bin"));
        }

        [Fact]
        public void Writer_RejectsInvalidInputNamesTypesXattrsAndSizes()
        {
            var Plugin = new Nilfs2FilesystemPlugin();
            LinuxFilesystem Fs;

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.Fs.Root.Items.Add(new FFile("same", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("same", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Plugin.CheckFilesystem(Fs));

            foreach (string Bad in new[] { ".", "..", "bad\0name" })
            {
                Fs = new LinuxFilesystem();
                Fs.FsSize = 4 * 1024 * 1024;
                Fs.Fs.Root.Items.Add(new FFile(Bad, 0, 0, 0x1A4, Array.Empty<byte>()));
                Assert.False(Plugin.CheckFilesystem(Fs));
            }

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.Fs.Root.Items.Add(new FFile(new string('a', 256), 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Plugin.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            var WithXattr = new FFile("x", 0, 0, 0x1A4, Array.Empty<byte>());
            WithXattr.Xattrs["user.test"] = new byte[] { 1, 2, 3 };
            Fs.Fs.Root.Items.Add(WithXattr);
            Assert.False(Plugin.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, ""));
            Assert.False(Plugin.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, new string('t', 512 * 1024 + 1)));
            Assert.False(Plugin.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.SetFilesystemOption("nilfs2", "uuid", "not-a-uuid");
            Assert.False(Plugin.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4096;
            Assert.False(Plugin.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 1001;
            Assert.False(Plugin.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.SetFilesystemOption("nilfs2", "block-size", "8192");
            Assert.False(Plugin.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.SetFilesystemOption("nilfs2", "blocks-per-segment", "24");
            Assert.False(Plugin.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.SetFilesystemOption("nilfs2", "label", new string('L', 81));
            Assert.False(Plugin.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.Fs.Root.Items.Add(new FFile(new string('d', 200), 0, 0, 0x1A4, Array.Empty<byte>()));
            var Deep = Fs.Fs.Root;
            for (int I = 0; I < 70; I++)
            {
                var Dir = new FDir(new string('d', 200), 0, 0, 0x1ED);
                Deep.Items.Add(Dir);
                Deep = Dir;
            }
            Assert.False(Plugin.CheckFilesystem(Fs));
        }

        [Fact]
        public void Reader_HandlesInvalidImagesSecondarySuperblockAndCorruptRoot()
        {
            byte[] Good = Fixture("nilfs2-sample.img.gz");
            Assert.Throws<InvalidOperationException>(() => new Nilfs2Reader(Array.Empty<byte>()));
            Assert.Throws<InvalidOperationException>(() => new Nilfs2Reader(new byte[8192]));
            Assert.False(Nilfs2Reader.IsNilfs2(new byte[4096]));

            // Corrupt the primary superblock: the secondary copy still opens the same volume.
            byte[] PrimaryBad = (byte[])Good.Clone();
            PrimaryBad[Nilfs2Format.SuperblockOffset + 16] ^= 0x5A;
            Assert.True(Nilfs2Reader.IsNilfs2(PrimaryBad));
            var P = new Nilfs2Reader(PrimaryBad);
            Assert.Equal("NILFS2FIX", P.VolumeName);
            Assert.Equal("nested\n", Encoding.UTF8.GetString(P.Read("sub/nested.txt")));

            // Corrupt both superblock copies: not a NILFS2 image anymore.
            byte[] NoSb = (byte[])Good.Clone();
            NoSb[Nilfs2Format.SuperblockOffset + 16] ^= 0x5A;
            NoSb[NoSb.Length - 4096 + 16] ^= 0x5A;
            Assert.False(Nilfs2Reader.IsNilfs2(NoSb));
            Assert.Throws<InvalidOperationException>(() => new Nilfs2Reader(NoSb));

            // Corrupt final segment summary checksum: no fallback super root exists.
            byte[] BadLog = (byte[])Good.Clone();
            BadLog[1120 * 4096 + 0] ^= 0xFF;
            Assert.True(Nilfs2Reader.IsNilfs2(BadLog));
            Assert.Throws<InvalidOperationException>(() => new Nilfs2Reader(BadLog));

            // Corrupt the root directory block (block 2): volume loads but reports incompleteness.
            byte[] BadDir = (byte[])Good.Clone();
            BadDir[2 * 4096 + 8] ^= 0xFF;
            var DirReader = new Nilfs2Reader(BadDir);
            Assert.False(DirReader.IsComplete);
            Assert.Empty(DirReader.ReadDir("/"));

            // Truncated image: rejected as not a complete volume.
            byte[] Truncated = Good.Take(Good.Length - 4096).ToArray();
            Assert.False(Nilfs2Reader.IsNilfs2(Truncated));
            Assert.Throws<InvalidOperationException>(() => new Nilfs2Reader(Truncated));
        }

        [Fact]
        public void Pipeline_InspectsAndLoadsNilfs2()
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new Nilfs2FilesystemPlugin());
            byte[] Data = Fixture("nilfs2-sample.img.gz");
            var Root = new ImageInspector(Proc.Plugins).Inspect("nilfs2.img", Data, "nilfs2.img");
            Assert.Equal("nilfs2", Root.Format);
            var Blob = new BaseImageBlob();
            Assert.True(new ImagePipeline(Proc.Plugins, Blob).Load(Data, "nilfs2.img"));
            var Fs = Blob.GetFilesystem();
            Assert.NotNull(Fs);
            Assert.Equal("nilfs2", Fs.FilesystemFormat);
            Assert.Equal("Hello from independent NILFS2 fixture!\n",
                Encoding.UTF8.GetString(((FFile)Fs.GetElement("hello.txt")).Content));
            Assert.Equal("sub/nested.txt", ((FLink)Fs.GetElement("link")).Target);
        }
    }
}







