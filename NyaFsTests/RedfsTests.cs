using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFs.Processor.Scripting.Commands;
using NyaFsMcuFs;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class RedfsTests
    {
        private const int ImageSize = 16 * 1024 * 1024;
        private const int BlockSize = 4096;

        private static byte[] GzFixture(string Name)
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "redfs", Name);
            Assert.True(System.IO.File.Exists(Path), "Missing fixture " + Path);
            using var Stream = System.IO.File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static byte[] FillPattern(int Length, int Mul, int Add)
        {
            byte[] B = new byte[Length];
            for (int I = 0; I < Length; I++)
                B[I] = (byte)((I * Mul + Add * (I >> 8) + 1) & 255);
            return B;
        }

        private static RedfsImage.Entry Find(RedfsImage Image, string Path) =>
            Image.Entries.Single(E => E.Path == Path);

        private static void AssertFixtureImage(RedfsImage Image)
        {
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(BlockSize, Image.BlockSize);
            Assert.Equal(4096, Image.BlockCount);
            Assert.Equal(ImageSize, Image.TotalSize);
            Assert.Equal(300u, Image.InodeCount);
            Assert.Equal(5u, Image.Version);
            Assert.Equal(1024, Image.SectorSize);
            Assert.Equal(10, Image.SectorSizeP2);
            Assert.Equal(12, Image.NameMax);
            Assert.Equal(4, Image.DirectPointers);
            Assert.Equal(32, Image.IndirectPointers);
            Assert.Equal(0x3F, Image.Flags);
            Assert.Equal((ushort)0, Image.FeaturesIncompat);
            Assert.Equal((ushort)RedfsImage.FeatureSymlink, Image.FeaturesReadOnly);
            Assert.True(Image.ImapInline);
            Assert.Equal(0u, Image.ImapNodeCount);
            Assert.Equal(3, Image.InodeTableStart);
            Assert.Equal(603u, Image.FirstAllocableBlock);
            Assert.Equal(26u, Image.FreeInodes);
            Assert.NotEqual(DateTime.MinValue, Image.RootModified);
            Assert.Equal(0u, Image.RootUser);
            Assert.Equal(0u, Image.RootGroup);
            Assert.Equal(0x1FFu, Image.RootMode);
            Assert.Equal(274, Image.Entries.Length);
            Assert.Equal(3, Image.Entries.Count(E => E.IsDirectory));
            Assert.Equal(2, Image.Entries.Count(E => E.IsSymLink));
            Assert.Equal(269, Image.Entries.Count(E => !E.IsDirectory && !E.IsSymLink));
        }

        [Fact]
        public void Parses_Real_Reliance_Edge_Fixture()
        {
            byte[] Data = GzFixture("redfs-sample.bin.gz");
            Assert.Equal(ImageSize, Data.Length);

            var Image = RedfsImage.TryParse(Data);
            AssertFixtureImage(Image);
            Assert.True(Image.ActiveMetarootSequence > 3);
            Assert.NotEmpty(Image.UsedBlockNumbers);

            var Reader = new RedfsReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal(ImageSize, Reader.TotalSize);
            Assert.True(Reader.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0u, U);
            Assert.Equal(0u, G);
            Assert.Equal(0x1FFu, M);

            Assert.Equal(FillPattern(5000, 37, 5), Reader.Read("big.bin"));
            Assert.Equal(FillPattern(100, 1, 0), Reader.Read("config.bin"));
            Assert.Empty(Reader.Read("empty.txt"));
            Assert.Equal("Hello Reliance!\n", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
            Assert.Equal(FillPattern(300000, 11, 3), Reader.Read("huge.bin"));
            Assert.Equal(new byte[] { 1, 2, 3, 0, 0, 0 }, Reader.Read("zeros.bin"));
            Assert.Equal("nested file\n", Encoding.ASCII.GetString(Reader.Read("sub/nested.txt")));
            Assert.Equal(FillPattern(1000, 13, 7), Reader.Read("sub/deep/leaf.bin"));
            for (int I = 0; I < 260; I++)
                Assert.Equal($"file {I:D3}\n", Encoding.ASCII.GetString(Reader.Read($"many/f{(I % 1000):D3}.txt")));

            Assert.Equal("sub/nested.txt", Reader.ReadLink("link.txt"));
            Assert.Equal("sub/nested.txt", Reader.ReadLink("link2.txt"));
            Assert.Null(Reader.Read("link.txt"));
            Assert.Null(Reader.ReadLink("hello.txt"));
            Assert.Null(Reader.ReadDevice("hello.txt"));
            Assert.Null(Reader.Read("gone.txt"));
            Assert.Null(Reader.Read("deleted.txt"));
            Assert.Null(Reader.Read("sub/missing"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(11, Root.Length);
            Assert.Contains(Root, E => E.Path == "many" && E.NodeType == FilesystemItemType.Directory);
            Assert.Contains(Root, E => E.Path == "sub" && E.NodeType == FilesystemItemType.Directory);
            Assert.Contains(Root, E => E.Path == "link.txt" && E.NodeType == FilesystemItemType.SymLink);
            Assert.Contains(Root, E => E.Path == "hello.txt" && E.Size == 16);
            Assert.Contains(Root, E => E.Path == "big.bin" && E.Size == 5000);
            Assert.All(Root, E =>
            {
                Assert.Equal(0u, E.User);
                Assert.Equal(0u, E.Group);
                Assert.Equal(0x1FFu, E.Mode);
                Assert.NotEqual(DateTime.MinValue, E.Modified);
            });
            var Hard = Root.Single(E => E.Path == "hello.txt");
            var Hard2 = Root.Single(E => E.Path == "hard.txt");
            Assert.Equal(2u, Hard.LinkCount);
            Assert.Equal(2u, Hard2.LinkCount);
            Assert.Equal(Hard.InodeId, Hard2.InodeId);

            Assert.Equal(2, Reader.ReadDir("sub").Length);
            Assert.Single(Reader.ReadDir("sub/deep"));
            Assert.Equal(260, Reader.ReadDir("many").Length);
            Assert.Empty(Reader.ReadDir("hello.txt"));
            Assert.Empty(Reader.ReadDir("missing"));

            var Plugin = new RedfsFilesystemPlugin();
            Assert.Equal("redfs", Plugin.Format);
            Assert.True(Plugin.SupportRead);
            Assert.True(Plugin.SupportWrite);
            Assert.Contains("reliance-edge", Plugin.Aliases);
            Assert.Contains("redfs", Plugin.Aliases);
            Assert.Contains(Plugin.Options, O => O.Name == "inodes");
            Assert.Contains(Plugin.Options, O => O.Name == "sector-size");
            Assert.False(string.IsNullOrWhiteSpace(Plugin.Description));
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[4096])));
        }

        [Fact]
        public void Parses_Official_Empty_Reliance_Edge_Fixture()
        {
            byte[] Data = GzFixture("redfs-empty.bin.gz");
            Assert.Equal(ImageSize, Data.Length);

            var Image = RedfsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(4096, Image.BlockCount);
            Assert.Equal(32u, Image.InodeCount);
            Assert.Equal(1024, Image.SectorSize);
            Assert.True(Image.ImapInline);
            Assert.Equal(67u, Image.FirstAllocableBlock);
            Assert.Empty(Image.Entries);
            Assert.Equal(31u, Image.FreeInodes);
            Assert.Equal(0x1FFu, Image.RootMode);

            var Reader = new RedfsReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Empty(Reader.ReadDir("/"));
            Assert.Null(Reader.Read("anything"));
            Assert.True(Reader.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0x1FFu, M);

            var Plugin = new RedfsFilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));
        }

        [Fact]
        public void Writer_Empty_Image_Has_Canonical_Layout()
        {
            byte[] Built = new RedfsBuilder(ImageSize, 32, 1024).GetFilesystemImage();
            Assert.Equal(ImageSize, Built.Length);
            var Image = RedfsImage.TryParse(Built);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(4096, Image.BlockCount);
            Assert.Equal(32u, Image.InodeCount);
            Assert.Equal(1024, Image.SectorSize);
            Assert.True(Image.ImapInline);
            Assert.Equal(67u, Image.FirstAllocableBlock);
            Assert.Empty(Image.Entries);
            Assert.Equal(31u, Image.FreeInodes);

            var NonZero = new List<int>();
            for (int B = 0; B < 4096; B++)
                if (Built.Skip(B * BlockSize).Take(BlockSize).Any(X => X != 0))
                    NonZero.Add(B);
            Assert.Equal(new[] { 0, 1, 2, 3 }, NonZero.ToArray());
        }

        [Fact]
        public void Writer_RoundTrips_Real_Fixture_Through_Store()
        {
            byte[] Fixture = GzFixture("redfs-sample.bin.gz");
            string Temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs-redfs-" + Guid.NewGuid().ToString("N") + ".bin");
            string Out = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs-redfs-out-" + Guid.NewGuid().ToString("N") + ".bin");
            File.WriteAllBytes(Temp, Fixture);

            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new RedfsFilesystemPlugin());
                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Temp + "\"" }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("redfs", Fs.FilesystemFormat);
                Assert.Equal(ImageSize, Fs.FsSize);
                Assert.Equal("300", Fs.GetFilesystemOption("redfs", "inodes"));
                Assert.Equal("1024", Fs.GetFilesystemOption("redfs", "sector-size"));

                var Result = new Store().Get(new ScriptArgs(1, new[] { Out, "ramfs", "redfs" })).Exec(Proc);
                Assert.Equal(ScriptStepStatus.Ok, Result.Status);

                byte[] Built = File.ReadAllBytes(Out);
                Assert.Equal(ImageSize, Built.Length);
                var Image = RedfsImage.TryParse(Built);
                AssertFixtureImage(Image);
                Assert.Equal(Image.RootMode, Fs.Fs.Root.Mode);

                var Reader = new RedfsReader(Built);
                Assert.Equal(FillPattern(300000, 11, 3), Reader.Read("huge.bin"));
                Assert.Equal(FillPattern(5000, 37, 5), Reader.Read("big.bin"));
                Assert.Equal("nested file\n", Encoding.ASCII.GetString(Reader.Read("sub/nested.txt")));
                Assert.Equal("sub/nested.txt", Reader.ReadLink("link.txt"));
                Assert.Equal("sub/nested.txt", Reader.ReadLink("link2.txt"));
                Assert.Equal(new byte[] { 1, 2, 3, 0, 0, 0 }, Reader.Read("zeros.bin"));
                Assert.Equal("Hello Reliance!\n", Encoding.ASCII.GetString(Reader.Read("hard.txt")));
                var Root = Reader.ReadDir("/");
                var Hello = Root.Single(E => E.Path == "hello.txt");
                var Hard = Root.Single(E => E.Path == "hard.txt");
                Assert.Equal(2u, Hello.LinkCount);
                Assert.Equal(Hello.InodeId, Hard.InodeId);
                Assert.NotEqual(DateTime.MinValue, Hello.Modified);
                Assert.Null(Reader.Read("gone.txt"));
            }
            finally
            {
                if (File.Exists(Temp)) File.Delete(Temp);
                if (File.Exists(Out)) File.Delete(Out);
            }
        }

        [Fact]
        public void Parses_External_Imap_512Byte_Block_Fixture()
        {
            byte[] Data = GzFixture("redfs-external-512.bin.gz");
            Assert.Equal(2 * 1024 * 1024, Data.Length);
            var Image = RedfsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(512, Image.BlockSize);
            Assert.Equal(4096, Image.BlockCount);
            Assert.Equal(512, Image.SectorSize);
            Assert.Equal(300u, Image.InodeCount);
            Assert.False(Image.ImapInline);
            Assert.Equal(2u, Image.ImapNodeCount);
            Assert.Equal(7, Image.InodeTableStart);
            Assert.Equal(607u, Image.FirstAllocableBlock);
            Assert.Equal(272, Image.Entries.Length);
            Assert.Equal(3, Image.Entries.Count(E => E.IsDirectory));
            Assert.Equal(1, Image.Entries.Count(E => E.IsSymLink));
            Assert.Equal(27u, Image.FreeInodes);

            var Reader = new RedfsReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal(FillPattern(5000, 37, 5), Reader.Read("big.bin"));
            Assert.Equal(FillPattern(300000, 11, 3), Reader.Read("huge.bin"));
            Assert.Equal("sub/nested.txt", Reader.ReadLink("link.txt"));
            Assert.Equal(260, Reader.ReadDir("many").Length);
        }

        [Fact]
        public void Parses_Oracle_Mutated_Cow_Fixture()
        {
            byte[] Data = GzFixture("redfs-mutated.bin.gz");
            Assert.Equal(ImageSize, Data.Length);
            var Image = RedfsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(276, Image.Entries.Length);
            Assert.Equal(24u, Image.FreeInodes);
            Assert.Equal(0, Image.ActiveMetarootIndex);
            Assert.Equal("written by oracle\n",
                Encoding.ASCII.GetString(Image.Entries.Single(E => E.Path == "newdir/moved.txt").Content));
            Assert.Equal(0x1A4u, Image.Entries.Single(E => E.Path == "newdir/moved.txt").Mode);
            Assert.Equal(0x1EDu, Image.Entries.Single(E => E.Path == "newdir").Mode);
            var Reader = new RedfsReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal("written by oracle\n", Encoding.ASCII.GetString(Reader.Read("newdir/moved.txt")));
            Assert.Null(Reader.Read("oracle.txt"));
            Assert.Equal(FillPattern(5000, 37, 5), Reader.Read("big.bin"));
            Assert.Equal("sub/nested.txt", Reader.ReadLink("link2.txt"));
        }

        [Fact]
        public void Writer_Builds_Auto_And_Explicit_Trees()
        {
            var Builder = new RedfsBuilder(4 * 1024 * 1024, 64, 512);
            Builder.Directory("/", 0, 0, 0x1ED);
            Builder.Directory("/sub", 1234, 5678, 0x1ED);
            Builder.Directory("/sub/dir", 1234, 5678, 0x1ED);
            Builder.File("/sub/dir/empty", Array.Empty<byte>(), 1234, 5678, 0x1A4);
            Builder.File("/sub/dir/zeros", new byte[] { 1, 2, 0, 0, 0 }, 10, 20, 0x1A4);
            Builder.File("/sub/dir/name", FillPattern(20000, 3, 7), 10, 20, 0x1A4);
            Builder.File("/123456789012", Encoding.ASCII.GetBytes("max name"), 0, 0, 0x1A4);
            Builder.SymLink("/lnk", "sub/dir/name", 0, 0, 0x1FF);
            Builder.HardLink("/sub/dir/hard", "/sub/dir/name", 10, 20, 0x1A4);
            var T1 = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            var T2 = new DateTime(2021, 2, 3, 4, 5, 6, DateTimeKind.Utc);
            ((IFilesystemTimeBuilder)Builder).SetItemTimes("/sub/dir/name", T1, T2);

            byte[] Built = Builder.GetFilesystemImage();
            Assert.Equal(4 * 1024 * 1024, Built.Length);
            var Image = RedfsImage.TryParse(Built);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(64u, Image.InodeCount);
            Assert.Equal(512, Image.SectorSize);
            Assert.True(Image.ImapInline);
            Assert.Equal(8, Image.Entries.Length);
            Assert.Equal("max name", Encoding.ASCII.GetString(Find(Image, "123456789012").Content));
            Assert.Equal(new byte[] { 1, 2, 0, 0, 0 }, Find(Image, "sub/dir/zeros").Content);
            Assert.Equal(FillPattern(20000, 3, 7), Find(Image, "sub/dir/name").Content);
            Assert.Empty(Find(Image, "sub/dir/empty").Content);
            Assert.Equal(FillPattern(20000, 3, 7), Find(Image, "sub/dir/hard").Content);
            Assert.Equal(1234u, Find(Image, "sub").User);
            Assert.Equal(5678u, Find(Image, "sub").Group);
            Assert.Equal(0x1EDu, Find(Image, "sub").Mode);
            Assert.Equal(0x1A4u, Find(Image, "sub/dir/name").Mode);
            Assert.Equal(T2, Find(Image, "sub/dir/name").Modified);
            Assert.Equal(T2, Find(Image, "sub/dir/hard").Modified);
            Assert.Equal("sub/dir/name", Find(Image, "lnk").Target);
            Assert.Equal("sub/dir/name", BuiltImageTarget(Built, "lnk"));
            var A = Find(Image, "sub/dir/name");
            var B = Find(Image, "sub/dir/hard");
            Assert.Equal(A.InodeNumber, B.InodeNumber);
            Assert.Equal(2u, A.LinkCount);
            Assert.Equal(2u, B.LinkCount);

            var Reader = new RedfsReader(Built);
            Assert.Equal(20000, Reader.Read("sub/dir/name").Length);
            Assert.Equal("sub/dir/name", Reader.ReadLink("lnk"));
            var Dir = Reader.ReadDir("sub/dir");
            Assert.Equal(4, Dir.Length);
            var Hard = Dir.Single(E => E.Path == "sub/dir/hard");
            var Name = Dir.Single(E => E.Path == "sub/dir/name");
            Assert.Equal(Name.InodeId, Hard.InodeId);
            Assert.Equal(2u, Hard.LinkCount);
            Assert.Equal(T2, Name.Modified);

            // Auto-sized image.
            var Auto = new RedfsBuilder(0, 0, 512);
            Auto.Directory("/", 0, 0, 0x1ED);
            Auto.File("/hello.txt", Encoding.ASCII.GetBytes("auto size"), 1, 2, 0x1A4);
            Auto.File("/sub.bin", FillPattern(6000, 5, 9), 0, 0, 0x1A4);
            byte[] AutoBytes = Auto.GetFilesystemImage();
            Assert.Equal(0, AutoBytes.Length % BlockSize);
            Assert.True(AutoBytes.Length >= 5 * BlockSize);
            var AutoImage = RedfsImage.TryParse(AutoBytes);
            Assert.NotNull(AutoImage);
            Assert.True(AutoImage.Complete);
            Assert.Equal(2, AutoImage.Entries.Length);
            Assert.Equal("auto size", Encoding.ASCII.GetString(AutoImage.Entries.Single(E => E.Path == "hello.txt").Content));
            Assert.Equal(FillPattern(6000, 5, 9), AutoImage.Entries.Single(E => E.Path == "sub.bin").Content);
            Assert.True(AutoImage.ImapInline);
        }

        private static string BuiltImageTarget(byte[] Data, string Path)
        {
            var Image = RedfsImage.TryParse(Data);
            return Image.Entries.Single(E => E.Path == Path).Target;
        }

        [Fact]
        public void Writer_Rejects_Invalid_Tree_And_Options()
        {
            var Long = new RedfsBuilder(4 * 1024 * 1024, 64, 512);
            Long.File("/1234567890123", new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Long.GetFilesystemImage());

            var Dot = new RedfsBuilder(4 * 1024 * 1024, 64, 512);
            Dot.File("/.", new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Dot.GetFilesystemImage());

            var Dup = new RedfsBuilder(4 * 1024 * 1024, 64, 512);
            Dup.File("/a", new byte[] { 1 }, 0, 0, 0x1A4);
            Dup.File("/a", new byte[] { 2 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Dup.GetFilesystemImage());

            var Device = new RedfsBuilder(4 * 1024 * 1024, 64, 512);
            Device.Block("/dev", 8, 1, 0, 0, 0x600);
            Assert.Throws<InvalidOperationException>(() => Device.GetFilesystemImage());

            var Fifo = new RedfsBuilder(4 * 1024 * 1024, 64, 512);
            Fifo.Fifo("/fifo", 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Fifo.GetFilesystemImage());

            var Socket = new RedfsBuilder(4 * 1024 * 1024, 64, 512);
            Socket.Socket("/sock", 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Socket.GetFilesystemImage());

            var TooFew = new RedfsBuilder(4 * 1024 * 1024, 1, 512);
            TooFew.File("/a", new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => TooFew.GetFilesystemImage());

            var TooSmall = new RedfsBuilder(4096, 2, 512);
            TooSmall.File("/a", FillPattern(20000, 1, 0), 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => TooSmall.GetFilesystemImage());

            Assert.Throws<InvalidOperationException>(() =>
                new RedfsBuilder(1000, 0, 512).GetFilesystemImage());
            Assert.Throws<InvalidOperationException>(() =>
                new RedfsBuilder(4096 * 4, 0, 100).GetFilesystemImage());
            Assert.Throws<InvalidOperationException>(() =>
                new RedfsBuilder(4096 * 4, 0, 500).GetFilesystemImage());
            Assert.Throws<InvalidOperationException>(() =>
                new RedfsBuilder(4096 * 4, 0, 8192).GetFilesystemImage());
        }

        [Fact]
        public void Reader_Handles_Damaged_Metadata_And_Plain_Data()
        {
            var Builder = new RedfsBuilder(4 * 1024 * 1024, 16, 512);
            Builder.File("/a", Encoding.ASCII.GetBytes("hello"), 0, 0, 0x1A4);
            Builder.File("/b", FillPattern(5000, 7, 3), 0, 0, 0x1A4);
            byte[] Good = Builder.GetFilesystemImage();
            var GoodImage = RedfsImage.TryParse(Good);
            Assert.NotNull(GoodImage);
            Assert.True(GoodImage.Complete);
            Assert.Equal(16u, GoodImage.InodeCount);
            Assert.Equal(35u, GoodImage.FirstAllocableBlock);

            Assert.Null(RedfsImage.TryParse(Good.Take(Good.Length - 1).ToArray()));
            Assert.Null(RedfsImage.TryParse(new byte[4096]));
            byte[] BadMaster = (byte[])Good.Clone();
            BadMaster[5] ^= 0xFF;
            Assert.Null(RedfsImage.TryParse(BadMaster));

            byte[] BadMetaRoots = (byte[])Good.Clone();
            BadMetaRoots[1 * BlockSize + 45] ^= 0xFF;
            BadMetaRoots[2 * BlockSize + 45] ^= 0xFF;
            Assert.Null(RedfsImage.TryParse(BadMetaRoots));

            // Corrupt file "a" inode block (copy 0 at block 5).
            byte[] BadInode = (byte[])Good.Clone();
            BadInode[5 * BlockSize + 4] ^= 0xFF;
            var InodeImage = RedfsImage.TryParse(BadInode);
            Assert.NotNull(InodeImage);
            Assert.False(InodeImage.Complete);
            Assert.DoesNotContain(InodeImage.Entries, E => E.Path == "a");
            Assert.Contains(InodeImage.Entries, E => E.Path == "b");

            // Corrupt the root directory data block (first allocated block 35).
            byte[] BadDir = (byte[])Good.Clone();
            BadDir[35 * BlockSize + 4] ^= 0xFF;
            var DirImage = RedfsImage.TryParse(BadDir);
            Assert.NotNull(DirImage);
            Assert.False(DirImage.Complete);
            Assert.Empty(DirImage.Entries);

            // File data blocks are not CRC protected. Corrupting a data byte
            // changes content but leaves metadata parsing complete.
            byte[] ChangedData = (byte[])Good.Clone();
            // blocks: 35 root dir, 36 a data, 37/38 b data
            ChangedData[37 * BlockSize] ^= 0xFF;
            var DataImage = RedfsImage.TryParse(ChangedData);
            Assert.NotNull(DataImage);
            Assert.True(DataImage.Complete);
            Assert.NotEqual(FillPattern(5000, 7, 3),
                DataImage.Entries.Single(E => E.Path == "b").Content);
        }
    }
}
