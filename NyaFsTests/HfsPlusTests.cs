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
using FBlock = NyaFs.Filesystem.Universal.Items.Block;
using FFifo = NyaFs.Filesystem.Universal.Items.Fifo;
using FSocket = NyaFs.Filesystem.Universal.Items.Socket;

namespace NyaFsTests
{
    public class HfsPlusTests
    {
        private const long DefaultSize = 32L * 1024 * 1024;

        private static byte[] ReadFixture(string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "hfsplus", Name);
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

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 37 + 13) & 0xFF)).ToArray();

        private static byte[] Build(LinuxFilesystem Fs, string Name = "NYATEST",
            bool CaseSensitive = false, int Chunk = 0)
        {
            var Builder = new HfsPlusFsBuilder(Fs.FsSize, Name, CaseSensitive, Chunk);
            Populate(Builder, Fs.Fs.Root);
            return Builder.GetFilesystemImage();
        }

        /// <summary>
        /// Populate the builder directly so every supported item type (including
        /// sockets, which BaseFsWriter does not forward) is exercised.
        /// </summary>
        private static void Populate(HfsPlusFsBuilder Builder,
            NyaFs.Filesystem.Universal.Items.Dir Dir)
        {
            Builder.Directory(Dir.Filename, Dir.User, Dir.Group, Dir.Mode);
            Attach(Builder, Dir);

            foreach (var Item in Dir.Items)
            {
                switch (Item.ItemType)
                {
                    case NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory:
                        Populate(Builder, (FDir)Item);
                        break;
                    case NyaFs.Filesystem.Universal.Types.FilesystemItemType.File:
                        Builder.File(Item.Filename, ((FFile)Item).Content,
                            Item.User, Item.Group, Item.Mode);
                        Attach(Builder, Item);
                        break;
                    case NyaFs.Filesystem.Universal.Types.FilesystemItemType.SymLink:
                        Builder.SymLink(Item.Filename, ((FLink)Item).Target,
                            Item.User, Item.Group, Item.Mode);
                        Attach(Builder, Item);
                        break;
                    case NyaFs.Filesystem.Universal.Types.FilesystemItemType.Character:
                        Builder.Char(Item.Filename, ((FChar)Item).Major, ((FChar)Item).Minor,
                            Item.User, Item.Group, Item.Mode);
                        Attach(Builder, Item);
                        break;
                    case NyaFs.Filesystem.Universal.Types.FilesystemItemType.Block:
                        Builder.Block(Item.Filename, ((FBlock)Item).Major, ((FBlock)Item).Minor,
                            Item.User, Item.Group, Item.Mode);
                        Attach(Builder, Item);
                        break;
                    case NyaFs.Filesystem.Universal.Types.FilesystemItemType.Fifo:
                        Builder.Fifo(Item.Filename, Item.User, Item.Group, Item.Mode);
                        Attach(Builder, Item);
                        break;
                    case NyaFs.Filesystem.Universal.Types.FilesystemItemType.Socket:
                        Builder.Socket(Item.Filename, Item.User, Item.Group, Item.Mode);
                        Attach(Builder, Item);
                        break;
                }
            }
        }

        private static void Attach(HfsPlusFsBuilder Builder,
            NyaFs.Filesystem.Universal.FilesystemItem Item)
        {
            foreach (var Xattr in Item.Xattrs)
                Builder.Xattr(Item.Filename, Xattr.Key, Xattr.Value);
        }

        [Fact]
        public void HfsPlus_ReadMkfsReference()
        {
            var Data = ReadFixture("small.img.gz");
            if (Data == null)
                return;

            Assert.True(HfsPlusReader.IsHfsPlus(Data));
            Assert.Equal(NyaFs.ImageFormat.Types.FsType.HfsPlus, FilesystemDetector.DetectFs(Data));
            Assert.NotEqual(NyaFs.ImageFormat.Types.FsType.Hfs, FilesystemDetector.DetectFs(Data));

            var Reader = new HfsPlusReader(Data);
            Assert.Equal("SMALL", Reader.VolumeName);
            Assert.False(Reader.IsCaseSensitive);
            Assert.Empty(Reader.ReadDir("/"));

            Assert.Equal(0x482B, Be16(Data, 1024));
            Assert.Equal(0x1000u, Be32(Data, 1024 + 40));
            Assert.Equal(0xCF, Data[(int)(Be32(Data, 1024 + 272 + 16) * 0x1000) + 14 + 37]);
        }

        [Fact]
        public void HfsPlus_ReadMkfsCaseSensitiveReference()
        {
            var Data = ReadFixture("smallx.img.gz");
            if (Data == null)
                return;

            Assert.True(HfsPlusReader.IsHfsPlus(Data));
            var Reader = new HfsPlusReader(Data);
            Assert.True(Reader.IsCaseSensitive);
            Assert.Equal("SMALLX", Reader.VolumeName);
            Assert.Empty(Reader.ReadDir("/"));

            Assert.Equal(0x4858, Be16(Data, 1024));
            Assert.Equal(5, Be16(Data, 1024 + 2));
            Assert.Equal(0xBC, Data[(int)(Be32(Data, 1024 + 272 + 16) * 0x1000) + 14 + 37]);
        }

        [Fact]
        public void HfsPlus_WriterEmptyVolume()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = DefaultSize;

            var Data = Build(Fs, "EMPTY");
            Assert.Equal(DefaultSize, Data.Length);

            Assert.Equal(0x482B, Be16(Data, 1024));
            Assert.Equal(4, Be16(Data, 1024 + 2));
            Assert.Equal(0x1000u, Be32(Data, 1024 + 40));
            Assert.Equal((uint)(Data.Length / 0x1000), Be32(Data, 1024 + 44));
            Assert.Equal(0x100u, Be32(Data, 1024 + 4) & 0x100u);

            // Alternate volume header in the second-to-last 512-byte sector.
            Assert.Equal(0x482B, Be16(Data, Data.Length - 1024));
            Assert.Equal(Be32(Data, 1024 + 44), Be32(Data, Data.Length - 1024 + 44));

            var Reader = new HfsPlusReader(Data);
            Assert.Equal("EMPTY", Reader.VolumeName);
            Assert.Empty(Reader.ReadDir("/"));

            Assert.True(Reader.TryGetRootFsItem(out uint User, out uint Group, out uint Mode));
            Assert.Equal(0u, User);
            Assert.Equal(0u, Group);
            Assert.Equal(0x1EDu, Mode);

            // The allocation bitmap must mark block 0 and the last block.
            var BitmapBlock = Be32(Data, 1024 + 112 + 16);
            Assert.Equal(0x80, Data[(int)BitmapBlock * 0x1000] & 0x80);
            int LastBit = (int)Be32(Data, 1024 + 44) - 1;
            Assert.NotEqual(0, Data[(int)BitmapBlock * 0x1000 + (LastBit >> 3)] & (0x80 >> (LastBit & 7)));
        }

        private static LinuxFilesystem SampleTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 1000, 1000, 0x1A4,
                Encoding.ASCII.GetBytes("hello hfsplus\n")));
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, Pattern(200000)));
            Fs.Fs.Root.Items.Add(new FFile("empty.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("пустой файл.txt", 1234, 5678, 0x1A0,
                Encoding.UTF8.GetBytes("кириллица\n")));

            Fs.Fs.Root.Items.Add(new FLink("short-link", 0, 0, 0x1FF, "hello.txt"));
            Fs.Fs.Root.Items.Add(new FLink("long-link", 0, 0, 0x1FF,
                new string('a', 900)));
            Fs.Fs.Root.Items.Add(new FChar("ttyS0", 0, 0, 0x1A4) { Major = 1, Minor = 3 });
            Fs.Fs.Root.Items.Add(new FBlock("mmcblk0", 0, 0, 0x1A0) { Major = 8, Minor = 1 });
            Fs.Fs.Root.Items.Add(new FFifo("fifo", 0, 0, 0x1A4));
            Fs.Fs.Root.Items.Add(new FSocket("sock", 0, 0, 0x1A4));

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
        public void HfsPlus_WriterRoundTrip()
        {
            var Fs = SampleTree();
            Fs.FsSize = DefaultSize;

            var Data = Build(Fs);
            Assert.Equal(DefaultSize, Data.Length);
            Assert.True(HfsPlusReader.IsHfsPlus(Data));

            var Reader = new HfsPlusReader(Data);
            var Root = Reader.ReadDir("/");
            Assert.Equal(11, Root.Length);

            var Hello = Assert.Single(Root, E => E.ShortName == "hello.txt");
            Assert.Equal(NyaFs.Filesystem.Universal.Types.FilesystemItemType.File, Hello.NodeType);
            Assert.Equal(1000u, Hello.User);
            Assert.Equal(1000u, Hello.Group);
            Assert.Equal(0x1A4u, Hello.Mode);
            Assert.Equal("hello hfsplus\n", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Equal((uint)200000, Assert.Single(Root, E => E.ShortName == "big.bin").Size);
            Assert.Equal(Pattern(200000), Reader.Read("/big.bin"));
            Assert.Equal(0, Reader.Read("/empty.txt").Length);

            Assert.Equal("кириллица\n", Encoding.UTF8.GetString(Reader.Read("/пустой файл.txt")));
            string CyrillicName = HfsPlusUnicode.Normalize("пустой файл.txt");
            var Cyrillic = Assert.Single(Root, E => E.ShortName == CyrillicName);
            Assert.Equal(1234u, Cyrillic.User);
            Assert.Equal(5678u, Cyrillic.Group);
            Assert.Equal(0x1A0u, Cyrillic.Mode);

            Assert.Equal("hello.txt", Reader.ReadLink("/short-link"));
            Assert.Equal(new string('a', 900), Reader.ReadLink("/long-link"));
            Assert.Equal(NyaFs.Filesystem.Universal.Types.FilesystemItemType.SymLink,
                Assert.Single(Root, E => E.ShortName == "long-link").NodeType);

            Assert.Equal(NyaFs.Filesystem.Universal.Types.FilesystemItemType.Character,
                Assert.Single(Root, E => E.ShortName == "ttyS0").NodeType);
            Assert.Equal(NyaFs.Filesystem.Universal.Types.FilesystemItemType.Block,
                Assert.Single(Root, E => E.ShortName == "mmcblk0").NodeType);
            Assert.Equal(NyaFs.Filesystem.Universal.Types.FilesystemItemType.Fifo,
                Assert.Single(Root, E => E.ShortName == "fifo").NodeType);
            Assert.Equal(NyaFs.Filesystem.Universal.Types.FilesystemItemType.Socket,
                Assert.Single(Root, E => E.ShortName == "sock").NodeType);

            var Char = Reader.ReadDevice("/ttyS0");
            Assert.Equal(1u, Char.Major);
            Assert.Equal(3u, Char.Minor);
            var Block = Reader.ReadDevice("/mmcblk0");
            Assert.Equal(8u, Block.Major);
            Assert.Equal(1u, Block.Minor);

            Assert.Equal(3, Reader.ReadDir("/src").Length);
            Assert.Equal("aaa\n", Encoding.ASCII.GetString(Reader.Read("/src/a.txt")));
            Assert.Equal("bbb\n", Encoding.ASCII.GetString(Reader.Read("/src/b.txt")));
            Assert.Equal("xxx\n", Encoding.ASCII.GetString(Reader.Read("/src/deep/x.txt")));
        }

        [Fact]
        public void HfsPlus_WriterLargeDirectoryAndMultiExtentFile()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = DefaultSize;
            for (int I = 0; I < 320; I++)
                Fs.Fs.Root.Items.Add(new FFile($"file{I:D3}.txt", 10, 20, 0x1A4,
                    Encoding.ASCII.GetBytes("content " + I)));

            Fs.Fs.Root.Items.Add(new FFile("fragmented.bin", 0, 0, 0x1A4, Pattern(300000)));

            // Two-block runs with one-block gaps produce more than eight extents.
            var Data = Build(Fs, "MANY", false, 2);

            var Reader = new HfsPlusReader(Data);
            var Root = Reader.ReadDir("/");
            Assert.Equal(321, Root.Length);
            Assert.Equal("content 0", Encoding.ASCII.GetString(Reader.Read("/file000.txt")));
            Assert.Equal("content 319", Encoding.ASCII.GetString(Reader.Read("/file319.txt")));
            Assert.Equal(Pattern(300000), Reader.Read("/fragmented.bin"));

            // The extents overflow B-tree must contain the extra extents.
            int ExtentsStart = (int)Be32(Data, 1024 + 192 + 16);
            int ExtentsSize = (int)Be32(Data, 1024 + 192 + 4);
            Assert.True(ExtentsSize > 4096, "extents overflow file should contain records");
            Assert.True(ExtentsStart > 0);

            var Big = Assert.Single(Root, E => E.ShortName == "fragmented.bin");
            Assert.Equal((uint)300000, Big.Size);
        }

        [Fact]
        public void HfsPlus_CaseSensitiveVolume()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = DefaultSize;
            Fs.Fs.Root.Items.Add(new FFile("readme.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("a")));
            Fs.Fs.Root.Items.Add(new FFile("README.TXT", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("b")));

            var Data = Build(Fs, "CASE", true);
            Assert.Equal(0x4858, Be16(Data, 1024));
            Assert.Equal(5, Be16(Data, 1024 + 2));

            int CatalogStart = (int)Be32(Data, 1024 + 272 + 16);
            Assert.Equal(0xBC, Data[CatalogStart * 0x1000 + 14 + 37]);

            var Reader = new HfsPlusReader(Data);
            Assert.True(Reader.IsCaseSensitive);
            Assert.Equal("a", Encoding.ASCII.GetString(Reader.Read("/readme.txt")));
            Assert.Equal("b", Encoding.ASCII.GetString(Reader.Read("/README.TXT")));

            // The same tree on HFS+ is a duplicate-name error.
            var Insensitive = new LinuxFilesystem();
            Insensitive.FsSize = DefaultSize;
            Insensitive.Fs.Root.Items.Add(new FFile("readme.txt", 0, 0, 0x1A4, new byte[1]));
            Insensitive.Fs.Root.Items.Add(new FFile("README.TXT", 0, 0, 0x1A4, new byte[1]));
            Assert.Throws<InvalidOperationException>(() => Build(Insensitive, "CASE", false));
        }

        [Fact]
        public void HfsPlus_UnicodeNamesAndDecomposition()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = DefaultSize;
            Fs.Fs.Root.Items.Add(new FFile("ÄÖÜ.txt", 0, 0, 0x1A4, Encoding.UTF8.GetBytes("umlaut")));
            Fs.Fs.Root.Items.Add(new FFile("日本語.txt", 0, 0, 0x1A4, Encoding.UTF8.GetBytes("nihongo")));

            var Data = Build(Fs, "UNICODE");
            var Reader = new HfsPlusReader(Data);
            Assert.Equal("umlaut", Encoding.UTF8.GetString(Reader.Read("/ÄÖÜ.txt")));
            Assert.Equal("nihongo", Encoding.UTF8.GetString(Reader.Read("/日本語.txt")));

            // Decomposed and precomposed forms collide on HFS+.
            var Duplicate = new LinuxFilesystem();
            Duplicate.FsSize = DefaultSize;
            Duplicate.Fs.Root.Items.Add(new FFile("caf\u00E9", 0, 0, 0x1A4, new byte[1]));
            Duplicate.Fs.Root.Items.Add(new FFile("cafe\u0301", 0, 0, 0x1A4, new byte[1]));
            Assert.Throws<InvalidOperationException>(() => Build(Duplicate, "DUP"));

            // A name whose decomposition exceeds 255 units is rejected.
            var TooLong = new LinuxFilesystem();
            TooLong.FsSize = DefaultSize;
            TooLong.Fs.Root.Items.Add(new FFile(new string('\u00C5', 200), 0, 0, 0x1A4, new byte[1]));
            Assert.Throws<InvalidOperationException>(() => Build(TooLong, "LONG"));
        }

        [Fact]
        public void HfsPlus_FastUnicodeCompareTable()
        {
            // Case folding, ignorables and binary (HFSX) comparison.
            Assert.Equal(0, HfsPlusUnicode.Compare("README.TXT", "readme.txt", false));
            Assert.NotEqual(0, HfsPlusUnicode.Compare("README.TXT", "readme.txt", true));

            Assert.Equal(0, HfsPlusUnicode.FastUnicodeCompare("a\u200Cb", "ab"));
            Assert.Equal(0, HfsPlusUnicode.FastUnicodeCompare("АБВ", "абв"));
            Assert.NotEqual(0, HfsPlusUnicode.Compare("АБВ", "абв", true));

            Assert.True(HfsPlusUnicode.FastUnicodeCompare("a", "b") < 0);
            Assert.True(HfsPlusUnicode.FastUnicodeCompare("b", "a") > 0);
            Assert.True(HfsPlusUnicode.FastUnicodeCompare("abc", "abcd") < 0);
            Assert.Equal(0, HfsPlusUnicode.BinaryCompare("abc", "abc"));
            Assert.True(HfsPlusUnicode.BinaryCompare("abc", "abd") < 0);
        }

        [Fact]
        public void HfsPlus_Xattrs()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = DefaultSize;
            Fs.Fs.Root.Items.Add(new FFile("withx.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("x")));
            var File = (FFile)Fs.Fs.Root.Items[0];
            File.Xattrs["user.comment"] = Encoding.UTF8.GetBytes("hello");
            File.Xattrs["security.selinux"] = new byte[] { 1, 2, 3, 4 };
            Fs.Fs.Root.Xattrs["user.root"] = Encoding.ASCII.GetBytes("root-value");

            var Data = Build(Fs, "XATTR");
            var Reader = new HfsPlusReader(Data);

            var Entry = Assert.Single(Reader.ReadDir("/"), E => E.ShortName == "withx.txt");
            Assert.NotNull(Entry.Xattrs);
            Assert.Equal("hello", Encoding.UTF8.GetString(Entry.Xattrs["user.comment"]));
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, Entry.Xattrs["security.selinux"]);

            var Root = Reader.GetRootXattrs();
            Assert.NotNull(Root);
            Assert.Equal("root-value", Encoding.ASCII.GetString(Root["user.root"]));

            // Too large inline values are rejected cleanly.
            var TooLarge = new LinuxFilesystem();
            TooLarge.FsSize = DefaultSize;
            TooLarge.Fs.Root.Items.Add(new FFile("bigx", 0, 0, 0x1A4, new byte[1]));
            ((FFile)TooLarge.Fs.Root.Items[0]).Xattrs["user.big"] = new byte[8000];
            var Builder = new HfsPlusFsBuilder(TooLarge.FsSize, "BIGX");
            Assert.Throws<InvalidOperationException>(() => Builder.Xattr("/bigx", "user.big", new byte[8000]));
        }

        [Fact]
        public void HfsPlus_PluginChecksLimits()
        {
            var Plugin = new HfsPlusFilesystemPlugin();
            var Fs = new LinuxFilesystem();
            Fs.FsSize = DefaultSize;
            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 0, 0, 0x1A4, new byte[1]));
            Assert.True(Plugin.CheckFilesystem(Fs));

            var LongName = new LinuxFilesystem();
            LongName.FsSize = Fs.FsSize;
            LongName.Fs.Root.Items.Add(new FFile(new string('x', 256), 0, 0, 0x1A4, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(LongName));

            var Insensitive = new LinuxFilesystem();
            Insensitive.FsSize = Fs.FsSize;
            Insensitive.Fs.Root.Items.Add(new FFile("A.txt", 0, 0, 0x1A4, new byte[1]));
            Insensitive.Fs.Root.Items.Add(new FFile("a.txt", 0, 0, 0x1A4, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Insensitive));

            Insensitive.SetFilesystemOption("hfsplus", "case-sensitive", "true");
            Assert.True(Plugin.CheckFilesystem(Insensitive));

            var Device = new LinuxFilesystem();
            Device.FsSize = Fs.FsSize;
            Device.Fs.Root.Items.Add(new FChar("dev", 0, 0, 0x1A4) { Major = 300, Minor = 0 });
            Assert.False(Plugin.CheckFilesystem(Device));

            var VolumeName = new LinuxFilesystem();
            VolumeName.FsSize = Fs.FsSize;
            VolumeName.SetFilesystemOption("hfsplus", "name", new string('v', 256));
            Assert.False(Plugin.CheckFilesystem(VolumeName));

            var TooSmall = new LinuxFilesystem();
            TooSmall.FsSize = 64 * 1024;
            Assert.False(Plugin.CheckFilesystem(TooSmall));
        }

        [Fact]
        public void HfsPlus_StoreViaPipeline()
        {
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "nyafs_hfsplus_pipeline.img");
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                var Fs = SampleTree();
                Fs.FsSize = DefaultSize;
                Proc.SetFs(Fs);

                Proc.Process(Parser.ParseScript("t", new[]
                {
                    "set ramfs hfsplus.name PIPEVOL",
                    "set ramfs hfsplus.case-sensitive true",
                    "store \"" + Path + "\" ramfs hfsplus"
                }));

                var Data = File.ReadAllBytes(Path);
                Assert.True(HfsPlusReader.IsHfsPlus(Data));
                Assert.Equal(0x4858, Be16(Data, 1024));

                var Reader = new HfsPlusReader(Data);
                Assert.Equal("PIPEVOL", Reader.VolumeName);
                Assert.Equal(Pattern(200000), Reader.Read("/big.bin"));
                Assert.Equal("aaa\n", Encoding.ASCII.GetString(Reader.Read("/src/a.txt")));
            }
            finally
            {
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
                if (File.Exists(Path))
                    File.Delete(Path);
            }
        }

        private static ushort Be16(byte[] Data, int Offset) =>
            (ushort)((Data[Offset] << 8) | Data[Offset + 1]);

        private static uint Be32(byte[] Data, int Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
            ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];
    }
}
