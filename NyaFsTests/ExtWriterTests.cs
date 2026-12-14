using System;
using NyaFs.Filesystem.Ext2;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using Xunit;

namespace NyaFsTests
{
    public class ExtWriterTests
    {
        private static byte[] Pattern(int Seed, int Length)
        {
            var Data = new byte[Length];
            new Random(Seed).NextBytes(Data);
            return Data;
        }

        [Fact]
        public void Ext3_RoundTrip_File_Content()
        {
            var Content = Pattern(1, 3000);

            var B = new Ext3FsBuilder(8 * 1024 * 1024);
            B.Directory("/", 0, 0, 0x1ED);
            B.File("/test.bin", Content, 0, 0, 0x1A4);

            var Image = B.GetFilesystemImage();
            var R = new Ext3FsReader(Image);

            Assert.Equal(Content, R.Read("/test.bin"));
        }

        [Fact]
        public void Ext4_RoundTrip_File_Content()
        {
            var Content = Pattern(2, 3000);

            var B = new Ext4FsBuilder(8 * 1024 * 1024);
            B.Directory("/", 0, 0, 0x1ED);
            B.File("/test.bin", Content, 0, 0, 0x1A4);

            var Image = B.GetFilesystemImage();
            var R = new Ext4FsReader(Image);

            Assert.Equal(Content, R.Read("/test.bin"));
        }

        [Theory]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public void Ext_Utf8_Names_RoundTrip(int Version)
        {
            var Content = Pattern(10 + Version, 777);
            const string Name = "/\u0441\u0443\u0431\u0434\u0438\u0440/\u043a\u0438\u0440\u0438\u043b\u043b\u0438\u0446\u0430.txt";

            Ext2FsBuilder B = Version switch
            {
                2 => new Ext2FsBuilder(8 * 1024 * 1024),
                3 => new Ext3FsBuilder(8 * 1024 * 1024),
                _ => new Ext4FsBuilder(8 * 1024 * 1024),
            };
            B.Directory("/", 0, 0, 0x1ED);
            B.Directory("/\u0441\u0443\u0431\u0434\u0438\u0440", 0, 0, 0x1ED);
            B.File(Name, Content, 0, 0, 0x1A4);

            var Image = B.GetFilesystemImage();
            Ext2FsReader R = Version switch
            {
                2 => new Ext2FsReader(Image),
                3 => new Ext3FsReader(Image),
                _ => new Ext4FsReader(Image),
            };

            // Name must survive as UTF-8 (byte length != char length).
            var Root = R.ReadDir("/");
            Assert.Contains(Root, E => E.Path.EndsWith("\u0441\u0443\u0431\u0434\u0438\u0440") && E.NodeType == FilesystemItemType.Directory);

            var Sub = R.ReadDir("/\u0441\u0443\u0431\u0434\u0438\u0440");
            Assert.Contains(Sub, E => E.Path.EndsWith("\u043a\u0438\u0440\u0438\u043b\u043b\u0438\u0446\u0430.txt") && E.NodeType == FilesystemItemType.File);

            Assert.Equal(Content, R.Read(Name));
        }

        [Theory]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public void Ext_Device_Numbers_RoundTrip(int Version)
        {
            Ext2FsBuilder B = Version switch
            {
                2 => new Ext2FsBuilder(8 * 1024 * 1024),
                3 => new Ext3FsBuilder(8 * 1024 * 1024),
                _ => new Ext4FsBuilder(8 * 1024 * 1024),
            };
            B.Directory("/", 0, 0, 0x1ED);
            B.Char("/char", 5, 200, 0, 0, 0x1A4);
            B.Block("/blk", 8, 1, 0, 0, 0x1A4);

            var Image = B.GetFilesystemImage();
            Ext2FsReader R = Version switch
            {
                2 => new Ext2FsReader(Image),
                3 => new Ext3FsReader(Image),
                _ => new Ext4FsReader(Image),
            };

            var Char = R.ReadDevice("/char");
            Assert.NotNull(Char);
            Assert.Equal(5u, Char.Major);
            Assert.Equal(200u, Char.Minor);

            var Block = R.ReadDevice("/blk");
            Assert.NotNull(Block);
            Assert.Equal(8u, Block.Major);
            Assert.Equal(1u, Block.Minor);
        }

        [Fact]
        public void Ext4_Large_Fragmented_File_Uses_Index_Block_And_RoundTrips()
        {
            // 74 MiB in an 88 MiB volume: with sparse_super the data run is interrupted by the
            // backup superblock/GDT areas of groups 1, 3, 5, 7 and 9, so the extent tree needs
            // more than the four entries of the in-inode root and gets an index block.
            var Content = Pattern(3, 74 * 1024 * 1024);

            var B = new Ext4FsBuilder(88 * 1024 * 1024);
            B.Directory("/", 0, 0, 0x1ED);
            B.File("/big.bin", Content, 0, 0, 0x1A4);

            var Image = B.GetFilesystemImage();

            Assert.True(HasExtentIndexBlock(Image));

            var R = new Ext4FsReader(Image);
            Assert.Equal(Content, R.Read("/big.bin"));
        }

        private static uint LE32(byte[] D, int O) =>
            (uint)(D[O] | (D[O + 1] << 8) | (D[O + 2] << 16) | (D[O + 3] << 24));

        private static int LE16(byte[] D, int O) => D[O] | (D[O + 1] << 8);

        /// <summary>
        /// Scan the inode table for any inode whose extent tree has depth &gt; 0
        /// (i.e. an index block was required). The inode size is taken from the superblock
        /// (ext4 uses 256-byte inodes).
        /// </summary>
        private static bool HasExtentIndexBlock(byte[] Image)
        {
            uint InodeTableLo = LE32(Image, 0x808);
            uint InodesPerGroup = LE32(Image, 0x428);
            int InodeSize = LE16(Image, 0x458);
            if (InodeSize == 0)
                InodeSize = 128;

            long InodeTable = InodeTableLo * 1024L;

            for (uint i = 1; i <= InodesPerGroup; i++)
            {
                long Off = InodeTable + (i - 1) * InodeSize;
                if (Off + 0x64 > Image.Length)
                    break;

                uint Flags = LE32(Image, (int)Off + 0x20);
                if ((Flags & 0x80000) == 0)
                    continue;

                if (LE16(Image, (int)Off + 0x28 + 6) > 0)
                    return true;
            }

            return false;
        }
    }
}
