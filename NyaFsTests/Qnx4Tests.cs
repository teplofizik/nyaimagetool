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
    public class Qnx4Tests
    {
        private static byte[] Fixture(string Name = "qnx4-sample.img.gz")
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "qnx4", Name);
            Assert.True(System.IO.File.Exists(Path), "Missing fixture " + Path);
            using var Stream = System.IO.File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 19 + 7) & 0xFF)).ToArray();

        private const string LongFileName =
            "very_long_file_name_that_will_never_fit_in_a_regular_directory_entry.txt";
        private const string LongDirectoryName =
            "a_directory_with_a_long_name_here";

        private static LinuxFilesystem SampleTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.User = 1000;
            Fs.Fs.Root.Group = 100;
            Fs.Fs.Root.Mode = 0x1FD; // 0775
            Fs.Fs.Root.Created = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            Fs.Fs.Root.Modified = new DateTime(2020, 1, 2, 3, 4, 6, DateTimeKind.Utc);

            var Hello = new FFile("hello.txt", 1234, 56, 0x1B4, Encoding.UTF8.GetBytes("hello qnx4\n"));
            Hello.Created = new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc);
            Hello.Modified = new DateTime(2021, 5, 6, 7, 8, 10, DateTimeKind.Utc);
            Fs.Fs.Root.Items.Add(Hello);
            Fs.Fs.Root.Items.Add(new FFile("empty.bin", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("short.bin", 10, 20, 0x1A4, Pattern(3000)));
            Fs.Fs.Root.Items.Add(new FFile(LongFileName, 0, 0, 0x1A4, Encoding.ASCII.GetBytes("long name data\n")));
            Fs.Fs.Root.Items.Add(new FFile("this_name_is_longer_than_sixteen", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("medium name\n")));
            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "subdir/nested.txt"));

            var Hard1 = new FFile("hard1", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("hardlink data\n")) { HardlinkId = 77 };
            Fs.Fs.Root.Items.Add(Hard1);

            var Boot = new FFile(".boot", 0, 0, 0x180, Encoding.ASCII.GetBytes("BOOTIMAGE"));
            Fs.Fs.Root.Items.Add(Boot);
            Fs.Fs.Root.Items.Add(new FFile(".altboot", 0, 0, 0x180, Array.Empty<byte>()));

            var Sub = new FDir("subdir", 0, 0, 0x1ED);
            Sub.Items.Add(new FFile("subdir/nested.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("nested\n")));
            Sub.Items.Add(new FFile("subdir/hard2", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("hardlink data\n")) { HardlinkId = 77 });

            var Deep = new FDir(LongDirectoryName, 0, 0, 0x1ED);
            Deep.Items.Add(new FFile(LongDirectoryName + "/deep.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("deep\n")));
            Sub.Items.Add(Deep);
            Fs.Fs.Root.Items.Add(Sub);

            return Fs;
        }

        [Fact]
        public void Reader_ReadsDissectFixture()
        {
            var Data = Fixture();
            Assert.True(Qnx4Reader.IsQnx4(Data));
            var Plugin = new Qnx4FilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[4096])));

            var Reader = new Qnx4Reader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal(1024, Reader.TotalBlocksCount);
            Assert.Equal(971, Reader.FreeBlocks);
            Assert.True(Reader.TryGetRootFsItem(out uint User, out uint Group, out uint Mode));
            Assert.Equal(0u, User);
            Assert.Equal(0u, Group);
            Assert.Equal(0x1FDu, Mode); // 0775

            var Root = Reader.ReadDir("/");
            Assert.Equal(8, Root.Length);
            Assert.DoesNotContain(Root, E => E.ShortName == ".bitmap");
            Assert.DoesNotContain(Root, E => E.ShortName == ".inodes");
            Assert.DoesNotContain(Root, E => E.ShortName == ".longfilenames");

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

            var Boot = Root.Single(E => E.ShortName == ".boot");
            Assert.Equal(0x180u, Boot.Mode);
            Assert.Equal(0u, Boot.Size);
            Assert.Empty(Reader.Read("/.boot"));
            Assert.Contains(Root, E => E.ShortName == ".altboot");

            var Long1 = Root.Single(E => E.ShortName == LongFileName);
            Assert.Equal(22u, Long1.Size);
            Assert.Equal(0x1B4u, Long1.Mode);
            Assert.Equal("very long file indeed\n", Encoding.ASCII.GetString(Reader.Read("/" + LongFileName)));
            var Long2 = Root.Single(E => E.ShortName ==
                "another_very_long_file_name_to_find_out_how_the_long_entries_work.txt");
            Assert.Equal(10u, Long2.Size);
            Assert.Equal("how long?\n", Encoding.ASCII.GetString(Reader.Read("/" + Long2.ShortName)));
        }

        [Fact]
        public void Reader_ReadsChkfsFloppyFixture()
        {
            var Data = Fixture("qnx4-floppy.img.gz");
            Assert.True(Qnx4Reader.IsQnx4(Data));
            var Reader = new Qnx4Reader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal(2880, Reader.TotalBlocksCount);
            Assert.Equal(2439, Reader.FreeBlocks);

            var Root = Reader.ReadDir("/");
            Assert.Equal(4, Root.Length);
            Assert.Contains(Root, E => E.ShortName == ".boot");
            Assert.Contains(Root, E => E.ShortName == ".altboot");
            var Home = (DirEntry: Root.Single(E => E.ShortName == "home"),
                Items: Reader.ReadDir("/home"));
            Assert.Equal(FilesystemItemType.Directory, Home.DirEntry.NodeType);
            var File1 = Home.Items.Single(E => E.ShortName == "file1.dmp");
            var Chkfs = Home.Items.Single(E => E.ShortName == "chkfs");
            Assert.Equal(FilesystemItemType.Directory, Chkfs.NodeType);
            var ChkfsItems = Reader.ReadDir("/home/chkfs");
            var File1Link = ChkfsItems.Single(E => E.ShortName == "file1.dmp");
            Assert.Equal(2u, File1.LinkCount);
            Assert.Equal(File1.InodeId, File1Link.InodeId);
            Assert.Equal(102400u, File1.Size);
            Assert.Equal(0x980u, File1.Mode); // 04600

            var LongDir = Home.Items.Single(E => E.ShortName == "long_name_directory");
            Assert.Equal(FilesystemItemType.Directory, LongDir.NodeType);
            Assert.Empty(Reader.ReadDir("/home/long_name_directory"));
            var Link = Home.Items.Single(E => E.ShortName == "lndir");
            Assert.Equal(FilesystemItemType.SymLink, Link.NodeType);
            Assert.Equal("long_name_directory", Reader.ReadLink("/home/lndir"));

            var File2 = ChkfsItems.Single(E => E.ShortName == "file2.dmp");
            Assert.Equal(102400u, File2.Size);
            Assert.Equal(FilesystemItemType.Directory,
                Reader.ReadDir("/home/chkfs/dir1").Single(E => E.ShortName == "dir2").NodeType);
            Assert.Empty(Reader.ReadDir("/home/chkfs/dir1/dir1/dir1"));
        }

        [Fact]
        public void Plugin_ImportsDissectFixture()
        {
            var Data = Fixture();
            var Fs = new LinuxFilesystem();
            new Qnx4FilesystemPlugin().GetFilesystemReader(Data).ReadToFs(Fs);

            var Root = Fs.Fs.Root;
            Assert.Equal(8, Root.Items.Count);
            Assert.Equal(0x1FDu, Root.Mode & 0xFFF);
            var FileTxt = (FFile)Root.Items.Single(I => I.ShortFilename == "file.txt");
            Assert.Equal("wow much qnx\n", Encoding.ASCII.GetString(FileTxt.Content));
            var Long = (FFile)Root.Items.Single(I => I.ShortFilename == LongFileName);
            Assert.Equal("very long file indeed\n", Encoding.ASCII.GetString(Long.Content));
            var Directory = (FDir)Root.Items.Single(I => I.ShortFilename == "directory");
            Assert.Single(Directory.Items);
            Assert.Equal("very realtime\n", Encoding.ASCII.GetString(((FFile)Directory.Items[0]).Content));
            var Symlink = (FLink)Root.Items.Single(I => I.ShortFilename == "symlink.txt");
            Assert.Equal("directory/another.txt", Symlink.Target);
        }

        [Fact]
        public void Writer_RoundTripsTree_WithLongNamesHardlinksAndBootFiles()
        {
            var Fs = SampleTree();
            Fs.FsSize = 2048L * 512; // 1 MiB
            var Plugin = new Qnx4FilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.Equal(2048L * 512, Image.Length);
            Assert.True(Qnx4Reader.IsQnx4(Image));
            Assert.True(CountSignature(Image, "IamTHE.inodeFILE") >= 1);

            var Reader = new Qnx4Reader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(2048, Reader.TotalBlocksCount);
            Assert.Equal(0x1FDu, Reader.TryGetRootFsItem(out uint User, out uint Group, out uint Mode) ? Mode : 0u);
            Assert.Equal(1000u, User);
            Assert.Equal(100u, Group);

            var Root = Reader.ReadDir("/");
            Assert.Equal(10, Root.Length);
            Assert.DoesNotContain(Root, E => E.ShortName == ".bitmap");
            Assert.DoesNotContain(Root, E => E.ShortName == ".inodes");
            Assert.DoesNotContain(Root, E => E.ShortName == ".longfilenames");

            var Hello = Root.Single(E => E.ShortName == "hello.txt");
            Assert.Equal(1234u, Hello.User);
            Assert.Equal(56u, Hello.Group);
            Assert.Equal(0x1B4u, Hello.Mode);
            Assert.Equal(new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc), Hello.Created);
            Assert.Equal(new DateTime(2021, 5, 6, 7, 8, 10, DateTimeKind.Utc), Hello.Modified);
            Assert.Equal("hello qnx4\n", Encoding.UTF8.GetString(Reader.Read("/hello.txt")));
            Assert.Empty(Reader.Read("/empty.bin"));
            Assert.Equal(Pattern(3000), Reader.Read("/short.bin"));
            Assert.Equal("long name data\n", Encoding.ASCII.GetString(Reader.Read("/" + LongFileName)));
            Assert.Equal("medium name\n", Encoding.ASCII.GetString(Reader.Read("/this_name_is_longer_than_sixteen")));
            Assert.Equal("subdir/nested.txt", Reader.ReadLink("/link"));
            Assert.Equal("BOOTIMAGE", Encoding.ASCII.GetString(Reader.Read("/.boot")));
            Assert.Empty(Reader.Read("/.altboot"));
            Assert.Equal("nested\n", Encoding.ASCII.GetString(Reader.Read("/subdir/nested.txt")));
            Assert.Equal("deep\n", Encoding.ASCII.GetString(Reader.Read("/subdir/" + LongDirectoryName + "/deep.txt")));

            var Hard1 = Root.Single(E => E.ShortName == "hard1");
            var SubRoot = Reader.ReadDir("/subdir");
            var Hard2 = SubRoot.Single(E => E.ShortName == "hard2");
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

        [Fact]
        public void Writer_RoundTripsMultiExtentFile_WithXblkChain()
        {
            const int Length = 512 * 130 + 123; // 131 blocks, 130 extents with extent-blocks=1
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 2048L * 512;
            Fs.SetFilesystemOption("qnx4", "extent-blocks", "1");
            Fs.Fs.Root.Items.Add(new FFile("multi.bin", 0, 0, 0x1A4, Pattern(Length)));
            var Plugin = new Qnx4FilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.True(Qnx4Reader.IsQnx4(Image));
            Assert.True(CountSignature(Image, "IamXblk") >= 3);
            var Reader = new Qnx4Reader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(Pattern(Length), Reader.Read("/multi.bin"));
        }

        private static int CountSignature(byte[] Data, string Signature)
        {
            byte[] Needle = Encoding.ASCII.GetBytes(Signature);
            int Count = 0;
            for (int I = 0; I <= Data.Length - Needle.Length; I++)
            {
                bool Match = true;
                for (int J = 0; J < Needle.Length; J++)
                    if (Data[I + J] != Needle[J]) { Match = false; break; }
                if (Match) { Count++; I += Needle.Length - 1; }
            }
            return Count;
        }

        [Fact]
        public void Writer_RejectsInvalidInput()
        {
            var Plugin = new Qnx4FilesystemPlugin();

            var Bad = new LinuxFilesystem();
            Bad.Fs.Root.Items.Add(new FFile("dup", 0, 0, 0x1A4, new byte[1]));
            Bad.Fs.Root.Items.Add(new FFile("dup", 0, 0, 0x1A4, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.Fs.Root.Items.Add(new FFile(".bitmap", 0, 0, 0x1A4, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.Fs.Root.Items.Add(new FChar("dev", 0, 0, 0x1B6));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = SampleTree();
            Bad.FsSize = 12345;
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.Fs.Root.Items.Add(new FFile(new string('a', 506), 0, 0, 0x1A4, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.Fs.Root.Items.Add(new FDir(".boot", 0, 0, 0x1ED));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.FsSize = 1024; // too small for metadata
            Assert.False(Plugin.CheckFilesystem(Bad));
        }
    }
}
