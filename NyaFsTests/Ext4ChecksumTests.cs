using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using NyaFs.Filesystem.Ext2;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using Xunit;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using FLink = NyaFs.Filesystem.Universal.Items.SymLink;

namespace NyaFsTests
{
    /// <summary>
    /// ext4 metadata_csum verification in the reader: real mke2fs fixtures verify clean,
    /// synthetic corruption of every checksummed metadata kind is reported (lazily on the
    /// read paths and by the full VerifyMetadataChecksums() scan).
    /// </summary>
    public class Ext4ChecksumTests
    {
        private static readonly Lazy<byte[]> SmallImage = new Lazy<byte[]>(() =>
            Build(8u << 20, SmallTree(8L << 20)));

        private static readonly Lazy<byte[]> LargeImage = new Lazy<byte[]>(() => BuildLarge());

        // ---- helpers ----

        private static uint U16(byte[] D, long O) => (uint)(D[O] | (D[O + 1] << 8));

        private static uint U32(byte[] D, long O) =>
            (uint)(D[O] | (D[O + 1] << 8) | (D[O + 2] << 16) | (D[O + 3] << 24));

        private static byte[] ReadGzipFixture(string Directory, string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", Directory, Name);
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

        private static byte[] Build(uint Size, LinuxFilesystem Fs)
        {
            var Builder = new Ext4FsBuilder(Size);
            BaseFsWriter.Populate(Builder, Fs);
            return Builder.GetFilesystemImage();
        }

        private static LinuxFilesystem SmallTree(long Size)
        {
            var Fs = new LinuxFilesystem { FsSize = Size };
            Fs.Fs.Root.Mode = 0x1ED;

            var Hello = new FFile("hello.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("hello ext4 metadata_csum\n"));
            Hello.Xattrs["user.tag"] = Encoding.ASCII.GetBytes("ext4");
            Fs.Fs.Root.Items.Add(Hello);

            var Links = new FDir("dir", 0, 0, 0x1ED);
            Links.Items.Add(new FFile("dir/inside.bin", 0, 0, 0x1A4, new byte[5000]));
            Fs.Fs.Root.Items.Add(Links);
            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "dir/inside.bin"));

            var Many = new FDir("many", 0, 0, 0x1ED);
            for (int i = 0; i < 300; i++)
                Many.Items.Add(new FFile($"many/entry{i:D3}.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes($"entry {i}\n")));
            Fs.Fs.Root.Items.Add(Many);

            return Fs;
        }

        private static byte[] BuildLarge()
        {
            const int Size = 80 << 20;
            var Fs = new LinuxFilesystem { FsSize = Size };
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, new byte[72 * 1024 * 1024]));
            return Build((uint)Size, Fs);
        }

        private sealed class Layout
        {
            public readonly byte[] Image;
            public readonly int BlockSize;
            public readonly int InodeSize;
            public readonly int DescSize;
            public readonly uint InodesPerGroup;
            public readonly uint BlocksPerGroup;
            public readonly uint FirstDataBlock;
            public readonly uint BlocksCount;
            public readonly long GdtOffset;

            public Layout(byte[] Image)
            {
                this.Image = Image;
                Assert.Equal(0xEF53u, U16(Image, 0x438));

                BlockSize = 1024 << (int)U32(Image, 0x418);
                InodeSize = (int)U16(Image, 0x458);
                DescSize = (int)U16(Image, 0x4FE);
                InodesPerGroup = U32(Image, 0x428);
                BlocksPerGroup = U32(Image, 0x420);
                FirstDataBlock = U32(Image, 0x414);
                BlocksCount = U32(Image, 0x404);
                GdtOffset = (long)(FirstDataBlock + 1) * BlockSize;
            }

            public long GroupOffset(uint Group) => GdtOffset + (long)Group * DescSize;

            public ulong BlockBitmap(uint Group) =>
                U32(Image, GroupOffset(Group)) |
                ((DescSize >= 64) ? ((ulong)U32(Image, GroupOffset(Group) + 0x20) << 32) : 0);

            public ulong INodeBitmap(uint Group) =>
                U32(Image, GroupOffset(Group) + 4) |
                ((DescSize >= 64) ? ((ulong)U32(Image, GroupOffset(Group) + 0x24) << 32) : 0);

            public ulong INodeTable(uint Group) =>
                U32(Image, GroupOffset(Group) + 8) |
                ((DescSize >= 64) ? ((ulong)U32(Image, GroupOffset(Group) + 0x28) << 32) : 0);

            public long INodeOffset(uint Id)
            {
                var Group = (Id - 1) / InodesPerGroup;
                var Index = (Id - 1) % InodesPerGroup;
                return (long)INodeTable(Group) * BlockSize + (long)Index * InodeSize;
            }

            public byte[] INode(uint Id) =>
                Image.Skip(checked((int)INodeOffset(Id))).Take(InodeSize).ToArray();

            public byte[] Block(ulong Block) =>
                Image.Skip(checked((int)(Block * (ulong)BlockSize))).Take(BlockSize).ToArray();
        }

        private static ulong ResolveDirBlock(Layout L, uint Ino, uint Logical)
        {
            var Node = L.INode(Ino);
            return WalkExtents(L, Node, 0x28, Logical);
        }

        private static ulong WalkExtents(Layout L, byte[] Data, int HeaderOffset, uint Logical)
        {
            Assert.Equal(0xF30Au, U16(Data, HeaderOffset));

            int Entries = (int)U16(Data, HeaderOffset + 2);
            int Depth = (int)U16(Data, HeaderOffset + 6);
            int Base = HeaderOffset + 12;

            for (int i = 0; i < Entries; i++)
            {
                int E = Base + i * 12;

                if (Depth == 0)
                {
                    uint L0 = U32(Data, E);
                    int Len = (int)U16(Data, E + 4);
                    int Count = (Len > 32768) ? (Len - 32768) : Len;

                    if ((Logical >= L0) && (Logical < L0 + (uint)Count))
                    {
                        ulong Phys = U32(Data, E + 8) | ((ulong)U16(Data, E + 6) << 32);
                        return Phys + (Logical - L0);
                    }
                }
                else
                {
                    ulong Child = U32(Data, E + 4) | ((ulong)U16(Data, E + 8) << 32);
                    var Res = WalkExtents(L, L.Block(Child), 0, Logical);
                    if (Res != 0)
                        return Res;
                }
            }

            return 0;
        }

        private static void WalkAll(Ext2FsReader R, string Path)
        {
            var Entries = R.ReadDir(Path);
            if (Entries == null)
                return;

            foreach (var E in Entries)
            {
                if (E.NodeType == FilesystemItemType.Directory)
                    WalkAll(R, E.Path);
                else if (E.NodeType == FilesystemItemType.File)
                    Assert.NotNull(R.Read(E.Path));
                else if (E.NodeType == FilesystemItemType.SymLink)
                    Assert.NotNull(R.ReadLink(E.Path));
            }
        }

        // ---- clean images ----

        [Theory]
        [InlineData("ext4-modern.img.gz")]
        [InlineData("ext4-default.img.gz")]
        [InlineData("ext4-htree.img.gz")]
        [InlineData("ext4-inline.img.gz")]
        public void RealMke2fsFixture_VerifiesClean(string Name)
        {
            var Image = ReadGzipFixture("ext4", Name);
            if (Image == null)
                return;

            var R = new Ext4FsReader(Image);
            Assert.True(R.IsComplete, string.Join(" | ", R.ChecksumErrors));

            WalkAll(R, "/");
            Assert.True(R.IsComplete, string.Join(" | ", R.ChecksumErrors));

            Assert.True(R.VerifyMetadataChecksums(), string.Join(" | ", R.ChecksumErrors));
            Assert.Equal(0, R.ChecksumErrorCount);
            Assert.Empty(R.ChecksumErrors);
        }

        [Fact]
        public void SyntheticImage_VerifiesClean()
        {
            var Image = (byte[])SmallImage.Value.Clone();
            var R = new Ext4FsReader(Image);

            WalkAll(R, "/");
            Assert.True(R.IsComplete, string.Join(" | ", R.ChecksumErrors));

            Assert.True(R.VerifyMetadataChecksums(), string.Join(" | ", R.ChecksumErrors));
            Assert.Equal(0, R.ChecksumErrorCount);
        }

        [Fact]
        public void Ext2AndExt3_WithoutMetadataCsum_ReportNoErrors()
        {
            var Fs = SmallTree(8L << 20);
            foreach (var Builder in new NyaFs.Filesystem.Universal.IFilesystemBuilder[] {
                new Ext2FsBuilder(8u << 20), new Ext3FsBuilder(8u << 20) })
            {
                BaseFsWriter.Populate(Builder, Fs);
                var Image = Builder.GetFilesystemImage();
                var R = new Ext2FsReader(Image);
                WalkAll(R, "/");
                Assert.True(R.IsComplete, string.Join(" | ", R.ChecksumErrors));
                Assert.True(R.VerifyMetadataChecksums());
                Assert.Equal(0, R.ChecksumErrorCount);
            }
        }

        // ---- corruption detection ----

        [Fact]
        public void SuperblockChecksum_Detected()
        {
            var Image = (byte[])SmallImage.Value.Clone();
            Image[0x400 + 0x3FC] ^= 1;

            var R = new Ext4FsReader(Image);
            Assert.False(R.IsComplete);
            Assert.Contains(R.ChecksumErrors, E => E.Contains("superblock"));
            Assert.Equal(1, R.ChecksumErrorCount);

            // IReadCompleteness is propagated to BaseFsReader/LinuxFilesystem.
            var Dst = new LinuxFilesystem();
            new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Ext4, new Ext4FsReader(Image)).ReadToFs(Dst);
            Assert.False(Dst.ReadComplete);
        }

        [Fact]
        public void GroupDescriptorChecksum_Detected()
        {
            var Image = (byte[])SmallImage.Value.Clone();
            var L = new Layout(Image);
            Image[L.GdtOffset + 0x0C] ^= 1; // bg_free_blocks_count_lo

            var R = new Ext4FsReader(Image);
            Assert.NotNull(R.ReadDir("/"));
            Assert.False(R.IsComplete);
            Assert.Contains(R.ChecksumErrors, E => E.Contains("group 0: descriptor checksum mismatch"));
        }

        [Fact]
        public void BitmapChecksums_Detected()
        {
            // block bitmap
            {
                var Image = (byte[])SmallImage.Value.Clone();
                var L = new Layout(Image);
                int Bytes = (int)(L.BlocksPerGroup / 8);
                Image[checked((int)(L.BlockBitmap(0) * (ulong)L.BlockSize)) + Bytes - 1] ^= 1;

                var R = new Ext4FsReader(Image);
                Assert.NotNull(R.ReadDir("/"));
                Assert.False(R.IsComplete);
                Assert.Contains(R.ChecksumErrors, E => E.Contains("group 0: block bitmap checksum mismatch"));
            }

            // inode bitmap
            {
                var Image = (byte[])SmallImage.Value.Clone();
                var L = new Layout(Image);
                int Bytes = (int)((L.InodesPerGroup + 7) / 8);
                Image[checked((int)(L.INodeBitmap(0) * (ulong)L.BlockSize)) + Bytes - 1] ^= 1;

                var R = new Ext4FsReader(Image);
                Assert.NotNull(R.ReadDir("/"));
                Assert.False(R.IsComplete);
                Assert.Contains(R.ChecksumErrors, E => E.Contains("group 0: inode bitmap checksum mismatch"));
            }
        }

        [Fact]
        public void INodeChecksum_Detected_OnReadAndByFullScan()
        {
            // an inode not reached by lazy root reads: detect it only via the explicit scan
            var Image = (byte[])SmallImage.Value.Clone();
            var L = new Layout(Image);
            uint BinIno;
            {
                var Clean = new Ext4FsReader((byte[])SmallImage.Value.Clone());
                BinIno = (uint)Clean.ReadDir("/dir").Single(E => E.ShortName == "inside.bin").InodeId.Value;
            }

            long Off = L.INodeOffset(BinIno);
            Image[Off + 0x7C] ^= 1;

            var Lazy = new Ext4FsReader(Image);
            Assert.True(Lazy.IsComplete, "constructor only verifies the superblock");

            Assert.False(Lazy.VerifyMetadataChecksums());
            Assert.Contains(Lazy.ChecksumErrors, E => E.Contains($"inode {BinIno}: checksum mismatch"));

            // reading the directory path must also report it on the read path
            var R = new Ext4FsReader(Image);
            Assert.NotNull(R.ReadDir("/dir"));
            Assert.False(R.IsComplete);
            Assert.Contains(R.ChecksumErrors, E => E.Contains($"inode {BinIno}: checksum mismatch"));
        }

        [Fact]
        public void DirectoryBlockChecksum_Detected()
        {
            var Image = (byte[])SmallImage.Value.Clone();
            var L = new Layout(Image);
            ulong RootBlock = ResolveDirBlock(L, 2, 0);
            Assert.NotEqual(0UL, RootBlock);

            Image[checked((int)(RootBlock * (ulong)L.BlockSize)) + L.BlockSize - 4] ^= 1;

            var R = new Ext4FsReader(Image);
            Assert.NotNull(R.ReadDir("/"));
            Assert.False(R.IsComplete);
            Assert.Contains(R.ChecksumErrors, E => E.Contains("directory inode 2: block 0 checksum mismatch"));
        }

        [Fact]
        public void HtreeDxAndLeafChecksums_Detected()
        {
            uint ManyIno;
            {
                var Clean = new Ext4FsReader((byte[])SmallImage.Value.Clone());
                ManyIno = (uint)Clean.ReadDir("/").Single(E => E.ShortName == "many").InodeId.Value;
            }

            // dx_root checksum (block 0)
            {
                var Image = (byte[])SmallImage.Value.Clone();
                var L = new Layout(Image);
                ulong RootBlock = ResolveDirBlock(L, ManyIno, 0);
                Assert.NotEqual(0UL, RootBlock);

                Image[checked((int)(RootBlock * (ulong)L.BlockSize)) + L.BlockSize - 4] ^= 1;

                var R = new Ext4FsReader(Image);
                Assert.NotNull(R.ReadDir("/many"));
                Assert.False(R.IsComplete);
                Assert.Contains(R.ChecksumErrors, E => E.Contains($"directory inode {ManyIno}: dx root checksum mismatch"));
            }

            // leaf block checksum: first dx entry's child logical block
            {
                var Image = (byte[])SmallImage.Value.Clone();
                var L = new Layout(Image);
                ulong RootBlock = ResolveDirBlock(L, ManyIno, 0);
                var RootData = L.Block(RootBlock);
                int CountOffset = 24 + RootData[29];
                Assert.Equal(0, (int)RootData[30]); // Levels == 0
                uint ChildLogical = U32(RootData, CountOffset + 4);
                ulong LeafBlock = ResolveDirBlock(L, ManyIno, ChildLogical);
                Assert.NotEqual(0UL, LeafBlock);

                Image[checked((int)(LeafBlock * (ulong)L.BlockSize)) + L.BlockSize - 4] ^= 1;

                var R = new Ext4FsReader(Image);
                Assert.NotNull(R.ReadDir("/many"));
                Assert.False(R.IsComplete);
                Assert.Contains(R.ChecksumErrors, E => E.Contains($"directory inode {ManyIno}: leaf block {ChildLogical} checksum mismatch"));
            }
        }

        [Fact]
        public void XattrBlockChecksum_Detected()
        {
            var Image = (byte[])SmallImage.Value.Clone();
            var L = new Layout(Image);
            uint HelloIno;
            {
                var Clean = new Ext4FsReader((byte[])SmallImage.Value.Clone());
                HelloIno = (uint)Clean.ReadDir("/").Single(E => E.ShortName == "hello.txt").InodeId.Value;
            }

            var Inode = L.INode(HelloIno);
            uint XattrBlock = U32(Inode, 0x68);
            Assert.NotEqual(0u, XattrBlock);

            Image[checked((int)(XattrBlock * (ulong)L.BlockSize)) + 0x10] ^= 1;

            var R = new Ext4FsReader(Image);
            Assert.NotNull(R.ReadDir("/"));
            Assert.False(R.IsComplete);
            Assert.Contains(R.ChecksumErrors, E => E.Contains($"xattr block {XattrBlock} checksum mismatch"));
        }

        [Fact]
        public void ExtentBlockChecksum_Detected_OnReadAndByFullScan()
        {
            var BaseImage = LargeImage.Value;
            var L = new Layout(BaseImage);
            uint BigIno;
            {
                var Clean = new Ext4FsReader(BaseImage);
                BigIno = (uint)Clean.ReadDir("/").Single(E => E.ShortName == "big.bin").InodeId.Value;
                Assert.True(Clean.VerifyMetadataChecksums(), string.Join(" | ", Clean.ChecksumErrors));
                Assert.Equal(0, Clean.ChecksumErrorCount);
            }

            var BigInode = L.INode(BigIno);
            int RootDepth = (int)U16(BigInode, 0x28 + 6);
            Assert.True(RootDepth > 0, "the large file must have an extent index root");

            ulong Child = U32(BigInode, 0x28 + 12 + 4) | ((ulong)U16(BigInode, 0x28 + 12 + 8) << 32);
            var ChildBlock = L.Block(Child);
            int Max = (int)U16(ChildBlock, 4);
            int Tail = 12 + Max * 12;
            Assert.True(Tail + 4 <= L.BlockSize);

            var Image = (byte[])BaseImage.Clone();
            Image[checked((int)(Child * (ulong)L.BlockSize)) + Tail] ^= 1;

            // full scan
            var Scan = new Ext4FsReader(Image);
            Assert.False(Scan.VerifyMetadataChecksums());
            Assert.Contains(Scan.ChecksumErrors, E =>
                E.Contains($"inode {BigIno}: extent block {Child} checksum mismatch"));

            // on-read path
            var Read = new Ext4FsReader(Image);
            var Content = Read.Read("/big.bin");
            Assert.Equal(72 * 1024 * 1024, Content.Length);
            Assert.False(Read.IsComplete);
            Assert.Contains(Read.ChecksumErrors, E =>
                E.Contains($"inode {BigIno}: extent block {Child} checksum mismatch"));
        }
    }
}


