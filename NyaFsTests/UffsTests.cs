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
    public class UffsTests
    {
        private const int FixtureSize = 811008;
        private static readonly string LongName = new string('n', 122) + ".txt";
        private const string UtfName = "\u043f\u0440\u0438\u0432\u0435\u0442.txt";

        private static byte[] GzFixture(string Name)
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "uffs", Name);
            Assert.True(System.IO.File.Exists(Path), "Missing fixture " + Path);
            using var Stream = System.IO.File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static byte[] Fixture() => GzFixture("uffs-sample.bin.gz");

        private static byte[] FillPattern(int Length, int Mul, int Add)
        {
            byte[] B = new byte[Length];
            for (int I = 0; I < Length; I++)
                B[I] = (byte)((I * Mul + Add * (I >> 8) + 1) & 255);
            return B;
        }

        private static byte[] RepeatText(int Length)
        {
            byte[] Unit = Encoding.ASCII.GetBytes("The quick brown fox jumps over the lazy dog.\n");
            byte[] B = new byte[Length];
            for (int I = 0; I < Length; I++)
                B[I] = Unit[I % Unit.Length];
            return B;
        }

        private static byte[] Noise(int Length, uint Seed)
        {
            byte[] B = new byte[Length];
            uint X = Seed;
            for (int I = 0; I < Length; I++)
            {
                X ^= X << 13;
                X ^= X >> 17;
                X ^= X << 5;
                B[I] = (byte)(X >> 24);
            }
            return B;
        }

        private static UffsImage.Entry Find(UffsImage Image, string Path) =>
            Image.Entries.Single(E => E.Path == Path);

        private static void AssertFixtureTree(UffsImage Image)
        {
            Assert.True(Image.Complete);
            Assert.Equal(24, Image.Entries.Length);
            Assert.Equal(4, Image.Entries.Count(E => E.IsDirectory));
            Assert.Equal(20, Image.Entries.Count(E => !E.IsDirectory));

            Assert.Equal(Encoding.ASCII.GetBytes("Hello UFFS v2!\n"), Find(Image, "hello.txt").Content);
            Assert.Equal(FillPattern(2000, 73, 19), Find(Image, "binary.bin").Content);
            Assert.Empty(Find(Image, "empty.txt").Content);
            Assert.Equal(RepeatText(5400), Find(Image, "repeat.txt").Content);
            Assert.Equal(new byte[2000], Find(Image, "zeros.bin").Content);
            Assert.Equal(new byte[] { 1, 2, 3, 0, 0, 0, 0, 0 }, Find(Image, "trail.bin").Content);
            Assert.Equal(FillPattern(50000, 37, 5), Find(Image, "large.bin").Content);
            Assert.Equal(126, LongName.Length);
            Assert.Equal(Encoding.ASCII.GetBytes("127-byte name\n"), Find(Image, LongName).Content);
            Assert.Equal(Encoding.UTF8.GetBytes("utf8 content\n"), Find(Image, UtfName).Content);
            Assert.Equal(Encoding.ASCII.GetBytes("renamed content\n"), Find(Image, "renamed.txt").Content);
            Assert.Equal(Encoding.ASCII.GetBytes("nested\n"), Find(Image, "dir1/nested.txt").Content);
            Assert.Equal(FillPattern(1000, 13, 7), Find(Image, "dir1/deep/leaf.bin").Content);
            for (int I = 0; I < 8; I++)
                Assert.Equal(Encoding.ASCII.GetBytes($"file {I:D3}\n"),
                    Find(Image, $"many/f{I:D3}.txt").Content);

            Assert.True(Find(Image, "dir1").IsDirectory);
            Assert.True(Find(Image, "dir1/deep").IsDirectory);
            Assert.True(Find(Image, "empty_dir").IsDirectory);
            Assert.True(Find(Image, "many").IsDirectory);
            Assert.All(Image.Entries.Where(E => E.IsDirectory), E => Assert.Equal(0x1EDu, E.Mode));
            Assert.All(Image.Entries.Where(E => !E.IsDirectory), E => Assert.Equal(0x1A4u, E.Mode));
            Assert.All(Image.Entries, E =>
            {
                Assert.True(E.Created != DateTime.MinValue);
                Assert.Equal(E.Created, E.Modified);
            });
            Assert.Equal(
                DateTimeOffset.FromUnixTimeSeconds(1798043726).UtcDateTime,
                Find(Image, "hello.txt").Modified);
        }

        [Fact]
        public void Parses_Official_RTThread_Uffs_Fixture()
        {
            byte[] Data = Fixture();
            Assert.Equal(FixtureSize, Data.Length);
            Assert.True(UffsImage.Detect(Data));
            var Image = UffsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.Equal(512, Image.PageDataSize);
            Assert.Equal(16, Image.SpareSize);
            Assert.Equal(32, Image.PagesPerBlock);
            Assert.Equal(48, Image.BlockCount);
            Assert.Equal(5, Image.StatusOffset);
            Assert.Equal(27, Image.UsedBlocks);
            Assert.Equal(1, Image.BadBlocks);
            Assert.Equal(FixtureSize, Image.TotalSize);
            AssertFixtureTree(Image);

            var Reader = new UffsReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal(FixtureSize, Reader.TotalSize);
            Assert.True(Reader.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0u, U);
            Assert.Equal(0u, G);
            Assert.Equal(0x1EDu, M);
            Assert.Equal("Hello UFFS v2!\n", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
            Assert.Equal("Hello UFFS v2!\n", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Empty(Reader.Read("empty.txt"));
            Assert.Equal(FillPattern(50000, 37, 5), Reader.Read("large.bin"));
            Assert.Equal(FillPattern(1000, 13, 7), Reader.Read("dir1/deep/leaf.bin"));
            Assert.Equal("nested\n", Encoding.ASCII.GetString(Reader.Read("/dir1/nested.txt")));
            Assert.Equal("renamed content\n", Encoding.ASCII.GetString(Reader.Read("renamed.txt")));
            Assert.Null(Reader.Read("gone.txt"));
            Assert.Null(Reader.Read("rename_me.txt"));
            Assert.Null(Reader.Read("HELLO.TXT"));
            Assert.Null(Reader.Read("dir1"));
            Assert.Null(Reader.ReadLink("hello.txt"));
            Assert.Null(Reader.ReadDevice("hello.txt"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(13, Root.Length);
            Assert.Contains(Root, E => E.Path == "hello.txt" && E.Size == 15 && E.Mode == 0x1A4u &&
                E.NodeType == FilesystemItemType.File);
            Assert.Contains(Root, E => E.Path == "dir1" && E.NodeType == FilesystemItemType.Directory &&
                E.Mode == 0x1EDu);
            Assert.Contains(Root, E => E.Path == "empty.txt" && E.Size == 0);
            Assert.Equal(2, Reader.ReadDir("dir1").Length);
            Assert.Single(Reader.ReadDir("dir1/deep"));
            Assert.Empty(Reader.ReadDir("empty_dir"));
            Assert.Equal(8, Reader.ReadDir("many").Length);
            Assert.Empty(Reader.ReadDir("hello.txt"));
            Assert.Empty(Reader.ReadDir("missing"));

            var Plugin = new UffsFilesystemPlugin();
            Assert.Equal("uffs", Plugin.Format);
            Assert.Equal("fs.uffs", Plugin.Name);
            Assert.True(Plugin.SupportRead);
            Assert.True(Plugin.SupportWrite);
            Assert.Contains("rtthread-uffs", Plugin.Aliases);
            Assert.False(string.IsNullOrWhiteSpace(Plugin.Description));
            Assert.True(Plugin.Options.Length >= 5);
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[65536])));
            Assert.False(Plugin.DetectFilesystem(new ImageData(Encoding.ASCII.GetBytes("not a uffs image"))));
        }

        [Fact]
        public void Writer_RoundTrips_Fixture_Through_Store()
        {
            byte[] Official = Fixture();
            string Temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs-uffs-" + Guid.NewGuid().ToString("N") + ".bin");
            string Out = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs-uffs-out-" + Guid.NewGuid().ToString("N") + ".bin");
            File.WriteAllBytes(Temp, Official);
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new UffsFilesystemPlugin());
                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Temp + "\"" }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("uffs", Fs.FilesystemFormat);
                Assert.Equal(FixtureSize, Fs.FsSize);
                Assert.Equal("512", Fs.GetFilesystemOption("uffs", "page-size"));
                Assert.Equal("16", Fs.GetFilesystemOption("uffs", "spare-size"));
                Assert.Equal("32", Fs.GetFilesystemOption("uffs", "pages-per-block"));
                Assert.Equal("48", Fs.GetFilesystemOption("uffs", "blocks"));
                Assert.Equal("5", Fs.GetFilesystemOption("uffs", "status-offset"));

                var Result = new Store().Get(new ScriptArgs(1, new[] { Out, "ramfs", "uffs" })).Exec(Proc);
                Assert.Equal(ScriptStepStatus.Ok, Result.Status);
                byte[] Built = File.ReadAllBytes(Out);
                Assert.Equal(FixtureSize, Built.Length);

                var BuiltImage = UffsImage.TryParse(Built);
                Assert.NotNull(BuiltImage);
                Assert.Equal(512, BuiltImage.PageDataSize);
                Assert.Equal(16, BuiltImage.SpareSize);
                Assert.Equal(32, BuiltImage.PagesPerBlock);
                Assert.Equal(48, BuiltImage.BlockCount);
                Assert.Equal(5, BuiltImage.StatusOffset);
                Assert.Equal(0, BuiltImage.BadBlocks);
                Assert.Equal(27, BuiltImage.UsedBlocks);
                AssertFixtureTree(BuiltImage);

                var Reader = new UffsReader(Built);
                Assert.True(Reader.IsComplete);
                Assert.Equal(FillPattern(50000, 37, 5), Reader.Read("large.bin"));
                Assert.Equal(RepeatText(5400), Reader.Read("repeat.txt"));
                Assert.Equal(FillPattern(1000, 13, 7), Reader.Read("dir1/deep/leaf.bin"));
                Assert.Equal(Encoding.UTF8.GetBytes("utf8 content\n"), Reader.Read(UtfName));
            }
            finally
            {
                if (File.Exists(Temp)) File.Delete(Temp);
                if (File.Exists(Out)) File.Delete(Out);
            }
        }

        [Fact]
        public void Writer_Builds_New_Tree_And_Empty_Image()
        {
            var Builder = new UffsBuilder();
            Builder.Directory("/dir", 0, 0, 0x1ED);
            Builder.Directory("/dir/deep", 0, 0, 0x1ED);
            Builder.Directory("/void", 0, 0, 0x1ED);
            Builder.File("/hello.txt", Encoding.ASCII.GetBytes("Hello new UFFS\n"), 0, 0, 0x1A4);
            Builder.File("/empty", Array.Empty<byte>(), 0, 0, 0x1A4);
            Builder.File("/readonly.txt", Encoding.ASCII.GetBytes("read only\n"), 0, 0, 0x124);
            Builder.File("/dir/comp.txt", RepeatText(5000), 0, 0, 0x1A4);
            Builder.File("/dir/deep/leaf.bin", FillPattern(1000, 13, 7), 0, 0, 0x1A4);
            Builder.File("/dir/multi.bin", FillPattern(40000, 37, 5), 0, 0, 0x1A4);
            Builder.File("/dir/noise.bin", Noise(4096, 0x12345678u), 0, 0, 0x1A4);
            Builder.File("/" + UtfName, Encoding.UTF8.GetBytes("utf8 content\n"), 0, 0, 0x1A4);
            Builder.Directory("/many", 0, 0, 0x1ED);
            for (int I = 0; I < 12; I++)
                Builder.File($"/many/f{I:D3}.txt",
                    Encoding.ASCII.GetBytes($"file {I:D3}\n"), 0, 0, 0x1A4);
            var Time = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
            Builder.SetItemTimes("/hello.txt", Time, Time);
            Builder.SetItemTimes("/readonly.txt", Time, Time.AddHours(1));

            byte[] Built = Builder.GetFilesystemImage();
            Assert.Equal(64L * 32 * 528, Built.Length);

            var Image = UffsImage.TryParse(Built);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(512, Image.PageDataSize);
            Assert.Equal(16, Image.SpareSize);
            Assert.Equal(32, Image.PagesPerBlock);
            Assert.Equal(64, Image.BlockCount);
            Assert.Equal(0, Image.BadBlocks);
            Assert.Equal(24, Image.Entries.Length);
            Assert.True(Find(Image, "dir").IsDirectory);
            Assert.True(Find(Image, "dir/deep").IsDirectory);
            Assert.True(Find(Image, "void").IsDirectory);
            Assert.True(Find(Image, "many").IsDirectory);
            Assert.Equal("Hello new UFFS\n", Encoding.ASCII.GetString(Find(Image, "hello.txt").Content));
            Assert.Empty(Find(Image, "empty").Content);
            Assert.Equal("read only\n", Encoding.ASCII.GetString(Find(Image, "readonly.txt").Content));
            Assert.Equal(0x124u, Find(Image, "readonly.txt").Mode);
            Assert.Equal(0x1A4u, Find(Image, "hello.txt").Mode);
            Assert.Equal(RepeatText(5000), Find(Image, "dir/comp.txt").Content);
            Assert.Equal(FillPattern(1000, 13, 7), Find(Image, "dir/deep/leaf.bin").Content);
            Assert.Equal(FillPattern(40000, 37, 5), Find(Image, "dir/multi.bin").Content);
            Assert.Equal(Noise(4096, 0x12345678u), Find(Image, "dir/noise.bin").Content);
            Assert.Equal(Encoding.UTF8.GetBytes("utf8 content\n"), Find(Image, UtfName).Content);
            for (int I = 0; I < 12; I++)
                Assert.Equal(Encoding.ASCII.GetBytes($"file {I:D3}\n"),
                    Find(Image, $"many/f{I:D3}.txt").Content);
            Assert.Equal(Time, Find(Image, "hello.txt").Created);
            Assert.Equal(Time, Find(Image, "hello.txt").Modified);
            Assert.Equal(Time, Find(Image, "readonly.txt").Created);
            Assert.Equal(Time.AddHours(1), Find(Image, "readonly.txt").Modified);

            // Empty formatted volume: no metadata (all FF), not auto-detectable,
            // but explicit geometry parsing returns an empty complete volume.
            var EmptyBuilder = new UffsBuilder();
            byte[] Empty = EmptyBuilder.GetFilesystemImage();
            Assert.Equal(64L * 32 * 528, Empty.Length);
            Assert.All(Empty, B => Assert.Equal(0xFF, B));
            Assert.False(UffsImage.Detect(Empty));
            var EmptyImage = UffsImage.TryParse(Empty);
            Assert.NotNull(EmptyImage);
            Assert.True(EmptyImage.Complete);
            Assert.False(EmptyImage.HasUsedBlocks);
            Assert.Empty(EmptyImage.Entries);
            var EmptyReader = new UffsReader(Empty);
            Assert.True(EmptyReader.IsComplete);
            Assert.Empty(EmptyReader.ReadDir("/"));
            Assert.Null(EmptyReader.Read("nope"));
        }

        [Fact]
        public void Writer_Supports_2048_Page_AutoSpare_And_Growth()
        {
            int Page = 2048;
            int Spare = UffsImage.AutoSpareSizeFor(Page);
            Assert.Equal(64, Spare);
            var Builder = new UffsBuilder(0, Page, Spare, 32, 0, 5);
            Builder.File("/big.bin", FillPattern(100000, 37, 5), 0, 0, 0x1A4);
            Builder.File("/small.txt", Encoding.ASCII.GetBytes("small\n"), 0, 0, 0x1A4);
            byte[] Built = Builder.GetFilesystemImage();
            Assert.Equal(64L * 32 * (Page + Spare), Built.Length);
            var Image = UffsImage.TryParse(Built);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(Page, Image.PageDataSize);
            Assert.Equal(Spare, Image.SpareSize);
            Assert.Equal(32, Image.PagesPerBlock);
            Assert.Equal(64, Image.BlockCount);
            Assert.Equal(FillPattern(100000, 37, 5), Find(Image, "big.bin").Content);
            Assert.Equal("small\n", Encoding.ASCII.GetString(Find(Image, "small.txt").Content));

            // Auto-grow when content needs more than the 64-block default.
            var Grow = new UffsBuilder();
            for (int I = 0; I < 65; I++)
                Grow.File($"/f{I:D3}.txt", Encoding.ASCII.GetBytes($"file {I:D3}\n"), 0, 0, 0x1A4);
            byte[] Grown = Grow.GetFilesystemImage();
            Assert.Equal(69L * 32 * 528, Grown.Length);
            var GrownImage = UffsImage.TryParse(Grown);
            Assert.NotNull(GrownImage);
            Assert.True(GrownImage.Complete);
            Assert.Equal(69, GrownImage.BlockCount);
            Assert.Equal(65, GrownImage.Entries.Length);
            Assert.Equal("file 064\n", Encoding.ASCII.GetString(Find(GrownImage, "f064.txt").Content));

            // Fixed too-small volume is rejected.
            var TooSmall = new UffsBuilder(0, 512, 16, 32, 4, 5);
            for (int I = 0; I < 4; I++)
                TooSmall.File($"/f{I}.txt", Array.Empty<byte>(), 0, 0, 0x1A4);
            TooSmall.File("/last.txt", Encoding.ASCII.GetBytes("x"), 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => TooSmall.GetFilesystemImage());

            // UFFS FileInfo name field is 128 bytes, but the reference API
            // reserves a terminator and truncates at 127 bytes.
            var BadName = new UffsBuilder();
            BadName.File("/" + new string('n', 128), Array.Empty<byte>(), 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => BadName.GetFilesystemImage());

            Assert.True(UffsBuilder.ValidateGeometry(811008, 512, 16, 32, 0, 5, out _, out _));
            Assert.True(UffsBuilder.ValidateGeometry(811008, 512, 16, 32, 48, 5, out int Blocks, out _));
            Assert.Equal(48, Blocks);
            Assert.False(UffsBuilder.ValidateGeometry(811008, 512, 16, 32, 47, 5, out _, out _));
            Assert.False(UffsBuilder.ValidateGeometry(811008, 512, 16, 65, 0, 5, out _, out _));
            Assert.False(UffsBuilder.ValidateGeometry(811008, 2048, 16, 32, 0, 5, out _, out _));
        }
    }
}

