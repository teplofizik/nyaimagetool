using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFs.Processor.Scripting.Commands;
using NyaFsMcuFs;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class XipfsTests
    {
        private const int ImageSize = 64 * 4096;
        private const int EraseSize = 4096;
        private const int BlockSize = 512;
        private const string LongName = "nnnnnnnnnnnnnnnnnnnnnnnnnnn.txt";
        private const string UtfName = "\u043f\u0440\u0438\u0432\u0435\u0442.txt";

        private static byte[] GzFixture(string Name)
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "xipfs", Name);
            Assert.True(System.IO.File.Exists(Path), "Missing fixture " + Path);
            using var Stream = System.IO.File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static byte[] Fixture() => GzFixture("xipfs-sample.bin.gz");

        private static byte[] FillPattern(int Length, int Mul, int Add)
        {
            byte[] B = new byte[Length];
            for (int I = 0; I < Length; I++)
                B[I] = (byte)((I * Mul + Add * (I >> 8) + 1) & 255);
            return B;
        }

        private static XipfsImage.Entry Find(XipfsImage Image, string Path) =>
            Image.Entries.Single(E => E.Path == Path);

        [Fact]
        public void Parses_Original_NuttX_Xipfs_Fixture()
        {
            byte[] Data = Fixture();
            Assert.Equal(ImageSize, Data.Length);

            var Image = XipfsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(BlockSize, Image.BlockSize);
            Assert.Equal(EraseSize, Image.EraseSize);
            Assert.Equal(64, Image.TotalBlocks);
            Assert.Equal(2u, Image.MetaStartOffset);
            Assert.Equal(4u, Image.MetaBlockCount);
            Assert.Equal(6, Image.DataStartBlock);
            Assert.Equal(58, Image.DataBlockCount);
            Assert.Equal(8, Image.EntriesPerBlock);
            Assert.Equal(56, Image.MaxEntries);
            Assert.Equal(4u, Image.GenerationCount);
            Assert.Equal(0u, Image.SelectedSlot);
            Assert.Equal(49u, Image.SelectedSequence);
            Assert.False(Image.SuperblockFromCopyB);
            Assert.Equal(44, Image.Entries.Length);
            Assert.Equal(40, Image.Entries.Count(E => !E.IsDirectory));
            Assert.Equal(4, Image.Entries.Count(E => E.IsDirectory));
            Assert.All(Image.Entries, E =>
            {
                Assert.Equal(0x16Du, E.Mode);
                Assert.Equal(0u, E.Mode & 0x92u);
                Assert.InRange(E.StartBlock, 0u, 63u);
            });
            Assert.DoesNotContain(Image.Entries, E => E.Path == "gone.txt");
            Assert.DoesNotContain(Image.Entries, E => E.Path == "tempdir");

            var Reader = new XipfsReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal(ImageSize, Reader.TotalSize);
            Assert.True(Reader.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0u, U);
            Assert.Equal(0u, G);
            Assert.Equal(0x16Du, M);

            Assert.Equal("Hello XIPFS!\n", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
            Assert.Equal("Hello XIPFS!\n", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Empty(Reader.Read("empty.bin"));
            Assert.Equal(new byte[] { 1, 2, 3, 0, 0, 0, 0, 0 }, Reader.Read("trail.bin"));
            Assert.Equal(FillPattern(100, 1, 0), Reader.Read("config.bin"));
            Assert.Equal(FillPattern(5000, 37, 5), Reader.Read("big.bin"));
            Assert.Equal(FillPattern(9000, 11, 3), Reader.Read("huge.bin"));
            Assert.Equal("31-byte name\n", Encoding.ASCII.GetString(Reader.Read(LongName)));
            Assert.Equal("utf8 content\n", Encoding.UTF8.GetString(Reader.Read(UtfName)));
            Assert.Equal("nested\n", Encoding.ASCII.GetString(Reader.Read("dir1/nested.txt")));
            Assert.Equal(FillPattern(1000, 13, 7), Reader.Read("dir1/deep/leaf.bin"));
            for (int I = 0; I < 30; I++)
                Assert.Equal($"file {I:D3}\n",
                    Encoding.ASCII.GetString(Reader.Read($"many/f{I:D3}.txt")));
            Assert.Null(Reader.Read("gone.txt"));
            Assert.Null(Reader.Read("tempdir"));
            Assert.Null(Reader.Read("HELLO.TXT"));
            Assert.Null(Reader.Read("dir1"));
            Assert.Null(Reader.ReadLink("hello.txt"));
            Assert.Null(Reader.ReadDevice("hello.txt"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(11, Root.Length);
            Assert.Contains(Root, E => E.Path == "hello.txt" && E.Size == 13);
            Assert.Contains(Root, E => E.Path == "empty.bin" && E.Size == 0);
            Assert.Contains(Root, E => E.Path == "big.bin" && E.Size == 5000);
            Assert.Contains(Root, E => E.Path == "dir1" && E.NodeType == FilesystemItemType.Directory);
            Assert.Contains(Root, E => E.Path == "empty_dir" && E.NodeType == FilesystemItemType.Directory);
            Assert.Contains(Root, E => E.Path == "many" && E.NodeType == FilesystemItemType.Directory);
            Assert.All(Root, E =>
            {
                Assert.Equal(0u, E.User);
                Assert.Equal(0u, E.Group);
                Assert.Equal(0x16Du, E.Mode);
                Assert.Equal(DateTime.MinValue, E.Modified);
            });
            Assert.Equal(2, Reader.ReadDir("dir1").Length);
            Assert.Single(Reader.ReadDir("dir1/deep"));
            Assert.Empty(Reader.ReadDir("empty_dir"));
            Assert.Equal(30, Reader.ReadDir("many").Length);
            Assert.Empty(Reader.ReadDir("hello.txt"));
            Assert.Empty(Reader.ReadDir("missing"));

            var Repeat = Find(Image, "big.bin");
            Assert.Equal(11u, Repeat.StartBlock);
            Assert.Equal(2u, Repeat.BlockCount);
            Assert.Equal(5000u, Repeat.Size);
            var Huge = Find(Image, "huge.bin");
            Assert.Equal(3u, Huge.BlockCount);
            Assert.Equal(9000u, Huge.Size);
            var Empty = Find(Image, "empty.bin");
            Assert.Equal(0u, Empty.Size);
            Assert.Equal(1u, Empty.BlockCount);

            var Plugin = new XipfsFilesystemPlugin();
            Assert.Equal("xipfs", Plugin.Format);
            Assert.True(Plugin.SupportRead);
            Assert.True(Plugin.SupportWrite);
            Assert.Contains("xipfs", Plugin.Aliases);
            Assert.Contains("nuttx-xipfs", Plugin.Aliases);
            Assert.False(string.IsNullOrWhiteSpace(Plugin.Description));
            Assert.Equal(3, Plugin.Options.Length);
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[512])));
            Assert.False(Plugin.DetectFilesystem(new ImageData(Encoding.ASCII.GetBytes("XIPF"))));
        }

        [Fact]
        public void Crc32_Uses_NuttX_Initialization()
        {
            byte[] Vector = Encoding.ASCII.GetBytes("123456789");
            Assert.Equal(0x2DFD2D88u, XipfsImage.Crc32(Vector, 0, Vector.Length));
        }

        [Fact]
        public void Falls_Back_To_Superblock_CopyB_And_Previous_Generation()
        {
            byte[] Sample = Fixture();

            byte[] BadA = (byte[])Sample.Clone();
            BadA[0] ^= 0xFF;
            var ImageB = XipfsImage.TryParse(BadA);
            Assert.NotNull(ImageB);
            Assert.True(ImageB.Complete);
            Assert.True(ImageB.SuperblockFromCopyB);
            Assert.Equal(49u, ImageB.SelectedSequence);
            Assert.Equal(44, ImageB.Entries.Length);
            Assert.Equal("Hello XIPFS!\n",
                Encoding.ASCII.GetString(new XipfsReader(BadA).Read("hello.txt")));

            // Corrupt the active generation (seq 49, slot 0). Mount must pick
            // seq 48 in slot 3, which still has gone.txt (deleted in seq 49).
            byte[] BadActive = (byte[])Sample.Clone();
            BadActive[((int)XipfsImage.MetaStart + 0) * EraseSize + BlockSize + 17] ^= 0xFF;
            var Prev = XipfsImage.TryParse(BadActive);
            Assert.NotNull(Prev);
            Assert.True(Prev.Complete);
            Assert.Equal(3u, Prev.GenerationCount);
            Assert.Equal(3u, Prev.SelectedSlot);
            Assert.Equal(48u, Prev.SelectedSequence);
            Assert.Equal(45, Prev.Entries.Length);
            Assert.Contains(Prev.Entries, E => E.Path == "gone.txt");
            Assert.Equal("deleted later\n",
                Encoding.ASCII.GetString(new XipfsReader(BadActive).Read("gone.txt")));
        }

        [Fact]
        public void Writer_RoundTrips_Fixture_Through_Store()
        {
            byte[] Official = Fixture();
            string Temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs-xipfs-" + Guid.NewGuid().ToString("N") + ".bin");
            string Out = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs-xipfs-out-" + Guid.NewGuid().ToString("N") + ".bin");
            File.WriteAllBytes(Temp, Official);
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new XipfsFilesystemPlugin());
                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Temp + "\"" }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("xipfs", Fs.FilesystemFormat);
                Assert.Equal(ImageSize, Fs.FsSize);
                Assert.Equal("512", Fs.GetFilesystemOption("xipfs", "block-size"));
                Assert.Equal("4096", Fs.GetFilesystemOption("xipfs", "erase-size"));
                Assert.Equal("64", Fs.GetFilesystemOption("xipfs", "blocks"));
                var Result = new Store().Get(new ScriptArgs(1, new[] { Out, "ramfs", "xipfs" })).Exec(Proc);
                Assert.Equal(ScriptStepStatus.Ok, Result.Status);
                byte[] Built = File.ReadAllBytes(Out);
                Assert.Equal(ImageSize, Built.Length);

                var Image = XipfsImage.TryParse(Built);
                Assert.NotNull(Image);
                Assert.True(Image.Complete);
                Assert.Equal(BlockSize, Image.BlockSize);
                Assert.Equal(EraseSize, Image.EraseSize);
                Assert.Equal(64, Image.TotalBlocks);
                Assert.Equal(2u, Image.GenerationCount);
                Assert.Equal(2u, Image.SelectedSequence);
                Assert.Equal(1u, Image.SelectedSlot);
                Assert.Equal(44, Image.Entries.Length);
                Assert.Equal(40, Image.Entries.Count(E => !E.IsDirectory));
                Assert.Equal(4, Image.Entries.Count(E => E.IsDirectory));
                Assert.All(Image.Entries, E => Assert.Equal(0x16Du, E.Mode));
                var Reader = new XipfsReader(Built);
                Assert.Equal(FillPattern(5000, 37, 5), Reader.Read("big.bin"));
                Assert.Equal(FillPattern(9000, 11, 3), Reader.Read("huge.bin"));
                Assert.Equal("Hello XIPFS!\n", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
                Assert.Empty(Reader.Read("empty.bin"));
                Assert.Equal("utf8 content\n", Encoding.UTF8.GetString(Reader.Read(UtfName)));
                Assert.Equal("31-byte name\n", Encoding.ASCII.GetString(Reader.Read(LongName)));
                Assert.Equal(30, Reader.ReadDir("many").Length);
                Assert.Null(Reader.Read("gone.txt"));
            }
            finally
            {
                if (File.Exists(Temp)) File.Delete(Temp);
                if (File.Exists(Out)) File.Delete(Out);
            }
        }

        [Fact]
        public void Writer_Builds_Multi_Block_Metadata_And_Minimal_Empty_Images()
        {
            var Builder = new XipfsBuilder(0, 256, 4096, 32);
            Builder.Directory("/", 0, 0, 0x1ED);
            Builder.Directory("/dir", 0, 0, 0x1ED);
            Builder.Directory("/dir/deep", 0, 0, 0x1ED);
            Builder.Directory("/void", 0, 0, 0x1ED);
            Builder.File("/hello.txt", Encoding.ASCII.GetBytes("Hello new XIPFS\n"), 0, 0, 0x1A4);
            Builder.File("/empty", Array.Empty<byte>(), 0, 0, 0x180);
            Builder.File("/dir/comp.txt", FillPattern(5000, 37, 5), 0, 0, 0x1A4);
            Builder.File("/dir/deep/leaf.bin", FillPattern(1000, 13, 7), 0, 0, 0x1A4);
            Builder.Directory("/many", 0, 0, 0x1ED);
            for (int I = 0; I < 20; I++)
                Builder.File($"/many/f{I:D3}.txt",
                    Encoding.ASCII.GetBytes($"file {I:D3}\n"), 0, 0, 0x1A4);
            byte[] Built = Builder.GetFilesystemImage();
            Assert.Equal(32 * 4096, Built.Length);

            var Image = XipfsImage.TryParse(Built);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(256, Image.BlockSize);
            Assert.Equal(4096, Image.EraseSize);
            Assert.Equal(32, Image.TotalBlocks);
            Assert.Equal(4, Image.EntriesPerBlock);
            Assert.Equal(60, Image.MaxEntries);
            Assert.Equal(28, Image.Entries.Length);
            Assert.Equal(24, Image.Entries.Count(E => !E.IsDirectory));
            Assert.Equal(4, Image.Entries.Count(E => E.IsDirectory));
            Assert.Equal(2u, Image.GenerationCount);
            Assert.Equal(2u, Image.SelectedSequence);
            Assert.Equal(1u, Image.SelectedSlot);
            Assert.All(Image.Entries, E => Assert.Equal(0x16Du, E.Mode));

            var Reader = new XipfsReader(Built);
            Assert.Equal("Hello new XIPFS\n", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
            Assert.Empty(Reader.Read("empty"));
            Assert.Equal(FillPattern(5000, 37, 5), Reader.Read("dir/comp.txt"));
            Assert.Equal(FillPattern(1000, 13, 7), Reader.Read("dir/deep/leaf.bin"));
            for (int I = 0; I < 20; I++)
                Assert.Equal($"file {I:D3}\n",
                    Encoding.ASCII.GetString(Reader.Read($"many/f{I:D3}.txt")));
            Assert.Empty(Reader.ReadDir("void"));
            var EmptyFile = Find(Image, "empty");
            Assert.Equal(0u, EmptyFile.Size);
            Assert.Equal(1u, EmptyFile.BlockCount);
            Assert.InRange(EmptyFile.StartBlock, 6u, 31u);
            var Comp = Find(Image, "dir/comp.txt");
            Assert.Equal(5000u, Comp.Size);
            Assert.Equal(2u, Comp.BlockCount);
            Assert.Equal(Image.Entries.Length, Image.Entries.Select(E => E.Id).Distinct().Count());
            Assert.All(Image.Entries, E => Assert.InRange(E.Id, (ushort)1, (ushort)Image.Entries.Length));

            byte[] Empty = new XipfsBuilder(0, 512, 4096, 7).GetFilesystemImage();
            Assert.Equal(7 * 4096, Empty.Length);
            var EmptyImage = XipfsImage.TryParse(Empty);
            Assert.NotNull(EmptyImage);
            Assert.True(EmptyImage.Complete);
            Assert.Empty(EmptyImage.Entries);
            Assert.Equal(7, EmptyImage.TotalBlocks);
            Assert.Equal(1, EmptyImage.DataBlockCount);
            Assert.Equal(2u, EmptyImage.GenerationCount);
            Assert.Equal(2u, EmptyImage.SelectedSequence);
            Assert.Empty(new XipfsReader(Empty).ReadDir("/"));

            byte[] FromSize = new XipfsBuilder(16 * 4096, 256, 4096, 0).GetFilesystemImage();
            Assert.Equal(16 * 4096, FromSize.Length);
            var SizeImage = XipfsImage.TryParse(FromSize);
            Assert.NotNull(SizeImage);
            Assert.Equal(16, SizeImage.TotalBlocks);
            Assert.Equal(256, SizeImage.BlockSize);
        }

        [Fact]
        public void Writer_Rejects_Invalid_Tree_Geometry_And_Capacity()
        {
            Assert.True(XipfsBuilder.ValidateName("abc", out byte[] Bytes, out _));
            Assert.Equal(3, Bytes.Length);
            Assert.False(XipfsBuilder.ValidateName("", out _, out _));
            Assert.False(XipfsBuilder.ValidateName(".", out _, out _));
            Assert.False(XipfsBuilder.ValidateName("..", out _, out _));
            Assert.False(XipfsBuilder.ValidateName("a/b", out _, out _));
            Assert.False(XipfsBuilder.ValidateName("a\\b", out _, out _));
            Assert.False(XipfsBuilder.ValidateName(new string('x', 32), out _, out _));
            Assert.True(XipfsBuilder.ValidateName(new string('x', 31), out _, out _));

            Assert.False(XipfsBuilder.ValidateGeometry(0, 100, 4096, 0, out _, out _, out _));
            Assert.False(XipfsBuilder.ValidateGeometry(0, 512, 512, 0, out _, out _, out _));
            Assert.False(XipfsBuilder.ValidateGeometry(0, 512, 1000, 0, out _, out _, out _));
            Assert.False(XipfsBuilder.ValidateGeometry(0, 512, 4096, 6, out _, out _, out _));
            Assert.False(XipfsBuilder.ValidateGeometry(1000, 512, 4096, 0, out _, out _, out _));
            Assert.False(XipfsBuilder.ValidateGeometry(0, 512, 4096, 100000, out _, out _, out _));
            Assert.False(XipfsBuilder.ValidateGeometry(16 * 4096, 512, 4096, 17, out _, out _, out _));

            var Link = new XipfsBuilder();
            Link.SymLink("/L", "T", 0, 0, 0x1FF);
            Assert.Throws<InvalidOperationException>(() => Link.GetFilesystemImage());

            var Block = new XipfsBuilder();
            Block.Block("/D", 1, 2, 0, 0, 0x600);
            Assert.Throws<InvalidOperationException>(() => Block.GetFilesystemImage());

            var Char = new XipfsBuilder();
            Char.Char("/C", 1, 2, 0, 0, 0x600);
            Assert.Throws<InvalidOperationException>(() => Char.GetFilesystemImage());

            var Fifo = new XipfsBuilder();
            Fifo.Fifo("/P", 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Fifo.GetFilesystemImage());

            var Socket = new XipfsBuilder();
            Socket.Socket("/S", 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Socket.GetFilesystemImage());

            var Long = new XipfsBuilder();
            Long.File("/" + new string('x', 32), new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Long.GetFilesystemImage());

            var Dot = new XipfsBuilder();
            Dot.File("/..", new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Dot.GetFilesystemImage());

            var Dup = new XipfsBuilder();
            Dup.File("/a", new byte[] { 1 }, 0, 0, 0x1A4);
            Dup.File("/a", new byte[] { 2 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Dup.GetFilesystemImage());

            var Conflict = new XipfsBuilder();
            Conflict.File("/a", new byte[] { 1 }, 0, 0, 0x1A4);
            Conflict.File("/a/b", new byte[] { 2 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Conflict.GetFilesystemImage());

            var EmptyPath = new XipfsBuilder();
            EmptyPath.File("/", new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => EmptyPath.GetFilesystemImage());

            var TooMany = new XipfsBuilder(0, 512, 4096, 7);
            for (int I = 0; I < 57; I++)
                TooMany.File($"/f{I:D3}", Array.Empty<byte>(), 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => TooMany.GetFilesystemImage());

            var NoRoom = new XipfsBuilder(0, 512, 4096, 7);
            NoRoom.File("/a", new byte[] { 1 }, 0, 0, 0x1A4);
            NoRoom.File("/b", new byte[] { 2 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => NoRoom.GetFilesystemImage());
        }

        [Fact]
        public void Reader_Handles_Damaged_Images()
        {
            byte[] Sample = Fixture();
            Assert.Null(XipfsImage.TryParse(null));
            Assert.Null(XipfsImage.TryParse(new byte[10]));
            Assert.Null(XipfsImage.TryParse(Sample.Take(Sample.Length - 10).ToArray()));

            byte[] BadMagic = (byte[])Sample.Clone();
            BadMagic[0] ^= 0xFF;
            BadMagic[EraseSize] ^= 0xFF;
            Assert.Null(XipfsImage.TryParse(BadMagic));

            byte[] BadBothExtent = (byte[])Sample.Clone();
            XipfsImage.WriteU32(BadBothExtent, 32, 59);
            XipfsImage.WriteU32(BadBothExtent, 36, XipfsImage.Crc32(BadBothExtent, 0, 36));
            XipfsImage.WriteU32(BadBothExtent, EraseSize + 32, 59);
            XipfsImage.WriteU32(BadBothExtent, EraseSize + 36,
                XipfsImage.Crc32(BadBothExtent, EraseSize, 36));
            Assert.Null(XipfsImage.TryParse(BadBothExtent));

            byte[] NoGeneration = (byte[])Sample.Clone();
            for (int Slot = 0; Slot < 4; Slot++)
                NoGeneration[((int)XipfsImage.MetaStart + Slot) * EraseSize] ^= 0xFF;
            Assert.Null(XipfsImage.TryParse(NoGeneration));

            // Corrupt an entry in the active generation and recompute its CRC:
            // the generation is still valid, but the invalid extent is dropped
            // and the image is marked incomplete.
            var Builder = new XipfsBuilder(0, 512, 4096, 7);
            Builder.File("/bad.bin", new byte[] { 1, 2, 3 }, 0, 0, 0x1A4);
            byte[] One = Builder.GetFilesystemImage();
            int Base = (int)(XipfsImage.MetaStart + 1) * EraseSize;
            int Body = Base + BlockSize;
            Assert.Equal((ushort)1, XipfsImage.ReadU16(One, Body + 48));
            XipfsImage.WriteU32(One, Body + 36, 1);
            uint Crc = XipfsImage.Crc32Part(One, Base, 12, 0);
            Crc = XipfsImage.Crc32Part(One, Body, BlockSize, Crc);
            XipfsImage.WriteU32(One, Base + 12, Crc);
            var BadEntry = XipfsImage.TryParse(One);
            Assert.NotNull(BadEntry);
            Assert.False(BadEntry.Complete);
            Assert.Empty(BadEntry.Entries);

            // Same idea with an invalid parent id: the entry is orphaned.
            byte[] Orphan = Builder.GetFilesystemImage();
            int OrphanBody = Base + BlockSize;
            XipfsImage.WriteU16(Orphan, OrphanBody + 50, 77);
            uint OCrc = XipfsImage.Crc32Part(Orphan, Base, 12, 0);
            OCrc = XipfsImage.Crc32Part(Orphan, OrphanBody, BlockSize, OCrc);
            XipfsImage.WriteU32(Orphan, Base + 12, OCrc);
            var BadParent = XipfsImage.TryParse(Orphan);
            Assert.NotNull(BadParent);
            Assert.False(BadParent.Complete);
            Assert.Empty(BadParent.Entries);
        }
    }
}
