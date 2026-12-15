using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.Filesystem.Xfs;
using NyaFs.ImageFormat.Elements.Fs;
using System;
using System.IO;
using System.Linq;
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
    public class XfsWriterTests
    {
        private const long TestSize = 32L << 20;

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 37 + 13) & 0xFF)).ToArray();

        private static LinuxFilesystem Tree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;

            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("hello xfs")));
            Fs.Fs.Root.Items.Add(new FFile("empty.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("one.bin", 0, 0, 0x1A4, new byte[] { 0x42 }));
            Fs.Fs.Root.Items.Add(new FFile("block.bin", 0, 0, 0x1A4, Pattern(4096)));
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, Pattern(70000)));

            var Dir = new FDir("dir", 0, 0, 0x1ED);
            Dir.Items.Add(new FFile("dir/a.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("aaa")));
            Dir.Items.Add(new FFile("dir/b.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("bbb")));
            Fs.Fs.Root.Items.Add(Dir);

            var Nested = new FDir("dir/nested", 0, 0, 0x1ED);
            Nested.Items.Add(new FFile("dir/nested/deep.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("deep")));
            Dir.Items.Add(Nested);

            Fs.Fs.Root.Items.Add(new FDir("emptydir", 0, 0, 0x1ED));
            Fs.Fs.Root.Items.Add(new FFile(new string('n', 200), 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("long")));

            return Fs;
        }

        [Fact]
        public void Xfs_WriterRoundTrip()
        {
            var Fs = Tree();
            Fs.FsSize = TestSize;

            var Writer = new XfsWriter(XfsWriter.ImageSize(Fs));
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Data = Writer.RawStream;

            Assert.Equal(TestSize, Data.LongLength);
            Assert.True(XfsReader.IsXfs(Data));

            var Reader = new XfsReader(Data);
            Assert.Equal("hello xfs", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Empty(Reader.Read("/empty.txt"));
            Assert.Equal(new byte[] { 0x42 }, Reader.Read("/one.bin"));
            Assert.Equal(Pattern(4096), Reader.Read("/block.bin"));
            Assert.Equal(Pattern(70000), Reader.Read("/big.bin"));
            Assert.Equal("aaa", Encoding.ASCII.GetString(Reader.Read("/dir/a.txt")));
            Assert.Equal("bbb", Encoding.ASCII.GetString(Reader.Read("/dir/b.txt")));
            Assert.Equal("deep", Encoding.ASCII.GetString(Reader.Read("/dir/nested/deep.txt")));
            Assert.Equal("long", Encoding.ASCII.GetString(
                Reader.Read("/" + new string('n', 200))));

            var Root = Reader.ReadDir("/");
            Assert.Equal(8, Root.Length);
            Assert.Contains(Root, E => E.Path == "hello.txt" && E.NodeType == FilesystemItemType.File);
            Assert.Contains(Root, E => E.Path == "dir" && E.NodeType == FilesystemItemType.Directory);

            Assert.Equal(3, Reader.ReadDir("/dir").Length);
            Assert.Empty(Reader.ReadDir("/emptydir"));
        }

        [Fact]
        public void Xfs_WriterEmptyVolume()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;

            var Writer = new XfsWriter(XfsWriter.ImageSize(Fs));
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            var Data = Writer.RawStream;
            Assert.Equal(TestSize, Data.LongLength);
            Assert.True(XfsReader.IsXfs(Data));

            var Reader = new XfsReader(Data);
            Assert.Empty(Reader.ReadDir("/"));
            Assert.True(Reader.TryGetRootFsItem(out _, out _, out uint Mode));
            Assert.Equal(0x1EDu, Mode);
        }

        [Fact]
        public void Xfs_WriterSingleBlockDirectory()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;

            var Dir = new FDir("many", 0, 0, 0x1ED);
            for (int I = 0; I < 100; I++)
                Dir.Items.Add(new FFile("many/m" + I.ToString("D3") + ".txt", 0, 0, 0x1A4,
                    Encoding.ASCII.GetBytes("value " + I)));
            Fs.Fs.Root.Items.Add(Dir);

            var Writer = new XfsWriter(XfsWriter.ImageSize(Fs));
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            var Reader = new XfsReader(Writer.RawStream);
            Assert.Equal(100, Reader.ReadDir("/many").Length);
            Assert.Equal("value 0", Encoding.ASCII.GetString(Reader.Read("/many/m000.txt")));
            Assert.Equal("value 99", Encoding.ASCII.GetString(Reader.Read("/many/m099.txt")));
        }

        [Fact]
        public void Xfs_WriterDirectoryCapacity()
        {
            // 165 four-character entries still fit the single XDB3 block; one
            // more forces the XDD3 + leaf1 layout.
            var Fits = new LinuxFilesystem();
            Fits.FsSize = TestSize;
            var Many = new FDir("many", 0, 0, 0x1ED);
            for (int I = 0; I < 165; I++)
                Many.Items.Add(new FFile("many/f" + I.ToString("D3"), 0, 0, 0x1A4, new byte[1]));
            Fits.Fs.Root.Items.Add(Many);

            var Writer = new XfsWriter(XfsWriter.ImageSize(Fits));
            Assert.True(Writer.CheckFilesystem(Fits));
            Writer.WriteFs(Fits);
            var Data = Writer.RawStream;
            Assert.Contains("XDB3", Encoding.ASCII.GetString(Data));
            Assert.DoesNotContain("XDD3", Encoding.ASCII.GetString(Data));
            Assert.Equal(165, new XfsReader(Data).ReadDir("/many").Length);

            var Grown = new LinuxFilesystem();
            Grown.FsSize = TestSize;
            var Overflow = new FDir("many", 0, 0, 0x1ED);
            for (int I = 0; I < 166; I++)
                Overflow.Items.Add(new FFile("many/f" + I.ToString("D3"), 0, 0, 0x1A4, new byte[1]));
            Grown.Fs.Root.Items.Add(Overflow);

            var GrownWriter = new XfsWriter(XfsWriter.ImageSize(Grown));
            Assert.True(GrownWriter.CheckFilesystem(Grown));
            GrownWriter.WriteFs(Grown);
            var GrownData = GrownWriter.RawStream;
            Assert.Contains("XDD3", Encoding.ASCII.GetString(GrownData));
            Assert.DoesNotContain("XDB3", Encoding.ASCII.GetString(GrownData));
            Assert.Equal(166, new XfsReader(GrownData).ReadDir("/many").Length);
        }

        [Fact]
        public void Xfs_WriterLeaf1AndNodeDirectories()
        {
            // 300 entries: two data blocks plus one leaf1 block.
            var Leaf = new LinuxFilesystem();
            Leaf.FsSize = TestSize;
            var D300 = new FDir("d300", 0, 0, 0x1ED);
            for (int I = 0; I < 300; I++)
                D300.Items.Add(new FFile("d300/f" + I.ToString("D4"), 0, 0, 0x1A4,
                    Encoding.ASCII.GetBytes("v" + I)));
            Leaf.Fs.Root.Items.Add(D300);

            var W1 = new XfsWriter(XfsWriter.ImageSize(Leaf));
            Assert.True(W1.CheckFilesystem(Leaf));
            W1.WriteFs(Leaf);
            var D1 = W1.RawStream;
            Assert.Contains("XDD3", Encoding.ASCII.GetString(D1));
            Assert.True(ContainsBytes(D1, 0x3D, 0xF1));   // dir3 leaf1 magic
            var R1 = new XfsReader(D1);
            Assert.Equal(300, R1.ReadDir("/d300").Length);
            Assert.Equal("v0", Encoding.ASCII.GetString(R1.Read("/d300/f0000")));
            Assert.Equal("v299", Encoding.ASCII.GetString(R1.Read("/d300/f0299")));

            // 1500 entries: data blocks + node + leafn blocks + free block.
            var Big = new LinuxFilesystem();
            Big.FsSize = TestSize;
            var D1500 = new FDir("d1500", 0, 0, 0x1ED);
            for (int I = 0; I < 1500; I++)
                D1500.Items.Add(new FFile("d1500/f" + I.ToString("D4"), 0, 0, 0x1A4,
                    Encoding.ASCII.GetBytes("w" + I)));
            Big.Fs.Root.Items.Add(D1500);

            var W2 = new XfsWriter(XfsWriter.ImageSize(Big));
            Assert.True(W2.CheckFilesystem(Big));
            W2.WriteFs(Big);
            var D2 = W2.RawStream;
            Assert.Contains("XDD3", Encoding.ASCII.GetString(D2));
            Assert.Contains("XDF3", Encoding.ASCII.GetString(D2));
            Assert.True(ContainsBytes(D2, 0x3E, 0xBE));   // dir3 node magic
            Assert.True(ContainsBytes(D2, 0x3D, 0xFF));   // dir3 leafn magic
            var R2 = new XfsReader(D2);
            Assert.Equal(1500, R2.ReadDir("/d1500").Length);
            Assert.Equal("w0", Encoding.ASCII.GetString(R2.Read("/d1500/f0000")));
            Assert.Equal("w1499", Encoding.ASCII.GetString(R2.Read("/d1500/f1499")));
        }

        private static bool ContainsBytes(byte[] Data, byte First, byte Second)
        {
            for (int I = 0; I + 1 < Data.Length; I++)
                if ((Data[I] == First) && (Data[I + 1] == Second))
                    return true;

            return false;
        }

        [Fact]
        public void Xfs_WriterSymlinks()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;
            Fs.Fs.Root.Items.Add(new FLink("sy_short", 0, 0, 0x1FF, "shorttarget"));
            Fs.Fs.Root.Items.Add(new FLink("sy_200", 0, 0, 0x1FF, new string('a', 200)));
            Fs.Fs.Root.Items.Add(new FLink("sy_500", 0, 0, 0x1FF, new string('b', 500)));

            var Writer = new XfsWriter(XfsWriter.ImageSize(Fs));
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Data = Writer.RawStream;

            var Reader = new XfsReader(Data);
            Assert.Equal("shorttarget", Reader.ReadLink("/sy_short"));
            Assert.Equal(new string('a', 200), Reader.ReadLink("/sy_200"));

            // The 500-byte target is a remote (block backed) symlink with the
            // 56-byte xfs_dsymlink_hdr in the first block.
            Assert.Equal(new string('b', 500), Reader.ReadLink("/sy_500"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(3, Root.Length);
            Assert.All(Root, E => Assert.Equal(FilesystemItemType.SymLink, E.NodeType));

            Assert.Contains("XSLM", Encoding.ASCII.GetString(Data));
            Assert.Equal(1, Data[InodeOffset(67, 4096, 12) + 0x05]);
            Assert.Equal(2, Data[InodeOffset(69, 4096, 12) + 0x05]);
        }

        [Fact]
        public void Xfs_WriterSpecialFiles()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;

            var Char = new FChar("devc", 0, 0, 0x1A4) { Major = 1, Minor = 3 };
            var Block = new FBlock("devb", 0, 0, 0x1A4) { Major = 8, Minor = 1 };
            Fs.Fs.Root.Items.Add(Char);
            Fs.Fs.Root.Items.Add(Block);
            Fs.Fs.Root.Items.Add(new FFifo("fifo1", 0, 0, 0x1A4));
            Fs.Fs.Root.Items.Add(new FSocket("sock1", 0, 0, 0x1ED));

            var Writer = new XfsWriter(XfsWriter.ImageSize(Fs));
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Data = Writer.RawStream;

            var Reader = new XfsReader(Data);
            var Root = Reader.ReadDir("/");
            Assert.Equal(4, Root.Length);
            Assert.Contains(Root, E => (E.NodeType == FilesystemItemType.Character) && E.Path == "devc");
            Assert.Contains(Root, E => (E.NodeType == FilesystemItemType.Block) && E.Path == "devb");
            Assert.Contains(Root, E => (E.NodeType == FilesystemItemType.Fifo) && E.Path == "fifo1");
            Assert.Contains(Root, E => (E.NodeType == FilesystemItemType.Socket) && E.Path == "sock1");

            Assert.NotNull(Reader.ReadDevice("/devc"));
            Assert.NotNull(Reader.ReadDevice("/devb"));

            // v5 device inodes use format 0 (dev) and di_forkoff = 1; fifo and
            // socket inodes are also format 0 with an empty rdev.
            foreach (uint Ino in new uint[] { 67, 68, 69, 70 })
            {
                int Offset = InodeOffset(Ino, 4096, 12);
                Assert.Equal(0, Data[Offset + 0x05]);
                Assert.Equal(1, Data[Offset + 0x52]);
            }

            // Kernel device encoding: (major << 18) | minor.
            Assert.Equal(0x40003u, ReadBe32(Data, InodeOffset(67, 4096, 12) + 0xB0));
            Assert.Equal(0x200001u, ReadBe32(Data, InodeOffset(68, 4096, 12) + 0xB0));
        }

        [Fact]
        public void Xfs_WriterAttributes()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;

            var File = new FFile("xfile", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("xattr target\n"));
            File.Xattrs["user.a"] = Encoding.ASCII.GetBytes("hello");
            File.Xattrs["security.test"] = Encoding.ASCII.GetBytes("sec");
            File.Xattrs["trusted.t"] = Encoding.ASCII.GetBytes("v2");
            Fs.Fs.Root.Items.Add(File);

            var Dir = new FDir("xdir", 0, 0, 0x1ED);
            Dir.Xattrs["user.dir"] = Encoding.ASCII.GetBytes("dirvalue");
            Fs.Fs.Root.Items.Add(Dir);

            var Writer = new XfsWriter(XfsWriter.ImageSize(Fs));
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Data = Writer.RawStream;

            // xfile inode: forkoff 24 (144-byte attr fork), aformat local.
            int Offset = InodeOffset(67, 4096, 12);
            Assert.Equal(24, Data[Offset + 0x52]);
            Assert.Equal(1, Data[Offset + 0x53]);

            int Attr = Offset + 0xB0 + 24 * 8;
            Assert.Equal(29, ReadBe16(Data, Attr));       // 4 + 10 + 6 + 9
            Assert.Equal(3, Data[Attr + 2]);

            // Entries sorted by full name: security.test, trusted.t, user.a.
            int Pos = Attr + 4;
            Assert.Equal(4, Data[Pos]);                    // security.test
            Assert.Equal(3, Data[Pos + 1]);
            Assert.Equal(4, Data[Pos + 2]);                // XFS_ATTR_SECURE
            Assert.Equal("test", Encoding.ASCII.GetString(Data, Pos + 3, 4));
            Assert.Equal("sec", Encoding.ASCII.GetString(Data, Pos + 7, 3));
            Pos += 10;

            Assert.Equal(1, Data[Pos]);                    // trusted.t
            Assert.Equal(2, Data[Pos + 1]);
            Assert.Equal(2, Data[Pos + 2]);                // XFS_ATTR_ROOT
            Assert.Equal("t", Encoding.ASCII.GetString(Data, Pos + 3, 1));
            Assert.Equal("v2", Encoding.ASCII.GetString(Data, Pos + 4, 2));
            Pos += 6;

            Assert.Equal(1, Data[Pos]);                    // user.a
            Assert.Equal(5, Data[Pos + 1]);
            Assert.Equal(0, Data[Pos + 2]);                // user namespace
            Assert.Equal("a", Encoding.ASCII.GetString(Data, Pos + 3, 1));
            Assert.Equal("hello", Encoding.ASCII.GetString(Data, Pos + 4, 5));

            // Directory with an attribute keeps its shortform data fork.
            int DirOffset = InodeOffset(68, 4096, 12);
            Assert.Equal(24, Data[DirOffset + 0x52]);
            Assert.Equal(1, Data[DirOffset + 0x53]);

            Assert.Equal("xattr target\n", Encoding.ASCII.GetString(new XfsReader(Data).Read("/xfile")));
        }

        [Fact]
        public void Xfs_WriterMultiExtentAndBmbt()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;
            Fs.Fs.Root.Items.Add(new FFile("inline3.bin", 0, 0, 0x1A4, Pattern(48 << 10)));
            Fs.Fs.Root.Items.Add(new FFile("bmbt.bin", 0, 0, 0x1A4, Pattern(1 << 20)));

            // Cap each allocation run to 4 blocks so files get many extents.
            var Writer = new XfsWriter(XfsWriter.ImageSize(Fs), 4);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Data = Writer.RawStream;

            var Reader = new XfsReader(Data);
            Assert.Equal(Pattern(48 << 10), Reader.Read("/inline3.bin"));
            Assert.Equal(Pattern(1 << 20), Reader.Read("/bmbt.bin"));

            // inline3: format 2, three 4-block chunks.
            int Inline = InodeOffset(67, 4096, 12);
            Assert.Equal(2, Data[Inline + 0x05]);
            Assert.Equal(3u, ReadBe32(Data, Inline + 0x4C));
            Assert.Equal(12uL, ReadBe64(Data, Inline + 0x40));

            // bmbt: format 3, 64 extents, one bmbt leaf (BMA3) and a level-1 root.
            int Bmbt = InodeOffset(68, 4096, 12);
            Assert.Equal(3, Data[Bmbt + 0x05]);
            Assert.Equal(64u, ReadBe32(Data, Bmbt + 0x4C));
            Assert.Equal(257uL, ReadBe64(Data, Bmbt + 0x40));
            Assert.Equal(1, ReadBe16(Data, Bmbt + 0xB0));
            Assert.Equal(1, ReadBe16(Data, Bmbt + 0xB2));
            Assert.Contains("BMA3", Encoding.ASCII.GetString(Data));
        }

        [Fact]
        public void Xfs_WriterFileSpansAllocationGroups()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;

            var Content = Pattern(18 << 20);
            Fs.Fs.Root.Items.Add(new FFile("span.bin", 0, 0, 0x1A4, Content));

            var Writer = new XfsWriter(XfsWriter.ImageSize(Fs));
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Data = Writer.RawStream;

            int Offset = InodeOffset(67, 4096, 12);
            Assert.Equal(2, Data[Offset + 0x05]);
            Assert.Equal(2u, ReadBe32(Data, Offset + 0x4C));

            Assert.Equal(Content, new XfsReader(Data).Read("/span.bin"));
        }

        [Fact]
        public void Xfs_WriterRejectsUnsupported()
        {
            var LongName = new LinuxFilesystem();
            LongName.Fs.Root.Items.Add(new FFile(new string('x', 256), 0, 0, 0x1A4, new byte[1]));
            Assert.False(new XfsWriter(TestSize).CheckFilesystem(LongName));

            var Duplicate = new LinuxFilesystem();
            Duplicate.Fs.Root.Items.Add(new FFile("dup", 0, 0, 0x1A4, new byte[1]));
            Duplicate.Fs.Root.Items.Add(new FFile("dup", 0, 0, 0x1A4, new byte[1]));
            Assert.False(new XfsWriter(TestSize).CheckFilesystem(Duplicate));

            var BadNamespace = new LinuxFilesystem();
            var BadAttr = new FFile("f", 0, 0, 0x1A4, new byte[1]);
            BadAttr.Xattrs["system.foo"] = new byte[1];
            BadNamespace.Fs.Root.Items.Add(BadAttr);
            Assert.False(new XfsWriter(TestSize).CheckFilesystem(BadNamespace));

            var HugeAttr = new LinuxFilesystem();
            var HugeFile = new FFile("f", 0, 0, 0x1A4, new byte[1]);
            HugeFile.Xattrs["user.a"] = new byte[250];
            HugeFile.Xattrs["user.b"] = new byte[250];
            HugeAttr.Fs.Root.Items.Add(HugeFile);
            Assert.True(new XfsWriter(TestSize).CheckFilesystem(HugeAttr));

            var HugeValue = new LinuxFilesystem();
            var ValueFile = new FFile("f", 0, 0, 0x1A4, new byte[1]);
            ValueFile.Xattrs["user.a"] = new byte[256];
            HugeValue.Fs.Root.Items.Add(ValueFile);
            Assert.True(new XfsWriter(TestSize).CheckFilesystem(HugeValue));

            var TooLargeValue = new LinuxFilesystem();
            var TooTall = new FFile("f", 0, 0, 0x1A4, new byte[1]);
            TooTall.Xattrs["user.a"] = new byte[65537];
            TooLargeValue.Fs.Root.Items.Add(TooTall);
            Assert.False(new XfsWriter(TestSize).CheckFilesystem(TooLargeValue));

            var LongLink = new LinuxFilesystem();
            LongLink.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, new string('t', 5000)));
            Assert.False(new XfsWriter(TestSize).CheckFilesystem(LongLink));

            // Too small: each allocation group must be at least 16 MiB.
            Assert.False(new XfsWriter(16L << 20).CheckFilesystem(new LinuxFilesystem()));
        }

        private static int InodeOffset(uint Ino, uint AgBlocks, int AgBlkLog)
        {
            int Ag = (int)(Ino >> (AgBlkLog + 3));
            int AgBno = (int)((Ino >> 3) & ((1u << AgBlkLog) - 1));
            int Slot = (int)(Ino & 7);
            return (int)(Ag * AgBlocks * 4096 + AgBno * 4096 + Slot * 512);
        }

        private static ushort ReadBe16(byte[] Data, int Offset) =>
            (ushort)((Data[Offset] << 8) | Data[Offset + 1]);

        private static ulong ReadBe64(byte[] Data, int Offset) =>
            ((ulong)ReadBe32(Data, Offset) << 32) | ReadBe32(Data, Offset + 4);

        [Fact]
        public void Xfs_WriterLargeFile()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;
            Fs.Fs.Root.Items.Add(new FFile("large.bin", 0, 0, 0x1A4, Pattern(1 << 20)));

            var Writer = new XfsWriter(XfsWriter.ImageSize(Fs));
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            var Reader = new XfsReader(Writer.RawStream);
            Assert.Equal(Pattern(1 << 20), Reader.Read("/large.bin"));
        }

        [Fact]
        public void Xfs_HashMatchesReference()
        {
            Assert.Equal(0x2Eu, XfsWriter.HashName(Encoding.ASCII.GetBytes(".")));
            Assert.Equal(0x172Eu, XfsWriter.HashName(Encoding.ASCII.GetBytes("..")));
            Assert.Equal(0x0DAC1831u, XfsWriter.HashName(Encoding.ASCII.GetBytes("m001")));
            Assert.Equal(0x0DAC1832u, XfsWriter.HashName(Encoding.ASCII.GetBytes("m002")));
        }

        [Fact]
        public void Xfs_WriterWritesCleanLogRecord()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;

            var Writer = new XfsWriter(XfsWriter.ImageSize(Fs));
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Data = Writer.RawStream;

            // A 32 MiB image is two 16 MiB AGs, so the log starts at AG1 block 4.
            const int LogOffset = (4096 + 4) * 4096;
            Assert.Equal(0xFE, Data[LogOffset + 0]);
            Assert.Equal(0xED, Data[LogOffset + 1]);
            Assert.Equal(0xBA, Data[LogOffset + 2]);
            Assert.Equal(0xBE, Data[LogOffset + 3]);
            Assert.Equal(1u, ReadBe32(Data, LogOffset + 0x04));   // h_cycle
            Assert.Equal(2u, ReadBe32(Data, LogOffset + 0x08));   // h_version
            Assert.Equal(0x8000u, ReadBe32(Data, LogOffset + 0x140)); // h_size
            Assert.Equal(0x20, Data[LogOffset + 512 + 9]);        // XLOG_UNMOUNT_TRANS
        }

        private static uint ReadBe32(byte[] Data, int Offset) =>
            (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) |
                   (Data[Offset + 2] << 8) | Data[Offset + 3]);

        [Fact]
        public void Xfs_ReaderReadsSpecialFilesAndXattrs()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;
            Fs.Fs.Root.Xattrs["user.root"] = Encoding.ASCII.GetBytes("root value");

            var File = new FFile("file.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("data"));
            File.Xattrs["user.note"] = Encoding.ASCII.GetBytes("hello xattr");
            Fs.Fs.Root.Items.Add(File);

            var Dir = new FDir("dir", 0, 0, 0x1ED);
            Dir.Xattrs["security.dir"] = Encoding.ASCII.GetBytes("dir value");
            Fs.Fs.Root.Items.Add(Dir);

            string Target = new string('a', 500);
            Fs.Fs.Root.Items.Add(new FLink("remote", 0, 0, 0x1FF, Target));
            Fs.Fs.Root.Items.Add(new FLink("local", 0, 0, 0x1FF, "file.txt"));
            Fs.Fs.Root.Items.Add(new FChar("chardev", 0, 0, 0x1A4) { Major = 1, Minor = 3 });
            Fs.Fs.Root.Items.Add(new FBlock("blockdev", 0, 0, 0x1A4) { Major = 8, Minor = 1 });
            Fs.Fs.Root.Items.Add(new FFifo("pipe", 0, 0, 0x1A4));

            var Writer = new XfsWriter(XfsWriter.ImageSize(Fs));
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            var Reader = new XfsReader(Writer.RawStream);
            Assert.Equal(Target, Reader.ReadLink("/remote"));
            Assert.Equal("file.txt", Reader.ReadLink("/local"));

            var Char = Reader.ReadDevice("/chardev");
            Assert.NotNull(Char);
            Assert.Equal(1u, Char.Major);
            Assert.Equal(3u, Char.Minor);
            var Block = Reader.ReadDevice("/blockdev");
            Assert.NotNull(Block);
            Assert.Equal(8u, Block.Major);
            Assert.Equal(1u, Block.Minor);

            var Root = Reader.ReadDir("/");
            var FileEntry = Root.Single(E => E.Path == "file.txt");
            Assert.NotNull(FileEntry.Xattrs);
            Assert.Equal("hello xattr", Encoding.ASCII.GetString(FileEntry.Xattrs["user.note"]));
            var DirEntry = Root.Single(E => E.Path == "dir");
            Assert.Equal("dir value", Encoding.ASCII.GetString(DirEntry.Xattrs["security.dir"]));

            var RootXattrs = Reader.GetRootXattrs();
            Assert.NotNull(RootXattrs);
            Assert.Equal("root value", Encoding.ASCII.GetString(RootXattrs["user.root"]));
        }

        [Fact]
        public void Xfs_StoreViaPipeline()
        {
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "nyafs_xfs_store.img");
            try
            {
                var Parser = new NyaFs.Processor.Scripting.ScriptParser(
                    new NyaFs.Processor.Scripting.ScriptBaseAll());
                var Proc = new NyaFs.Processor.ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins.XfsFilesystemPlugin());

                var Fs = Tree();
                Fs.FsSize = TestSize;
                Proc.SetFs(Fs);

                Proc.Process(Parser.ParseScript("t", new[]
                {
                    "store \"" + Path + "\" ramfs xfs"
                }));

                var Data = File.ReadAllBytes(Path);
                Assert.True(XfsReader.IsXfs(Data));
                var Reader = new XfsReader(Data);
                Assert.Equal("hello xfs", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
                Assert.Equal(Pattern(70000), Reader.Read("/big.bin"));
                Assert.Equal("deep", Encoding.ASCII.GetString(Reader.Read("/dir/nested/deep.txt")));
            }
            finally
            {
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
                if (File.Exists(Path))
                    File.Delete(Path);
            }
        }
    }
}
