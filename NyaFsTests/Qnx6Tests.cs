using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFsAncientFs;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;
using FChar = NyaFs.Filesystem.Universal.Items.Char;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using FLink = NyaFs.Filesystem.Universal.Items.SymLink;

namespace NyaFsTests
{
    public class Qnx6Tests
    {
        private const int HeaderSize = 0x4000;
        private const string LongFileName =
            "very_long_file_name_that_will_never_fit_in_a_regular_directory_entry.txt";
        private const string LongDirectoryName =
            "a_directory_with_a_long_name_here";

        private static byte[] Fixture(bool BigEndian)
        {
            string Name = BigEndian ? "qnx6-be.img.gz" : "qnx6-le.img.gz";
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "qnx6", Name);
            Assert.True(System.IO.File.Exists(Path), "Missing fixture " + Path);
            using var Stream = System.IO.File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 23 + 9) & 0xFF)).ToArray();

        private static LinuxFilesystem SampleTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.User = 1000;
            Fs.Fs.Root.Group = 100;
            Fs.Fs.Root.Mode = 0x1FD; // 0775
            Fs.Fs.Root.Created = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            Fs.Fs.Root.Modified = new DateTime(2020, 1, 2, 3, 4, 6, DateTimeKind.Utc);

            var Hello = new FFile("hello.txt", 1234, 56, 0x1B4, Encoding.UTF8.GetBytes("hello qnx6\n"));
            Hello.Created = new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc);
            Hello.Modified = new DateTime(2021, 5, 6, 7, 8, 10, DateTimeKind.Utc);
            Fs.Fs.Root.Items.Add(Hello);
            Fs.Fs.Root.Items.Add(new FFile("empty.bin", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("short.bin", 10, 20, 0x1A4, Pattern(3000)));
            Fs.Fs.Root.Items.Add(new FFile(LongFileName, 0, 0, 0x1A4, Encoding.ASCII.GetBytes("long name data\n")));
            Fs.Fs.Root.Items.Add(new FFile("this_name_is_longer_than_27", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("medium name\n")));
            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "subdir/nested.txt"));
            Fs.Fs.Root.Items.Add(new FFile("hard1", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("hardlink data\n")) { HardlinkId = 77 });
            Fs.Fs.Root.Items.Add(new FDir(".boot", 0, 0, 0x1C0));
            Fs.Fs.Root.Items.Add(new FFile(".altboot", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("alt boot\n")));

            var Sub = new FDir("subdir", 0, 0, 0x1ED);
            Sub.Items.Add(new FFile("subdir/nested.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("nested\n")));
            Sub.Items.Add(new FFile("subdir/hard2", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("hardlink data\n")) { HardlinkId = 77 });
            var Deep = new FDir(LongDirectoryName, 0, 0, 0x1ED);
            Deep.Items.Add(new FFile(LongDirectoryName + "/deep.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("deep\n")));
            Sub.Items.Add(Deep);
            Fs.Fs.Root.Items.Add(Sub);
            return Fs;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Reader_ReadsRealFixtures(bool BigEndian)
        {
            var Data = Fixture(BigEndian);
            Assert.True(Qnx6Reader.IsQnx6(Data));
            var Plugin = new Qnx6FilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[4096])));

            var Reader = new Qnx6Reader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal(1024, Reader.BlockSize);
            Assert.Equal(496, Reader.TotalBlocksCount);
            Assert.Equal(467, Reader.FreeBlocks);
            Assert.Equal(64, Reader.TotalInodesCount);
            Assert.Equal(55, Reader.FreeInodes);
            Assert.Equal(BigEndian, Reader.BigEndian);
            Assert.False(Reader.IsMmi);
            Assert.True(Reader.TryGetRootFsItem(out uint User, out uint Group, out uint Mode));
            Assert.Equal(0u, User);
            Assert.Equal(0u, Group);
            Assert.Equal(0x1FDu, Mode); // 0775

            var Root = Reader.ReadDir("/");
            Assert.Equal(7, Root.Length);
            var Boot = Root.Single(E => E.ShortName == ".boot");
            Assert.Equal(FilesystemItemType.Directory, Boot.NodeType);
            Assert.Equal(0x1C0u, Boot.Mode); // 0700
            Assert.Empty(Reader.ReadDir("/.boot"));

            var FileTxt = Root.Single(E => E.ShortName == "file.txt");
            Assert.Equal(FilesystemItemType.File, FileTxt.NodeType);
            Assert.Equal(0x1B4u, FileTxt.Mode); // 0664
            Assert.Equal(13u, FileTxt.Size);
            Assert.Equal("wow much qnx\n", Encoding.ASCII.GetString(Reader.Read("/file.txt")));
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700575909).UtcDateTime, FileTxt.Created);
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700575909).UtcDateTime, FileTxt.Modified);

            var DirEntry = Root.Single(E => E.ShortName == "directory");
            Assert.Equal(FilesystemItemType.Directory, DirEntry.NodeType);
            Assert.Equal(0x1FDu, DirEntry.Mode);
            var Sub = Reader.ReadDir("/directory");
            Assert.Single(Sub);
            Assert.Equal("another.txt", Sub[0].ShortName);
            Assert.Equal(14u, Sub[0].Size);
            Assert.Equal("very realtime\n", Encoding.ASCII.GetString(Reader.Read("/directory/another.txt")));

            var Link = Root.Single(E => E.ShortName == "symlink.txt");
            Assert.Equal(FilesystemItemType.SymLink, Link.NodeType);
            Assert.Equal("directory/another.txt", Reader.ReadLink("/symlink.txt"));
            var DirLink = Root.Single(E => E.ShortName == "dir");
            Assert.Equal(FilesystemItemType.SymLink, DirLink.NodeType);
            Assert.Equal("directory", Reader.ReadLink("/dir"));

            var Long1 = Root.Single(E => E.ShortName == LongFileName);
            Assert.Equal(22u, Long1.Size);
            Assert.Equal("very long file indeed\n", Encoding.ASCII.GetString(Reader.Read("/" + LongFileName)));
            var Long2 = Root.Single(E => E.ShortName ==
                "another_very_long_file_name_to_find_out_how_the_long_entries_work.txt");
            Assert.Equal(10u, Long2.Size);
            Assert.Equal("how long?\n", Encoding.ASCII.GetString(Reader.Read("/" + Long2.ShortName)));
        }

        [Fact]
        public void Plugin_ImportsFixture()
        {
            var Data = Fixture(false);
            var Fs = new LinuxFilesystem();
            new Qnx6FilesystemPlugin().GetFilesystemReader(Data).ReadToFs(Fs);
            var Root = Fs.Fs.Root;
            Assert.Equal(7, Root.Items.Count);
            Assert.Equal(0x1FDu, Root.Mode & 0xFFF);
            var FileTxt = (FFile)Root.Items.Single(I => I.ShortFilename == "file.txt");
            Assert.Equal("wow much qnx\n", Encoding.ASCII.GetString(FileTxt.Content));
            var Long = (FFile)Root.Items.Single(I => I.ShortFilename == LongFileName);
            Assert.Equal("very long file indeed\n", Encoding.ASCII.GetString(Long.Content));
            var Boot = (FDir)Root.Items.Single(I => I.ShortFilename == ".boot");
            Assert.Empty(Boot.Items);
            var Directory = (FDir)Root.Items.Single(I => I.ShortFilename == "directory");
            Assert.Single(Directory.Items);
            Assert.Equal("very realtime\n", Encoding.ASCII.GetString(((FFile)Directory.Items[0]).Content));
            var Symlink = (FLink)Root.Items.Single(I => I.ShortFilename == "symlink.txt");
            Assert.Equal("directory/another.txt", Symlink.Target);
        }

        [Fact]
        public void Writer_RoundTripsTree_WithLongNamesHardlinksAndDotBootDirectory()
        {
            var Fs = SampleTree();
            Fs.FsSize = HeaderSize + 1024L * 1024; // 1024 blocks of 1024 bytes + 16 KiB header
            var Plugin = new Qnx6FilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.Equal(Fs.FsSize, Image.Length);
            Assert.True(Qnx6Reader.IsQnx6(Image));
            Assert.Equal((byte)'\x22', Image[0x2000]);
            Assert.Equal((byte)'\x11', Image[0x2001]);
            Assert.Equal((byte)'\x19', Image[0x2002]);
            Assert.Equal((byte)'\x68', Image[0x2003]);

            var Reader = new Qnx6Reader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(1024, Reader.BlockSize);
            Assert.Equal(1024, Reader.TotalBlocksCount);
            Assert.False(Reader.BigEndian);
            Assert.Equal(0x1FDu, Reader.TryGetRootFsItem(out uint User, out uint Group, out uint OutMode) ? OutMode : 0u);
            Assert.Equal(1000u, User);
            Assert.Equal(100u, Group);

            var Root = Reader.ReadDir("/");
            Assert.Equal(10, Root.Length);
            var Hello = Root.Single(E => E.ShortName == "hello.txt");
            Assert.Equal(1234u, Hello.User);
            Assert.Equal(56u, Hello.Group);
            Assert.Equal(0x1B4u, Hello.Mode);
            Assert.Equal(new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc), Hello.Created);
            Assert.Equal(new DateTime(2021, 5, 6, 7, 8, 10, DateTimeKind.Utc), Hello.Modified);
            Assert.Equal("hello qnx6\n", Encoding.UTF8.GetString(Reader.Read("/hello.txt")));
            Assert.Empty(Reader.Read("/empty.bin"));
            Assert.Equal(Pattern(3000), Reader.Read("/short.bin"));
            Assert.Equal("long name data\n", Encoding.ASCII.GetString(Reader.Read("/" + LongFileName)));
            Assert.Equal("medium name\n", Encoding.ASCII.GetString(Reader.Read("/this_name_is_longer_than_27")));
            Assert.Equal("subdir/nested.txt", Reader.ReadLink("/link"));
            Assert.Equal("alt boot\n", Encoding.ASCII.GetString(Reader.Read("/.altboot")));
            var Boot = Root.Single(E => E.ShortName == ".boot");
            Assert.Equal(FilesystemItemType.Directory, Boot.NodeType);
            Assert.Empty(Reader.ReadDir("/.boot"));
            Assert.Equal("nested\n", Encoding.ASCII.GetString(Reader.Read("/subdir/nested.txt")));
            Assert.Equal("deep\n", Encoding.ASCII.GetString(Reader.Read("/subdir/" + LongDirectoryName + "/deep.txt")));

            var Hard1 = Root.Single(E => E.ShortName == "hard1");
            var Hard2 = Reader.ReadDir("/subdir").Single(E => E.ShortName == "hard2");
            Assert.Equal(2u, Hard1.LinkCount);
            Assert.Equal(Hard1.InodeId, Hard2.InodeId);
            Assert.Equal("hardlink data\n", Encoding.ASCII.GetString(Reader.Read("/hard1")));
            Assert.Equal("hardlink data\n", Encoding.ASCII.GetString(Reader.Read("/subdir/hard2")));

            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Imported);
            var ImportedHard1 = Imported.Fs.Root.Items.Single(I => I.ShortFilename == "hard1");
            var ImportedSub = (FDir)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "subdir");
            var ImportedHard2 = ImportedSub.Items.Single(I => I.ShortFilename == "hard2");
            Assert.NotNull(ImportedHard1.HardlinkId);
            Assert.Equal(ImportedHard1.HardlinkId, ImportedHard2.HardlinkId);
        }

        [Theory]
        [InlineData(512, "little")]
        [InlineData(1024, "little")]
        [InlineData(2048, "little")]
        [InlineData(4096, "little")]
        [InlineData(1024, "big")]
        public void Writer_RoundTripsBlocksizesAndEndianness(int BlockSizeValue, string Endian)
        {
            var Fs = new LinuxFilesystem();
            Fs.SetFilesystemOption("qnx6", "blocksize", BlockSizeValue.ToString());
            Fs.SetFilesystemOption("qnx6", "blocks", "256");
            Fs.SetFilesystemOption("qnx6", "endian", Endian);
            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 1, 2, 0x1A4, Encoding.ASCII.GetBytes("hello")));
            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "hello.txt"));
            var Dir = new FDir("directory", 0, 0, 0x1ED);
            Dir.Items.Add(new FFile("directory/nested.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("nested")));
            Fs.Fs.Root.Items.Add(Dir);

            var Plugin = new Qnx6FilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.Equal(HeaderSize + 256L * BlockSizeValue, Image.Length);
            Assert.True(Qnx6Reader.IsQnx6(Image));
            var Reader = new Qnx6Reader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(BlockSizeValue, Reader.BlockSize);
            Assert.Equal(256, Reader.TotalBlocksCount);
            Assert.Equal(Endian == "big", Reader.BigEndian);
            Assert.Equal("hello", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Equal("hello.txt", Reader.ReadLink("/link"));
            Assert.Equal("nested", Encoding.ASCII.GetString(Reader.Read("/directory/nested.txt")));
        }

        [Fact]
        public void Writer_RoundTripsLargeFile_WithTwoIndirectLevels()
        {
            const int BlockSizeValue = 512;
            const int Length = BlockSizeValue * 2050 + 17; // > 16 * 128 blocks => 2 levels
            var Fs = new LinuxFilesystem();
            Fs.SetFilesystemOption("qnx6", "blocksize", "512");
            Fs.SetFilesystemOption("qnx6", "blocks", "2200");
            Fs.Fs.Root.Items.Add(new FFile("huge.bin", 0, 0, 0x1A4, Pattern(Length)));
            var Plugin = new Qnx6FilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.True(Qnx6Reader.IsQnx6(Image));
            var Reader = new Qnx6Reader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(Length, Reader.Read("/huge.bin").Length);
            Assert.Equal(Pattern(Length), Reader.Read("/huge.bin"));
        }

        [Fact]
        public void Writer_RejectsInvalidInput()
        {
            var Plugin = new Qnx6FilesystemPlugin();

            var Bad = new LinuxFilesystem();
            Bad.Fs.Root.Items.Add(new FFile("dup", 0, 0, 0x1A4, new byte[1]));
            Bad.Fs.Root.Items.Add(new FFile("dup", 0, 0, 0x1A4, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.Fs.Root.Items.Add(new FChar("dev", 0, 0, 0x1B6));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = SampleTree();
            Bad.FsSize = 12345;
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.SetFilesystemOption("qnx6", "blocksize", "8192");
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.SetFilesystemOption("qnx6", "endian", "middle");
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.SetFilesystemOption("qnx6", "blocks", "8");
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.Fs.Root.Items.Add(new FFile(new string('a', 511), 0, 0, 0x1A4, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.Fs.Root.Items.Add(new FFile("bad\\name", 0, 0, 0x1A4, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Bad));
        }
    }
}
