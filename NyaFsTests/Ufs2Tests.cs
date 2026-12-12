using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.Filesystem.Ufs;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Types;
using System;
using System.IO;
using System.IO.Compression;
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
    /// <summary>
    /// UFS2 (Berkeley Fast Filesystem, 256 byte inodes / 64-bit pointers) tests.
    /// The UFS1 suite lives in <see cref="UfsTests"/> and must stay unchanged.
    /// </summary>
    public class Ufs2Tests
    {
        private const long TestSize = 64L << 20;

        private static byte[] ReadFixture(string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "ufs2", Name);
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

        private static byte[] Pattern64(long Length, int Mul = 37, int Add = 13)
        {
            var Res = new byte[Length];
            for (long I = 0; I < Length; I++)
                Res[I] = (byte)((I * Mul + Add) & 0xFF);

            return Res;
        }

        /// <summary>
        /// Populate the builder directly so every supported item type (including
        /// sockets, which BaseFsWriter does not forward) is exercised.
        /// </summary>
        private static void Populate(UfsFsBuilder Builder, FDir Dir)
        {
            Builder.Directory(Dir.Filename, Dir.User, Dir.Group, Dir.Mode);

            foreach (var Item in Dir.Items)
            {
                switch (Item.ItemType)
                {
                    case FilesystemItemType.Directory:
                        Populate(Builder, (FDir)Item);
                        break;
                    case FilesystemItemType.File:
                        Builder.File(Item.Filename, ((FFile)Item).Content, Item.User, Item.Group, Item.Mode);
                        break;
                    case FilesystemItemType.SymLink:
                        Builder.SymLink(Item.Filename, ((FLink)Item).Target, Item.User, Item.Group, Item.Mode);
                        break;
                    case FilesystemItemType.Character:
                        Builder.Char(Item.Filename, ((FChar)Item).Major, ((FChar)Item).Minor,
                            Item.User, Item.Group, Item.Mode);
                        break;
                    case FilesystemItemType.Block:
                        Builder.Block(Item.Filename, ((FBlock)Item).Major, ((FBlock)Item).Minor,
                            Item.User, Item.Group, Item.Mode);
                        break;
                    case FilesystemItemType.Fifo:
                        Builder.Fifo(Item.Filename, Item.User, Item.Group, Item.Mode);
                        break;
                    case FilesystemItemType.Socket:
                        Builder.Socket(Item.Filename, Item.User, Item.Group, Item.Mode);
                        break;
                }
            }
        }

        private static UfsFsBuilder CreateBuilder(LinuxFilesystem Fs, string Label = "NYAUFS2") =>
            new UfsFsBuilder(Fs.FsSize, Label, 2);

        private static byte[] Build(LinuxFilesystem Fs, string Label = "NYAUFS2")
        {
            var Builder = CreateBuilder(Fs, Label);
            Populate(Builder, Fs.Fs.Root);
            return Builder.GetFilesystemImage();
        }

        private static LinuxFilesystem Tree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;

            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("hello ufs2")));
            Fs.Fs.Root.Items.Add(new FFile("empty.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("one.bin", 7, 9, 0x1A4, new byte[] { 0x42 }));
            Fs.Fs.Root.Items.Add(new FFile("block.bin", 0, 0, 0x1A4, Pattern64(4096)));
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, Pattern64(3L * 1024 * 1024 + 17)));
            Fs.Fs.Root.Items.Add(new FFile("frag.bin", 0, 0, 0x1A4, Pattern64(5000, 3, 1)));
            Fs.Fs.Root.Items.Add(new FFile("exact.bin", 0, 0, 0x1A4, Pattern64(12 * 8192)));

            var Dir = new FDir("dir", 0, 0, 0x1ED);
            Dir.Items.Add(new FFile("dir/a.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("aaa")));
            Dir.Items.Add(new FFile("dir/b.txt", 1000, 1000, 0x1E8, Encoding.ASCII.GetBytes("bbb")));
            Fs.Fs.Root.Items.Add(Dir);

            var Nested = new FDir("dir/nested", 0, 0, 0x1ED);
            Nested.Items.Add(new FFile("dir/nested/deep.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("deep")));
            Dir.Items.Add(Nested);

            Fs.Fs.Root.Items.Add(new FDir("emptydir", 0, 0, 0x1ED));
            Fs.Fs.Root.Items.Add(new FFile(new string('n', 200), 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("long")));

            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "hello.txt"));
            Fs.Fs.Root.Items.Add(new FLink("link119", 0, 0, 0x1FF, new string('a', 119)));
            Fs.Fs.Root.Items.Add(new FLink("link120", 0, 0, 0x1FF, new string('b', 120)));
            Fs.Fs.Root.Items.Add(new FLink("longlink", 0, 0, 0x1FF,
                string.Join("/", Enumerable.Repeat("target-segment", 40))));

            var Char = new FChar("console", 0, 0, 0x1B6) { Major = 1, Minor = 3 };
            Fs.Fs.Root.Items.Add(Char);
            var Block = new FBlock("disk", 0, 0, 0x1B6) { Major = 8, Minor = 1 };
            Fs.Fs.Root.Items.Add(Block);
            Fs.Fs.Root.Items.Add(new FFifo("fifo", 0, 0, 0x1A4));
            Fs.Fs.Root.Items.Add(new FSocket("sock", 0, 0, 0x1A4));

            var Many = new FDir("many", 0, 0, 0x1ED);
            for (int I = 0; I < 320; I++)
                Many.Items.Add(new FFile("many/file-" + I.ToString("D3") + ".txt", 0, 0, 0x1A4,
                    Encoding.ASCII.GetBytes("payload " + I)));
            Fs.Fs.Root.Items.Add(Many);

            return Fs;
        }

        private static void CheckTree(UfsReader Reader, bool ExpectSocket = true)
        {
            Assert.Equal(2, Reader.Version);
            Assert.Equal("hello ufs2", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Empty(Reader.Read("/empty.txt"));
            Assert.Equal(new byte[] { 0x42 }, Reader.Read("/one.bin"));
            Assert.Equal(Pattern64(4096), Reader.Read("/block.bin"));
            Assert.Equal(Pattern64(3L * 1024 * 1024 + 17), Reader.Read("/big.bin"));
            Assert.Equal(Pattern64(5000, 3, 1), Reader.Read("/frag.bin"));
            Assert.Equal(Pattern64(12 * 8192), Reader.Read("/exact.bin"));
            Assert.Equal("aaa", Encoding.ASCII.GetString(Reader.Read("/dir/a.txt")));
            Assert.Equal("bbb", Encoding.ASCII.GetString(Reader.Read("/dir/b.txt")));
            Assert.Equal("deep", Encoding.ASCII.GetString(Reader.Read("/dir/nested/deep.txt")));
            Assert.Equal("long", Encoding.ASCII.GetString(
                Reader.Read("/" + new string('n', 200))));

            Assert.Equal("hello.txt", Reader.ReadLink("/link"));
            Assert.Equal(new string('a', 119), Reader.ReadLink("/link119"));
            Assert.Equal(new string('b', 120), Reader.ReadLink("/link120"));
            Assert.Equal(string.Join("/", Enumerable.Repeat("target-segment", 40)),
                Reader.ReadLink("/longlink"));

            var Char = Reader.ReadDevice("/console");
            Assert.Equal(1u, Char.Major);
            Assert.Equal(3u, Char.Minor);
            var Block = Reader.ReadDevice("/disk");
            Assert.Equal(8u, Block.Major);
            Assert.Equal(1u, Block.Minor);

            Assert.Equal(FilesystemItemType.Fifo,
                Reader.ReadDir("/").Single(E => E.Path == "/fifo").NodeType);
            if (ExpectSocket)
                Assert.Equal(FilesystemItemType.Socket,
                    Reader.ReadDir("/").Single(E => E.Path == "/sock").NodeType);
            else
                Assert.DoesNotContain(Reader.ReadDir("/"), E => E.Path == "/sock");

            Assert.Equal(320, Reader.ReadDir("/many").Length);
            Assert.Equal("payload 319",
                Encoding.ASCII.GetString(Reader.Read("/many/file-319.txt")));

            var Root = Reader.ReadDir("/");
            Assert.Contains(Root, E => E.Path == "/dir" && E.NodeType == FilesystemItemType.Directory);
            Assert.Equal(3, Reader.ReadDir("/dir").Length);
            Assert.Empty(Reader.ReadDir("/emptydir"));

            var One = Root.Single(E => E.Path == "/one.bin");
            Assert.Equal(7u, One.User);
            Assert.Equal(9u, One.Group);
            Assert.Equal(0x1A4u, One.Mode);

            Assert.True(Reader.TryGetRootFsItem(out uint RootUser, out uint RootGroup, out uint RootMode));
            Assert.Equal(0u, RootUser);
            Assert.Equal(0x1EDu, RootMode);

            Assert.True(Reader.IsComplete);
        }

        // --------------------------------------------------------------- writer

        [Fact]
        public void Ufs2_WriterRoundTrip()
        {
            var Fs = Tree();
            Fs.FsSize = TestSize;

            var Builder = CreateBuilder(Fs, "NYATEST2");
            Assert.Equal(2, Builder.Version);
            Assert.Equal(256, Builder.InodeSize);
            Assert.True(Builder.CheckFilesystem(Fs));

            var Data = Build(Fs, "NYATEST2");
            Assert.Equal(TestSize, Data.LongLength);
            Assert.True(UfsReader.IsUfs2(Data));
            Assert.Equal(2, UfsReader.Detect(Data));
            Assert.False(UfsReader.IsUfs1(Data));

            var Reader = new UfsReader(Data);
            Assert.Equal("NYATEST2", Reader.VolumeName);
            CheckTree(Reader);
        }

        [Fact]
        public void Ufs2_WriterEmptyFilesystem()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = UfsFsBuilder.MinimumBytes;
            Fs.Fs.Root.Mode = 0x1ED;

            var Builder = CreateBuilder(Fs, "EMPTY2");
            Assert.True(Builder.CheckFilesystem(Fs));
            var Data = Build(Fs, "EMPTY2");

            Assert.Equal(UfsFsBuilder.MinimumBytes, Data.LongLength);
            var Reader = new UfsReader(Data);
            Assert.Equal(2, Reader.Version);
            Assert.Empty(Reader.ReadDir("/"));
            Assert.True(Reader.TryGetRootFsItem(out uint User, out uint Group, out uint Mode));
            Assert.Equal(0x1EDu, Mode);
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Ufs2_WriterAutoSize()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 0;
            Fs.Fs.Root.Items.Add(new FFile("data.bin", 0, 0, 0x1A4, Pattern64(8L << 20)));

            var Data = Build(Fs, "AUTO2");
            Assert.True(Data.LongLength >= (8L << 20));
            Assert.True(Data.LongLength >= UfsFsBuilder.MinimumBytes);
            Assert.Equal(0, Data.LongLength % UfsFsBuilder.BlockSize);
            Assert.True(UfsReader.IsUfs2(Data));
            Assert.Equal("AUTO2", new UfsReader(Data).VolumeName);
            Assert.Equal(Pattern64(8L << 20), new UfsReader(Data).Read("/data.bin"));
        }

        [Fact]
        public void Ufs2_WriterIndirectBoundaries()
        {
            // 12 blocks = direct limit; +1 byte needs the single indirect block,
            // > 12 + 1024 blocks (8.4 MB) needs the double indirect block.
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 96L << 20;
            Fs.Fs.Root.Items.Add(new FFile("direct.bin", 0, 0, 0x1A4, Pattern64(12L * 8192, 5, 3)));
            Fs.Fs.Root.Items.Add(new FFile("single.bin", 0, 0, 0x1A4, Pattern64(12L * 8192 + 1, 7, 1)));
            Fs.Fs.Root.Items.Add(new FFile("double.bin", 0, 0, 0x1A4, Pattern64(12L * 8192 * 40 + 33, 11, 2)));

            var Reader = new UfsReader(Build(Fs, "INDIRECT2"));
            Assert.Equal(2, Reader.Version);
            Assert.Equal(Pattern64(12L * 8192, 5, 3), Reader.Read("/direct.bin"));
            Assert.Equal(Pattern64(12L * 8192 + 1, 7, 1), Reader.Read("/single.bin"));
            Assert.Equal(Pattern64(12L * 8192 * 40 + 33, 11, 2), Reader.Read("/double.bin"));
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Ufs2_WriterMultipleCylinderGroups()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 128L << 20;

            var Dir = new FDir("files", 0, 0, 0x1ED);
            for (int I = 0; I < 500; I++)
                Dir.Items.Add(new FFile("files/f" + I.ToString("D4"), 0, 0, 0x1A4,
                    Pattern64(1000 + I, I + 1, 3)));
            Fs.Fs.Root.Items.Add(Dir);

            var Data = Build(Fs, "BIG2");
            Assert.Equal(128L << 20, Data.LongLength);

            var Reader = new UfsReader(Data);
            Assert.Equal(500, Reader.ReadDir("/files").Length);
            Assert.Equal(Pattern64(1000 + 499, 500, 3), Reader.Read("/files/f0499"));
            Assert.Equal(Pattern64(1000, 1, 3), Reader.Read("/files/f0000"));
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Ufs2_WriterMultiExtentFile()
        {
            // 60 MB does not fit into the data area of one cylinder group of a
            // 128 MiB volume, so the file must be described by several runs and
            // by single/double indirect blocks.
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 128L << 20;
            Fs.Fs.Root.Items.Add(new FFile("huge.bin", 0, 0, 0x1A4, Pattern64(60L << 20, 11, 7)));
            Fs.Fs.Root.Items.Add(new FFile("tail.bin", 0, 0, 0x1A4, Pattern64(2L << 20, 3, 1)));

            var Data = Build(Fs, "EXTENTS2");
            var Reader = new UfsReader(Data);
            Assert.Equal(Pattern64(60L << 20, 11, 7), Reader.Read("/huge.bin"));
            Assert.Equal(Pattern64(2L << 20, 3, 1), Reader.Read("/tail.bin"));
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Ufs2_WriterManyEntriesInOneDirectory()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = UfsFsBuilder.MinimumBytes;

            var Dir = new FDir("big", 0, 0, 0x1ED);
            for (int I = 0; I < 400; I++)
                Dir.Items.Add(new FFile("big/entry-" + I.ToString("D4") + ".txt", 0, 0, 0x1A4,
                    Encoding.ASCII.GetBytes("e" + I)));
            Fs.Fs.Root.Items.Add(Dir);

            var Reader = new UfsReader(Build(Fs, "MANY2"));
            Assert.Equal(400, Reader.ReadDir("/big").Length);
            Assert.Equal("e399", Encoding.ASCII.GetString(Reader.Read("/big/entry-0399.txt")));
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Ufs2_WriterDeviceNumbers()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = UfsFsBuilder.MinimumBytes;
            Fs.Fs.Root.Items.Add(new FChar("c", 0, 0, 0x1B6) { Major = 0x1234, Minor = 0xFE });
            Fs.Fs.Root.Items.Add(new FBlock("b", 0, 0, 0x1B6) { Major = 259, Minor = 7 });

            var Reader = new UfsReader(Build(Fs, "DEVS2"));
            Assert.Equal(0x1234u, Reader.ReadDevice("/c").Major);
            Assert.Equal(0xFEu, Reader.ReadDevice("/c").Minor);
            Assert.Equal(259u, Reader.ReadDevice("/b").Major);
            Assert.Equal(7u, Reader.ReadDevice("/b").Minor);
        }

        [Fact]
        public void Ufs2_WriterRejectsUnsupported()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;
            Fs.Fs.Root.Items.Add(new FDir(new string('d', 300), 0, 0, 0x1ED));
            Assert.False(CreateBuilder(Fs, "BAD").CheckFilesystem(Fs));

            var Fs2 = new LinuxFilesystem();
            Fs2.FsSize = TestSize;
            Fs2.Fs.Root.Items.Add(new FChar("dev", 0, 0, 0x1B6) { Major = 1, Minor = 0x100 });
            Assert.False(CreateBuilder(Fs2, "BAD").CheckFilesystem(Fs2));

            var Fs3 = new LinuxFilesystem();
            Fs3.FsSize = TestSize;
            var File = new FFile("x.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("x"));
            File.Xattrs["user.k"] = Encoding.ASCII.GetBytes("v");
            Fs3.Fs.Root.Items.Add(File);
            Assert.False(CreateBuilder(Fs3, "BAD").CheckFilesystem(Fs3));

            var Fs4 = new LinuxFilesystem();
            Fs4.FsSize = TestSize;
            Assert.False(CreateBuilder(Fs4, new string('v', 33)).CheckFilesystem(Fs4));

            var Fs5 = new LinuxFilesystem();
            Fs5.FsSize = TestSize;
            Fs5.Fs.Root.Items.Add(new FFile("same.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs5.Fs.Root.Items.Add(new FFile("same.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(CreateBuilder(Fs5, "DUP").CheckFilesystem(Fs5));

            var Fs6 = new LinuxFilesystem();
            Fs6.FsSize = TestSize;
            Fs6.Fs.Root.Items.Add(new FFile("", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(CreateBuilder(Fs6, "EMPTYNAME").CheckFilesystem(Fs6));
        }

        [Fact]
        public void Ufs2_WriterTooSmallForContent()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = UfsFsBuilder.MinimumBytes;
            Fs.Fs.Root.Items.Add(new FFile("data.bin", 0, 0, 0x1A4, Pattern64(40L << 20)));

            var Builder = CreateBuilder(Fs, "SMALL2");
            Populate(Builder, Fs.Fs.Root);
            Assert.Throws<InvalidOperationException>(() => Builder.GetFilesystemImage());
        }

        [Fact]
        public void Ufs2_WriterSuperblockLayout()
        {
            // Locks down the on-disk layout (superblock at 65536, 256 byte inodes,
            // UFS2 cylinder group maps) against accidental regressions.
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;
            Fs.Fs.Root.Items.Add(new FFile("a.txt", 1, 2, 0x1A4, Encoding.ASCII.GetBytes("a")));

            var Data = Build(Fs, "LAYOUT");

            int Sb = UfsSuperblock.OffsetUfs2;
            Assert.Equal(UfsConstants.MagicUfs2, UfsReader.ReadU32(Data, Sb + UfsSuperblock.Magic));
            Assert.NotEqual(UfsConstants.MagicUfs2, UfsReader.ReadU32(Data, UfsSuperblock.Offset + UfsSuperblock.Magic));

            Assert.Equal(8192u, UfsReader.ReadU32(Data, Sb + UfsSuperblock.Bsize));
            Assert.Equal(1024u, UfsReader.ReadU32(Data, Sb + UfsSuperblock.Fsize));
            Assert.Equal(8u, UfsReader.ReadU32(Data, Sb + UfsSuperblock.Frag));
            Assert.Equal(72u, UfsReader.ReadU32(Data, Sb + UfsSuperblock.Sblkno));
            Assert.Equal(80u, UfsReader.ReadU32(Data, Sb + UfsSuperblock.Cblkno));
            Assert.Equal(88u, UfsReader.ReadU32(Data, Sb + UfsSuperblock.Iblkno));
            Assert.Equal(32u, UfsReader.ReadU32(Data, Sb + UfsSuperblock.Inopb));
            Assert.Equal((ulong)UfsSuperblock.OffsetUfs2, UfsReader.ReadU64(Data, Sb + UfsSuperblock.SbLockLoc));
            Assert.Equal(0u, UfsReader.ReadU32(Data, Sb + UfsSuperblock.OldCpg));
            Assert.Equal(0u, UfsReader.ReadU32(Data, Sb + UfsSuperblock.OldInodeFmt));
            Assert.Equal((uint)Ufs2Dinode.SymlinkBlockBytes,
                UfsReader.ReadU32(Data, Sb + UfsSuperblock.MaxSymlinkLen));

            int Ipg = (int)UfsReader.ReadU32(Data, Sb + UfsSuperblock.Ipg);
            int Fpg = (int)UfsReader.ReadU32(Data, Sb + UfsSuperblock.Fpg);
            int Cg = 80 * 1024;
            Assert.Equal(UfsConstants.CgMagic, UfsReader.ReadU32(Data, Cg + UfsCylinderGroup.Magic));
            Assert.Equal((uint)UfsCylinderGroup.IusedBaseUfs2, UfsReader.ReadU32(Data, Cg + UfsCylinderGroup.IusedOff));
            Assert.Equal((uint)(UfsCylinderGroup.IusedBaseUfs2 + (Ipg + 7) / 8),
                UfsReader.ReadU32(Data, Cg + UfsCylinderGroup.FreeOff));

            int FreeOff = UfsCylinderGroup.IusedBaseUfs2 + (Ipg + 7) / 8;
            int FreeBytes = (Fpg + 7) / 8;
            Assert.Equal((uint)(FreeOff + FreeBytes - 4), UfsReader.ReadU32(Data, Cg + UfsCylinderGroup.ClusterSumOff));
            Assert.Equal((uint)(FreeOff + FreeBytes - 4 + 9 * 4), UfsReader.ReadU32(Data, Cg + UfsCylinderGroup.ClusterOff));
            Assert.True(UfsReader.ReadU32(Data, Sb + UfsSuperblock.CgSize) <= 8192u);

            // Root inode lives at iblkno, is a directory, and its first data block
            // starts with the "." entry (ino 2, DT_DIR).
            int RootInode = 88 * 1024 + 2 * 256;
            Assert.Equal(0x4000u | 0x1EDu, UfsReader.ReadU16(Data, RootInode + Ufs2Dinode.Mode));
            ulong RootBlock = UfsReader.ReadU64(Data, RootInode + Ufs2Dinode.Db);
            Assert.NotEqual(0ul, RootBlock);
            int DirOff = (int)RootBlock * 1024;
            Assert.Equal(2u, UfsReader.ReadU32(Data, DirOff));
            Assert.Equal((byte)'.', Data[DirOff + 8]);
            Assert.Equal(4, Data[DirOff + 6]);
        }

        // --------------------------------------------------------------- reader

        [Fact]
        public void Ufs2_ReadMakefsFixture()
        {
            var Data = ReadFixture("ufs2-64m.img.gz");
            if (Data == null)
                return;

            Assert.True(UfsReader.IsUfs2(Data));
            Assert.Equal(2, UfsReader.Detect(Data));

            var Reader = new UfsReader(Data);
            Assert.Equal(2, Reader.Version);
            Assert.True(Reader.TryGetRootFsItem(out uint User, out uint Group, out uint Mode));
            Assert.Equal(0u, User);
            // makefs creates its own images with 0555 permissions and zero ownership.
            Assert.Equal(0x16Du, Mode);

            Assert.Equal("hello ufs2\n", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Equal("nested\n", Encoding.ASCII.GetString(Reader.Read("/sub/nested.txt")));
            Assert.Equal(Pattern64(3L * 1024 * 1024 + 17), Reader.Read("/big.bin"));

            Assert.Equal(300, Reader.ReadDir("/many").Length);
            Assert.Equal("entry 000\n",
                Encoding.ASCII.GetString(Reader.Read("/many/file-000.txt")));
            Assert.Equal("entry 299\n",
                Encoding.ASCII.GetString(Reader.Read("/many/file-299.txt")));

            var ModeEntry = Reader.ReadDir("/").Single(E => E.Path == "/mode.txt");
            Assert.Equal(0u, ModeEntry.User);
            Assert.Equal(0u, ModeEntry.Group);
            Assert.Equal(0x16Du, ModeEntry.Mode);

            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Ufs2_ReaderRejectsGarbage()
        {
            Assert.Equal(0, UfsReader.Detect(new byte[0x3000]));
            Assert.Equal(0, UfsReader.Detect(null));
            Assert.False(UfsReader.IsUfs1(new byte[0x3000]));
            Assert.False(UfsReader.IsUfs2(new byte[0x3000]));

            // A UFS1 superblock in which only the magic was changed to the UFS2 one
            // must not be accepted (UFS2 requires a superblock at 65536).
            var Data = ReadFixture("ufs2-64m.img.gz");
            if (Data != null)
            {
                var Grafted = (byte[])Data.Clone();
                UfsFsBuilder.WriteU32(Grafted, UfsSuperblock.OffsetUfs2 + UfsSuperblock.Magic, 0);
                Assert.Equal(0, UfsReader.Detect(Grafted));
                Assert.Throws<InvalidOperationException>(() => new UfsReader(Grafted));
            }
        }

        [Fact]
        public void Ufs2_ReaderRoundTripThroughWriter()
        {
            var Fs = Tree();
            Fs.FsSize = TestSize;
            var Data = Build(Fs, "ROUND2");

            var Plugin = CreatePlugin();
            var Reader = Plugin.GetFilesystemReader(Data);
            var Loaded = new LinuxFilesystem();
            Reader.ReadToFs(Loaded);

            Assert.Equal(FsType.Ufs2, Loaded.FilesystemType);
            var LoadedRoot = Loaded.Fs.Root;
            Assert.Equal("hello ufs2", Encoding.ASCII.GetString(
                (LoadedRoot.Items.First(I => I.ShortFilename == "hello.txt") as FFile).Content));
            Assert.Equal(Pattern64(3L * 1024 * 1024 + 17),
                (LoadedRoot.Items.First(I => I.ShortFilename == "big.bin") as FFile).Content);

            // Rebuild from the imported tree and re-read it.
            Loaded.FsSize = TestSize;
            var Again = Build(Loaded, "ROUND2");
            CheckTree(new UfsReader(Again), false);
        }

        // -------------------------------------------------------------- plugins

        [Fact]
        public void Ufs2_PluginStorePipeline()
        {
            var Fs = Tree();
            Fs.FsSize = UfsFsBuilder.MinimumBytes * 2;

            var Plugin = CreatePlugin();
            Assert.Equal(FsType.Ufs2, Plugin.FsType);
            Assert.Equal("ufs2", Plugin.Format);
            Assert.Contains("ufs-2", Plugin.Aliases);
            Assert.Contains("ffs2", Plugin.Aliases);
            Assert.True(Plugin.SupportRead);
            Assert.True(Plugin.SupportWrite);
            Assert.True(Plugin.CheckFilesystem(Fs));

            var Writer = Plugin.GetFilesystemWriter(Fs);
            Assert.NotNull(Writer);
            Writer.WriteFs(Fs);

            var Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.True(UfsReader.IsUfs2(Image));

            // BaseFsWriter (used by the plugin) does not forward sockets; every
            // other item type must survive the pipeline.
            var Reader = Plugin.GetFilesystemReader(Image);
            var Loaded = new LinuxFilesystem();
            Reader.ReadToFs(Loaded);
            Assert.Equal(FsType.Ufs2, Loaded.FilesystemType);
            Assert.Equal("hello ufs2",
                Encoding.ASCII.GetString((Loaded.Fs.Root.Items
                    .First(I => I.ShortFilename == "hello.txt") as FFile).Content));
            Assert.Equal(320, (Loaded.Fs.Root.Items
                .First(I => I.ShortFilename == "many") as FDir).Items.Count);
            Assert.Contains(Loaded.Fs.Root.Items, I => I.ShortFilename == "fifo");
            Assert.DoesNotContain(Loaded.Fs.Root.Items, I => I.ShortFilename == "sock");
        }

        [Fact]
        public void Ufs2_PluginDetectionPreferredOverUfs1()
        {
            var Data = ReadFixture("ufs2-64m.img.gz");
            if (Data == null)
                return;

            var Plugin = FilesystemDetector.DetectFilesystemPlugin(Data);
            Assert.NotNull(Plugin);
            Assert.Equal(FsType.Ufs2, Plugin.FsType);
            Assert.Equal("ufs2", Plugin.Format);

            // The UFS1 plugin must not claim a UFS2 volume.
            var Ufs1Plugin = new NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins.UfsFilesystemPlugin();
            Assert.False(Ufs1Plugin.DetectFilesystem(new NyaFs.ImageFormat.ImageData(Data)));
        }

        [Fact]
        public void Ufs2_PluginWriterRoundTripFromFixture()
        {
            var Data = ReadFixture("ufs2-64m.img.gz");
            if (Data == null)
                return;

            var Plugin = FilesystemDetector.DetectFilesystemPlugin(Data);
            Assert.NotNull(Plugin);
            Assert.Equal(FsType.Ufs2, Plugin.FsType);

            var Fs = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Data).ReadToFs(Fs);

            var Writer = Plugin.GetFilesystemWriter(Fs);
            Assert.NotNull(Writer);
            Writer.WriteFs(Fs);

            var Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.True(UfsReader.IsUfs2(Image));

            var Reader = new UfsReader(Image);
            Assert.Equal(2, Reader.Version);
            Assert.Equal(300, Reader.ReadDir("/many").Length);
            Assert.Equal(Pattern64(3L * 1024 * 1024 + 17), Reader.Read("/big.bin"));
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Ufs2_PluginOptionValidation()
        {
            var Plugin = CreatePlugin();

            var Fs = new LinuxFilesystem();
            Assert.True(Plugin.TryApplyOption(Fs, "name", "MYVOL2", out string Error));
            Assert.Equal("MYVOL2", Fs.GetFilesystemOption("ufs2", "name"));
            Assert.False(Plugin.TryApplyOption(Fs, "bogus", "x", out Error));
            Assert.Contains("bogus", Error);

            Fs.FsSize = UfsFsBuilder.MinimumBytes;
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal("MYVOL2", new UfsReader(Image).VolumeName);
            Assert.Equal(2, UfsReader.Detect(Image));
        }

        [Fact]
        public void Ufs2_PluginRejectsSmallVolume()
        {
            var Plugin = CreatePlugin();
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 16L << 20;

            Assert.False(Plugin.CheckFilesystem(Fs));
        }

        [Fact]
        public void Ufs2_ImageSizeSuggestion()
        {
            var Fs = Tree();
            Fs.FsSize = 0;
            long Size = UfsFsBuilder.ImageSize(Fs);

            Assert.True(Size >= UfsFsBuilder.MinimumBytes);
            Assert.True(Size >= (3L << 20));
            Assert.Equal(0, Size % UfsFsBuilder.BlockSize);

            var Data = Build(Fs, "SUGGEST2");
            Assert.Equal(Size, Data.LongLength);
            Assert.Equal(Pattern64(3L * 1024 * 1024 + 17), new UfsReader(Data).Read("/big.bin"));
        }

        private static NyaFs.ImageFormat.Plugins.Base.FilesystemPlugin CreatePlugin() =>
            new NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins.Ufs2FilesystemPlugin();
    }
}
