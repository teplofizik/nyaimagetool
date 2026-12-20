using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFsBfs;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;
using FBlock = NyaFs.Filesystem.Universal.Items.Block;
using FChar = NyaFs.Filesystem.Universal.Items.Char;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using FLink = NyaFs.Filesystem.Universal.Items.SymLink;

namespace NyaFsTests
{
    public class BfsTests
    {
        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 37 + 11) & 0xFF)).ToArray();

        private static LinuxFilesystem SampleTree(int BigLength, int ManyFiles)
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.User = 1000;
            Fs.Fs.Root.Group = 100;
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Created = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            Fs.Fs.Root.Modified = new DateTime(2020, 1, 2, 3, 4, 6, DateTimeKind.Utc);

            var Hello = new FFile("hello.txt", 1234, 56, 0x1A4, Encoding.UTF8.GetBytes("hello bfs"));
            Hello.Created = new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc);
            Hello.Modified = new DateTime(2021, 5, 6, 7, 8, 10, DateTimeKind.Utc);
            Hello.Xattrs["BEOS:TYPE"] = Encoding.ASCII.GetBytes("text/plain\0");
            Hello.Xattrs["user.small"] = Encoding.UTF8.GetBytes("small-value");
            Hello.Xattrs["user.large"] = Pattern(3000);
            Fs.Fs.Root.Items.Add(Hello);

            Fs.Fs.Root.Items.Add(new FFile("empty.bin", 0, 0, 0x1A4, Array.Empty<byte>()));

            var Dir = new FDir("dir", 0, 0, 0x1ED);
            Dir.Xattrs["dir.attr"] = Encoding.UTF8.GetBytes("directory attribute");
            Dir.Items.Add(new FFile("dir/nested.txt", 0, 0, 0x1A4, Encoding.UTF8.GetBytes("nested")));
            Fs.Fs.Root.Items.Add(Dir);

            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "../hello.txt"));
            Fs.Fs.Root.Items.Add(new FLink("longlink", 0, 0, 0x1FF, "/" + new string('a', 220)));

            var DevChar = new FChar("null", 0, 0, 0x1B6) { Major = 1, Minor = 3 };
            Fs.Fs.Root.Items.Add(DevChar);
            var DevBlock = new FBlock("disk", 0, 0, 0x1B6) { Major = 8, Minor = 1 };
            Fs.Fs.Root.Items.Add(DevBlock);
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Fifo("fifo", 0, 0, 0x1A4));
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Socket("sock", 0, 0, 0x1A4));

            Fs.Fs.Root.Items.Add(new FFile("привет.txt", 0, 0, 0x1A4, Encoding.UTF8.GetBytes("unicode")));
            Fs.Fs.Root.Items.Add(new FFile(new string('n', 200), 0, 0, 0x1A4, Encoding.UTF8.GetBytes("long name")));

            var Many = new FDir("many", 0, 0, 0x1ED);
            for (int I = 0; I < ManyFiles; I++)
                Many.Items.Add(new FFile("many/f" + I.ToString("D4") + ".txt", 0, 0, 0x1A4,
                    Encoding.ASCII.GetBytes("file " + I)));
            Fs.Fs.Root.Items.Add(Many);

            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, Pattern(BigLength)));

            return Fs;
        }

        [Fact]
        public void WriterRoundTrip_BasicTree_WithDoubleIndirect()
        {
            const uint BlockSize = 1024;
            int BigLength = 3 * 1024 * 1024 + 123;
            var Fs = SampleTree(BigLength, 200);
            Fs.FsSize = 5L * 1024 * 1024;

            var Writer = new BfsWriter(Fs.FsSize, BlockSize, "TESTVOL", MaxRunBlocks: 4);
            Writer.WriteFs(Fs);
            var Data = Writer.RawStream;
            Assert.NotNull(Data);
            Assert.Equal(Fs.FsSize, Data.Length);
            Assert.True(BfsReader.IsBfs(Data));

            var Plugin = new BfsFilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[4096])));

            var Reader = new BfsReader(Data);
            Assert.Equal("TESTVOL", Reader.Label);
            Assert.True(Reader.IsComplete);

            var Root = Reader.ReadDir("/");
            Assert.Equal(13, Root.Length);
            var Hello = Root.Single(E => E.ShortName == "hello.txt");
            Assert.Equal(FilesystemItemType.File, Hello.NodeType);
            Assert.Equal(1234u, Hello.User);
            Assert.Equal(56u, Hello.Group);
            Assert.Equal(0x1A4u, Hello.Mode);
            Assert.Equal((uint)"hello bfs".Length, Hello.Size);
            Assert.Equal(new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc), Hello.Created);
            Assert.Equal(new DateTime(2021, 5, 6, 7, 8, 10, DateTimeKind.Utc), Hello.Modified);

            Assert.Equal("hello bfs", Encoding.UTF8.GetString(Reader.Read("/hello.txt")));
            Assert.NotNull(Hello.Xattrs);
            Assert.Equal(Encoding.ASCII.GetBytes("text/plain\0"), Hello.Xattrs["BEOS:TYPE"]);
            Assert.Equal(Encoding.UTF8.GetBytes("small-value"), Hello.Xattrs["user.small"]);
            Assert.Equal(Pattern(3000), Hello.Xattrs["user.large"]);

            Assert.Empty(Reader.Read("/empty.bin"));
            Assert.Equal("nested", Encoding.UTF8.GetString(Reader.Read("/dir/nested.txt")));
            var DirEntry = Root.Single(E => E.ShortName == "dir");
            Assert.Equal(FilesystemItemType.Directory, DirEntry.NodeType);
            Assert.Equal(Encoding.UTF8.GetBytes("directory attribute"), DirEntry.Xattrs["dir.attr"]);

            Assert.Equal("../hello.txt", Reader.ReadLink("/link"));
            Assert.Equal("/" + new string('a', 220), Reader.ReadLink("/longlink"));

            Assert.Equal("unicode", Encoding.UTF8.GetString(Reader.Read("/привет.txt")));
            Assert.Equal("long name", Encoding.UTF8.GetString(Reader.Read("/" + new string('n', 200))));

            var CharInfo = Reader.ReadDevice("/null");
            Assert.NotNull(CharInfo);
            Assert.Equal(1u, CharInfo.Major);
            Assert.Equal(3u, CharInfo.Minor);
            var BlockInfo = Reader.ReadDevice("/disk");
            Assert.NotNull(BlockInfo);
            Assert.Equal(8u, BlockInfo.Major);
            Assert.Equal(1u, BlockInfo.Minor);
            Assert.Equal(FilesystemItemType.Fifo, Root.Single(E => E.ShortName == "fifo").NodeType);
            Assert.Equal(FilesystemItemType.Socket, Root.Single(E => E.ShortName == "sock").NodeType);
            Assert.Equal(FilesystemItemType.SymLink, Root.Single(E => E.ShortName == "link").NodeType);

            var Many = Reader.ReadDir("/many");
            Assert.Equal(200, Many.Length);
            Assert.Contains(Many, E => E.ShortName == "f0199.txt");
            Assert.Equal("file 199", Encoding.ASCII.GetString(Reader.Read("/many/f0199.txt")));
            Assert.Equal("file 0", Encoding.ASCII.GetString(Reader.Read("/many/f0000.txt")));

            Assert.Equal(Pattern(BigLength), Reader.Read("/big.bin"));
            Assert.True(Reader.IsComplete);

            Assert.True(Reader.TryGetRootFsItem(out uint RootUser, out uint RootGroup, out uint RootMode));
            Assert.Equal(1000u, RootUser);
            Assert.Equal(100u, RootGroup);
            Assert.Equal(0x1EDu, RootMode);
        }

        [Fact]
        public void WriterRoundTrip_BlockSizes_And_MultiLevelTree()
        {
            foreach (uint BlockSize in new uint[] { 1024, 2048, 4096 })
            {
                var Fs = SampleTree(50000, 120);
                Fs.FsSize = 4L * 1024 * 1024;
                var Writer = new BfsWriter(Fs.FsSize, BlockSize, "BFS" + BlockSize);
                Writer.WriteFs(Fs);
                var Data = Writer.RawStream;
                Assert.Equal(Fs.FsSize, Data.Length);
                Assert.True(BfsReader.IsBfs(Data));
                var Reader = new BfsReader(Data);
                Assert.Equal("BFS" + BlockSize, Reader.Label);
                Assert.Equal(120, Reader.ReadDir("/many").Length);
                Assert.Equal("hello bfs", Encoding.UTF8.GetString(Reader.Read("/hello.txt")));
                Assert.Equal(Pattern(3000), Reader.ReadDir("/").Single(E => E.ShortName == "hello.txt").Xattrs["user.large"]);
                Assert.Equal(Pattern(50000), Reader.Read("/big.bin"));
                Assert.Equal("../hello.txt", Reader.ReadLink("/link"));
                Assert.Equal("/" + new string('a', 220), Reader.ReadLink("/longlink"));
            }
        }

        [Fact]
        public void Writer_MultiAllocationGroup_SplitsRuns()
        {
            const uint BlockSize = 1024;
            int BigLength = 9 * 1024 * 1024 + 77;
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 12L * 1024 * 1024;
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, Pattern(BigLength)));
            var Writer = new BfsWriter(Fs.FsSize, BlockSize, "MULTIAG");
            Writer.WriteFs(Fs);
            var Data = Writer.RawStream;
            Assert.True(BfsReader.IsBfs(Data));
            var Reader = new BfsReader(Data);
            Assert.Equal(2, Reader.NumAgs);
            Assert.Equal(13u, Reader.AgShift);
            Assert.Equal(3, Reader.LogStart);
            Assert.Equal(Pattern(BigLength), Reader.Read("/big.bin"));
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Writer_LargeDirectoryTree_ThreeLevels()
        {
            const int Count = 2500;
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 4L * 1024 * 1024;
            var Dir = new FDir("many", 0, 0, 0x1ED);
            for (int I = 0; I < Count; I++)
                Dir.Items.Add(new FFile("many/f" + I.ToString("D4") + ".txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(Dir);
            var Writer = new BfsWriter(Fs.FsSize, 1024, "BIGDIR");
            Writer.WriteFs(Fs);
            var Reader = new BfsReader(Writer.RawStream);
            var Entries = Reader.ReadDir("/many");
            Assert.Equal(Count, Entries.Length);
            Assert.Contains(Entries, E => E.ShortName == "f2499.txt");
            Assert.Equal(0u, Entries.Single(E => E.ShortName == "f1234.txt").Size);
        }

        [Fact]
        public void Plugin_Reader_Imports_IntoLimitedTree()
        {
            var Fs = SampleTree(10000, 20);
            Fs.FsSize = 2L * 1024 * 1024;
            var Plugin = new BfsFilesystemPlugin();
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            var Data = Writer.RawStream;
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));

            var Image = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Plugin.GetFilesystemReader(Data).ReadToFs(Image);
            Assert.NotNull(Image.Fs.Root);
            Assert.Contains(Image.Fs.Root.Items, I => I.ShortFilename == "hello.txt");
            Assert.Contains(Image.Fs.Root.Items, I => I.ShortFilename == "longlink");
            Assert.Equal(20, ((FDir)Image.Fs.Root.Items.Single(I => I.ShortFilename == "many")).Items.Count);
            var ImportedHello = (FFile)Image.Fs.Root.Items.Single(I => I.ShortFilename == "hello.txt");
            Assert.Equal(Pattern(3000), ImportedHello.Xattrs["user.large"]);
            Assert.Equal("hello bfs", Encoding.UTF8.GetString(ImportedHello.Content));
        }

        [Fact]
        public void Reader_Reads_HaikuBfsShellFixture()
        {
            string FilePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "bfs", "bfs_tools_sample.img.gz");
            Assert.True(System.IO.File.Exists(FilePath));

            byte[] Data;
            using (var Stream = System.IO.File.OpenRead(FilePath))
            using (var Gzip = new GZipStream(Stream, CompressionMode.Decompress))
            using (var Output = new MemoryStream())
            {
                Gzip.CopyTo(Output);
                Data = Output.ToArray();
            }

            Assert.True(BfsReader.IsBfs(Data));
            var Reader = new BfsReader(Data);
            Assert.Equal("TESTFIX", Reader.Label);
            Assert.Equal(2048u, Reader.BlockSize);
            Assert.True(Reader.TryGetRootFsItem(out uint RootUser, out uint RootGroup, out uint RootMode));
            Assert.Equal(0u, RootUser);
            Assert.Equal(0u, RootGroup);
            Assert.Equal(0x1EDu, RootMode);

            var Root = Reader.ReadDir("/");
            Assert.Equal(6, Root.Length);
            var Hello = Root.Single(E => E.ShortName == "hello.txt");
            Assert.Equal(FilesystemItemType.File, Hello.NodeType);
            Assert.Equal(0x1A0u, Hello.Mode); // 0640
            Assert.Equal(18u, Hello.Size);
            Assert.Equal("hello bfs fixture\n", Encoding.UTF8.GetString(Reader.Read("/hello.txt")));
            Assert.Contains(Root, E => E.ShortName == "dir" && E.NodeType == FilesystemItemType.Directory);
            Assert.Equal("nested data\n", Encoding.UTF8.GetString(Reader.Read("/dir/nested.txt")));
            Assert.Empty(Reader.Read("/empty"));
            var BigExpected = Enumerable.Range(0, 9000).Select(I => (byte)((I * 31 + 7) & 0xFF)).ToArray();
            Assert.Equal(BigExpected, Reader.Read("/big.bin"));
            Assert.Equal("../hello.txt", Reader.ReadLink("/link"));
            Assert.Equal("/" + new string('a', 220), Reader.ReadLink("/longlink"));
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void RealHaikuImage_ReadsSelectedEntries()
        {
            string Path = Environment.GetEnvironmentVariable("NYAIMAGETOOL_BFS_IMAGE");
            if (String.IsNullOrEmpty(Path) || !System.IO.File.Exists(Path))
                return;

            var Data = System.IO.File.ReadAllBytes(Path);
            Assert.True(BfsReader.IsBfs(Data));
            var Reader = new BfsReader(Data);
            Assert.Equal("Haiku", Reader.Label);
            Assert.Equal(2048u, Reader.BlockSize);
            Assert.True(Reader.TryGetRootFsItem(out uint RootUser, out uint RootGroup, out uint RootMode));
            Assert.Equal(0u, RootUser);
            Assert.Equal(0u, RootGroup);
            Assert.Equal(0x1EDu, RootMode);

            var Root = Reader.ReadDir("/");
            Assert.Contains(Root, E => E.ShortName == "system");
            Assert.Contains(Root, E => E.ShortName == "apps");
            Assert.Contains(Root, E => E.ShortName == "common");
            Assert.Equal(6, Root.Length);

            var RootReader = (IRootXattrs)Reader;
            var RootXattrs = RootReader.GetRootXattrs();
            Assert.NotNull(RootXattrs);
            Assert.True(RootXattrs.ContainsKey("be:volume_id"));
            Assert.Equal(8, RootXattrs["be:volume_id"].Length);

            var Bzcmp = Reader.ReadLink("/common/bin/bzcmp");
            Assert.Equal("/boot/common/bin/bzdiff", Bzcmp);

            var Man3 = Reader.ReadDir("/common/documentation/man/man3");
            // The tree contains 1282 entries including "." and ".."; ReadDir filters them.
            Assert.Equal(1280, Man3.Length);

            var WebCore = Reader.Read("/common/lib/libwebcore.so");
            Assert.NotNull(WebCore);
            Assert.Equal(24919749, WebCore.Length);
            Assert.Equal(0x7F, WebCore[0]);
            Assert.Equal((byte)'E', WebCore[1]);
            Assert.Equal((byte)'L', WebCore[2]);
            Assert.Equal((byte)'F', WebCore[3]);

            var Css = Reader.ReadDir("/apps/BePDF/docs").Single(E => E.ShortName == "BePDF-docu.css");
            Assert.NotNull(Css.Xattrs);
            Assert.Equal(Encoding.ASCII.GetBytes("text/x-source-code\0"), Css.Xattrs["BEOS:TYPE"]);
            var BePdf = Reader.ReadDir("/apps/BePDF").Single(E => E.ShortName == "BePDF");
            Assert.NotNull(BePdf.Xattrs);
            Assert.True(BePdf.Xattrs.ContainsKey("BEOS:ICON"));
            Assert.True(BePdf.Xattrs.ContainsKey("BEOS:FILE_TYPES"));
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Writer_Rejects_Invalid_Names_And_TooSmall_Volume()
        {
            var Bad = new LinuxFilesystem();
            Bad.Fs.Root.Items.Add(new FFile(new string('x', 256), 0, 0, 0x1A4, new byte[1]));
            Bad.FsSize = 1024 * 1024;
            var Plugin = new BfsFilesystemPlugin();
            Assert.False(Plugin.CheckFilesystem(Bad));

            var Good = SampleTree(100, 5);
            Good.FsSize = 1024 * 1024;
            var Writer = new BfsWriter(Good.FsSize, 2048, "SMALL");
            Assert.True(Writer.CheckFilesystem(Good));
            Good.FsSize = 512; // too small to hold the journal
            var SmallWriter = new BfsWriter(Good.FsSize, 2048, "TINY");
            Assert.Throws<InvalidOperationException>(() => SmallWriter.WriteFs(Good));
        }
    }
}
