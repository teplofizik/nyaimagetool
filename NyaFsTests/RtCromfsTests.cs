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
    public class RtCromfsTests
    {
        private const int ImageSize = 9217;
        private const int RootDirSize = 720;
        private static readonly string LongName = new string('n', 251) + ".txt";
        private const string UtfName = "\u043f\u0440\u0438\u0432\u0435\u0442.txt";

        private static byte[] GzFixture(string Name)
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "rtcromfs", Name);
            Assert.True(System.IO.File.Exists(Path), "Missing fixture " + Path);
            using var Stream = System.IO.File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static byte[] Fixture() => GzFixture("rtcromfs-sample.bin.gz");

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

        private static RtCromfsImage.Entry Find(RtCromfsImage Image, string Path) =>
            Image.Entries.Single(E => E.Path == Path);

        [Fact]
        public void Parses_Python_Generated_RtThread_Cromfs_Fixture()
        {
            byte[] Data = Fixture();
            Assert.Equal(ImageSize, Data.Length);

            var Image = RtCromfsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(1u, Image.Version);
            Assert.Equal(0u, Image.Attribute);
            Assert.Equal((uint)ImageSize, Image.PartitionSize);
            Assert.Equal(256u, Image.RootDirPos);
            Assert.Equal((uint)RootDirSize, Image.RootDirSize);
            Assert.Equal(0x1FFu, Image.RootMode);
            Assert.Equal(48, Image.Entries.Length);
            Assert.Equal(44, Image.Entries.Count(E => !E.IsDirectory));
            Assert.Equal(4, Image.Entries.Count(E => E.IsDirectory));
            Assert.All(Image.Entries, E =>
            {
                Assert.Equal(E.IsDirectory ? 0x1FFu : 0x1B6u, E.Mode);
                Assert.InRange(E.Location, 256u, 9216u);
            });
            var NoiseEntry = Find(Image, "noise.bin");
            Assert.Equal(4096u, NoiseEntry.OriginSize);
            Assert.True(NoiseEntry.StoredSize > 4096u);
            Assert.Equal(8u, Find(Image, "empty.txt").StoredSize);
            Assert.Equal(0u, Find(Image, "empty.txt").OriginSize);

            var Reader = new RtCromfsReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal(ImageSize, Reader.TotalSize);
            Assert.True(Reader.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0u, U);
            Assert.Equal(0u, G);
            Assert.Equal(0x1FFu, M);

            Assert.Equal("Hello RT-CROMFS!\n", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
            Assert.Equal("Hello RT-CROMFS!\n", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Empty(Reader.Read("empty.txt"));
            Assert.Equal(RepeatText(5400), Reader.Read("repeat.txt"));
            Assert.Equal(FillPattern(2000, 73, 19), Reader.Read("binary.bin"));
            Assert.Equal(Encoding.ASCII.GetBytes(new string('A', 512)), Reader.Read("exact512.bin"));
            Assert.Equal(Encoding.ASCII.GetBytes(new string('A', 513) + "!"), Reader.Read("exact513.bin"));
            Assert.Equal(new byte[2000], Reader.Read("zeros.bin"));
            Assert.Equal(FillPattern(50000, 37, 5), Reader.Read("large.bin"));
            Assert.Equal(Noise(4096, 0x12345678u), Reader.Read("noise.bin"));
            Assert.Equal(new byte[] { 1, 2, 3, 0, 0, 0 }, Reader.Read("trail.bin"));
            Assert.Equal(255, LongName.Length);
            Assert.Equal("max name\n", Encoding.ASCII.GetString(Reader.Read(LongName)));
            Assert.Equal("utf8 name\n", Encoding.UTF8.GetString(Reader.Read(UtfName)));
            Assert.Equal("nested\n", Encoding.ASCII.GetString(Reader.Read("dir1/nested.txt")));
            Assert.Equal(FillPattern(1000, 13, 7), Reader.Read("dir1/deep/leaf.bin"));
            for (int I = 0; I < 30; I++)
                Assert.Equal($"file {I:D3}\n",
                    Encoding.ASCII.GetString(Reader.Read($"many/f{I:D3}.txt")));
            Assert.Null(Reader.Read("missing.txt"));
            Assert.Null(Reader.Read("HELLO.TXT"));
            Assert.Null(Reader.Read("dir1"));
            Assert.Null(Reader.ReadLink("hello.txt"));
            Assert.Null(Reader.ReadDevice("hello.txt"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(15, Root.Length);
            Assert.Contains(Root, E => E.Path == "hello.txt" && E.Size == 17 && E.Mode == 0x1B6u);
            Assert.Contains(Root, E => E.Path == "empty.txt" && E.Size == 0);
            Assert.Contains(Root, E => E.Path == "large.bin" && E.Size == 50000);
            Assert.Contains(Root, E => E.Path == "dir1" && E.NodeType == FilesystemItemType.Directory && E.Mode == 0x1FFu);
            Assert.Contains(Root, E => E.Path == "empty_dir" && E.NodeType == FilesystemItemType.Directory);
            Assert.Contains(Root, E => E.Path == "many" && E.NodeType == FilesystemItemType.Directory);
            Assert.All(Root, E =>
            {
                Assert.Equal(0u, E.User);
                Assert.Equal(0u, E.Group);
                Assert.Equal(DateTime.MinValue, E.Modified);
            });
            Assert.Equal(2, Reader.ReadDir("dir1").Length);
            Assert.Single(Reader.ReadDir("dir1/deep"));
            Assert.Empty(Reader.ReadDir("empty_dir"));
            Assert.Equal(30, Reader.ReadDir("many").Length);
            Assert.Empty(Reader.ReadDir("hello.txt"));
            Assert.Empty(Reader.ReadDir("missing"));

            var Plugin = new RtCromfsFilesystemPlugin();
            Assert.Equal("rt-cromfs", Plugin.Format);
            Assert.True(Plugin.SupportRead);
            Assert.True(Plugin.SupportWrite);
            Assert.Contains("cromfsmg", Plugin.Aliases);
            Assert.Contains("rtthread-cromfs", Plugin.Aliases);
            Assert.False(string.IsNullOrWhiteSpace(Plugin.Description));
            Assert.Empty(Plugin.Options);
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[256])));
            Assert.False(Plugin.DetectFilesystem(new ImageData(Encoding.ASCII.GetBytes("CROMFS"))));
        }

        [Fact]
        public void Writer_RoundTrips_Fixture_Through_Store()
        {
            byte[] Official = Fixture();
            string Temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs-rtcromfs-" + Guid.NewGuid().ToString("N") + ".bin");
            string Out = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs-rtcromfs-out-" + Guid.NewGuid().ToString("N") + ".bin");
            File.WriteAllBytes(Temp, Official);
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new RtCromfsFilesystemPlugin());
                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Temp + "\"" }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("rt-cromfs", Fs.FilesystemFormat);
                Assert.Equal(ImageSize, Fs.FsSize);
                var Result = new Store().Get(new ScriptArgs(1, new[] { Out, "ramfs", "rt-cromfs" })).Exec(Proc);
                Assert.Equal(ScriptStepStatus.Ok, Result.Status);
                byte[] Built = File.ReadAllBytes(Out);
                Assert.True(Built.Length > 256);
                Assert.True(Built.Length < Official.Length);

                var Image = RtCromfsImage.TryParse(Built);
                Assert.NotNull(Image);
                Assert.True(Image.Complete);
                Assert.Equal(1u, Image.Version);
                Assert.Equal(0u, Image.Attribute);
                Assert.Equal(256u, Image.RootDirPos);
                Assert.Equal((uint)RootDirSize, Image.RootDirSize);
                Assert.Equal(48, Image.Entries.Length);
                Assert.Equal(44, Image.Entries.Count(E => !E.IsDirectory));
                Assert.Equal(4, Image.Entries.Count(E => E.IsDirectory));
                Assert.All(Image.Entries, E =>
                    Assert.Equal(E.IsDirectory ? 0x1FFu : 0x1B6u, E.Mode));
                var NoiseEntry = Find(Image, "noise.bin");
                Assert.Equal(4096u, NoiseEntry.OriginSize);
                Assert.True(NoiseEntry.StoredSize > 4096u);
                var Reader = new RtCromfsReader(Built);
                Assert.Equal("Hello RT-CROMFS!\n", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
                Assert.Empty(Reader.Read("empty.txt"));
                Assert.Equal(RepeatText(5400), Reader.Read("repeat.txt"));
                Assert.Equal(FillPattern(2000, 73, 19), Reader.Read("binary.bin"));
                Assert.Equal(new byte[2000], Reader.Read("zeros.bin"));
                Assert.Equal(FillPattern(50000, 37, 5), Reader.Read("large.bin"));
                Assert.Equal(Noise(4096, 0x12345678u), Reader.Read("noise.bin"));
                Assert.Equal("max name\n", Encoding.ASCII.GetString(Reader.Read(LongName)));
                Assert.Equal("utf8 name\n", Encoding.UTF8.GetString(Reader.Read(UtfName)));
                Assert.Equal(FillPattern(1000, 13, 7), Reader.Read("dir1/deep/leaf.bin"));
                for (int I = 0; I < 30; I++)
                    Assert.Equal($"file {I:D3}\n",
                        Encoding.ASCII.GetString(Reader.Read($"many/f{I:D3}.txt")));
                Assert.Empty(Reader.ReadDir("empty_dir"));
            }
            finally
            {
                if (File.Exists(Temp)) File.Delete(Temp);
                if (File.Exists(Out)) File.Delete(Out);
            }
        }

        [Fact]
        public void Writer_Builds_New_Nested_Tree_And_Empty_Image()
        {
            var Builder = new RtCromfsBuilder();
            Builder.Directory("/", 0, 0, 0x1FF);
            Builder.Directory("/dir", 0, 0, 0x1ED);
            Builder.Directory("/dir/deep", 0, 0, 0x1ED);
            Builder.Directory("/void", 0, 0, 0x1ED);
            Builder.File("/hello.txt", Encoding.ASCII.GetBytes("Hello new RT-CROMFS\n"), 0, 0, 0x1A4);
            Builder.File("/empty", Array.Empty<byte>(), 0, 0, 0x180);
            Builder.File("/dir/comp.txt", RepeatText(5000), 0, 0, 0x1A4);
            Builder.File("/dir/deep/leaf.bin", FillPattern(1000, 13, 7), 0, 0, 0x1A4);
            byte[] NoiseBlock = Noise(512, 0x12345678u);
            Builder.File("/dir/noise.bin", NoiseBlock, 0, 0, 0x1A4);
            Builder.File("/" + UtfName, Encoding.UTF8.GetBytes("utf8 content\n"), 0, 0, 0x1A4);
            Builder.Directory("/many", 0, 0, 0x1ED);
            for (int I = 0; I < 20; I++)
                Builder.File($"/many/f{I:D3}.txt",
                    Encoding.ASCII.GetBytes($"file {I:D3}\n"), 0, 0, 0x1A4);
            byte[] Built = Builder.GetFilesystemImage();
            Assert.True(Built.Length > 256);

            var Image = RtCromfsImage.TryParse(Built);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(1u, Image.Version);
            Assert.Equal(256u, Image.RootDirPos);
            Assert.Equal(0x1FFu, Image.RootMode);
            Assert.Equal(30, Image.Entries.Length);
            Assert.Equal(26, Image.Entries.Count(E => !E.IsDirectory));
            Assert.Equal(4, Image.Entries.Count(E => E.IsDirectory));
            Assert.All(Image.Entries, E =>
                Assert.Equal(E.IsDirectory ? 0x1FFu : 0x1B6u, E.Mode));

            var Reader = new RtCromfsReader(Built);
            Assert.Equal("Hello new RT-CROMFS\n", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
            Assert.Empty(Reader.Read("empty"));
            Assert.Equal(RepeatText(5000), Reader.Read("dir/comp.txt"));
            Assert.Equal(FillPattern(1000, 13, 7), Reader.Read("dir/deep/leaf.bin"));
            Assert.Equal(NoiseBlock, Reader.Read("dir/noise.bin"));
            Assert.Equal("utf8 content\n", Encoding.UTF8.GetString(Reader.Read(UtfName)));
            for (int I = 0; I < 20; I++)
                Assert.Equal($"file {I:D3}\n",
                    Encoding.ASCII.GetString(Reader.Read($"many/f{I:D3}.txt")));
            Assert.Empty(Reader.ReadDir("void"));
            var EmptyEntry = Find(Image, "empty");
            Assert.Equal(0u, EmptyEntry.OriginSize);
            var NoiseEntry = Find(Image, "dir/noise.bin");
            Assert.Equal(512u, NoiseEntry.OriginSize);
            Assert.True(NoiseEntry.StoredSize > 512u);

            byte[] Empty = new RtCromfsBuilder().GetFilesystemImage();
            Assert.Equal(256, Empty.Length);
            var EmptyImage = RtCromfsImage.TryParse(Empty);
            Assert.NotNull(EmptyImage);
            Assert.True(EmptyImage.Complete);
            Assert.Empty(EmptyImage.Entries);
            Assert.Equal(256u, EmptyImage.RootDirPos);
            Assert.Equal(0u, EmptyImage.RootDirSize);
            Assert.Equal((uint)Empty.Length, EmptyImage.PartitionSize);
            Assert.Equal(0x1FFu, EmptyImage.RootMode);
            Assert.Empty(new RtCromfsReader(Empty).ReadDir("/"));
        }

        [Fact]
        public void Writer_Rejects_Invalid_Tree_And_Names()
        {
            Assert.True(RtCromfsBuilder.ValidateName("abc", out byte[] Bytes, out _));
            Assert.Equal(3, Bytes.Length);
            Assert.True(RtCromfsBuilder.ValidateName(new string('x', 255), out _, out _));
            Assert.False(RtCromfsBuilder.ValidateName("", out _, out _));
            Assert.False(RtCromfsBuilder.ValidateName(".", out _, out _));
            Assert.False(RtCromfsBuilder.ValidateName("..", out _, out _));
            Assert.False(RtCromfsBuilder.ValidateName("a/b", out _, out _));
            Assert.False(RtCromfsBuilder.ValidateName("a\\b", out _, out _));
            Assert.False(RtCromfsBuilder.ValidateName(new string('x', 256), out _, out _));
            Assert.False(RtCromfsBuilder.ValidateName("\uD800", out _, out _));

            var Link = new RtCromfsBuilder();
            Link.SymLink("/L", "T", 0, 0, 0x1FF);
            Assert.Throws<InvalidOperationException>(() => Link.GetFilesystemImage());

            var Block = new RtCromfsBuilder();
            Block.Block("/D", 1, 2, 0, 0, 0x600);
            Assert.Throws<InvalidOperationException>(() => Block.GetFilesystemImage());

            var Char = new RtCromfsBuilder();
            Char.Char("/C", 1, 2, 0, 0, 0x600);
            Assert.Throws<InvalidOperationException>(() => Char.GetFilesystemImage());

            var Fifo = new RtCromfsBuilder();
            Fifo.Fifo("/P", 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Fifo.GetFilesystemImage());

            var Socket = new RtCromfsBuilder();
            Socket.Socket("/S", 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Socket.GetFilesystemImage());

            var Long = new RtCromfsBuilder();
            Long.File("/" + new string('x', 256), new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Long.GetFilesystemImage());

            var Dot = new RtCromfsBuilder();
            Dot.File("/..", new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Dot.GetFilesystemImage());

            var Dup = new RtCromfsBuilder();
            Dup.File("/a", new byte[] { 1 }, 0, 0, 0x1A4);
            Dup.File("/a", new byte[] { 2 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Dup.GetFilesystemImage());

            var Conflict = new RtCromfsBuilder();
            Conflict.File("/a", new byte[] { 1 }, 0, 0, 0x1A4);
            Conflict.File("/a/b", new byte[] { 2 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Conflict.GetFilesystemImage());

            var EmptyPath = new RtCromfsBuilder();
            EmptyPath.File("/", new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => EmptyPath.GetFilesystemImage());
        }

        [Fact]
        public void Reader_Handles_Damaged_Images()
        {
            byte[] Sample = Fixture();
            Assert.Null(RtCromfsImage.TryParse(null));
            Assert.Null(RtCromfsImage.TryParse(new byte[10]));
            Assert.Null(RtCromfsImage.TryParse(new byte[256]));

            byte[] BadMagic = (byte[])Sample.Clone();
            BadMagic[0] = (byte)'X';
            Assert.Null(RtCromfsImage.TryParse(BadMagic));

            byte[] BadPart = (byte[])Sample.Clone();
            RtCromfsImage.WriteU32(BadPart, 16, (uint)BadPart.Length + 100);
            Assert.Null(RtCromfsImage.TryParse(BadPart));

            byte[] BadRootPos = (byte[])Sample.Clone();
            RtCromfsImage.WriteU32(BadRootPos, 20, 10);
            Assert.Null(RtCromfsImage.TryParse(BadRootPos));

            byte[] BadRootSize = (byte[])Sample.Clone();
            RtCromfsImage.WriteU32(BadRootSize, 24, (uint)Sample.Length);
            Assert.Null(RtCromfsImage.TryParse(BadRootSize));

            // A zero name_size in the first root entry stops parsing that
            // directory but still yields an incomplete image object.
            byte[] BadDirent = (byte[])Sample.Clone();
            Assert.Equal((byte)'h', BadDirent[256 + 16]);
            RtCromfsImage.WriteU16(BadDirent, 256 + 2, 0);
            var DirImg = RtCromfsImage.TryParse(BadDirent);
            Assert.NotNull(DirImg);
            Assert.False(DirImg.Complete);
            Assert.Empty(DirImg.Entries);

            // Corrupt zlib payload of a live file: only that file is empty
            // and the image is marked incomplete.
            var Good = RtCromfsImage.TryParse(Sample);
            Assert.NotNull(Good);
            var NoiseEntry = Find(Good, "noise.bin");
            byte[] BadFile = (byte[])Sample.Clone();
            int Mid = (int)NoiseEntry.Location + (int)(NoiseEntry.StoredSize / 2);
            BadFile[Mid] ^= 0xFF;
            var FileImg = RtCromfsImage.TryParse(BadFile);
            Assert.NotNull(FileImg);
            Assert.False(FileImg.Complete);
            Assert.Empty(Find(FileImg, "noise.bin").Content);
            Assert.Equal("Hello RT-CROMFS!\n",
                Encoding.ASCII.GetString(Find(FileImg, "hello.txt").Content));

            // A file declared with a mismatching origin_size cannot decompress.
            byte[] BadOrigin = (byte[])Sample.Clone();
            // First fixture root entry is hello.txt (17 bytes) at offset 256.
            uint HelloPos = RtCromfsImage.ReadU32(BadOrigin, 256 + 12);
            Assert.Equal(17u, RtCromfsImage.ReadU32(BadOrigin, 256 + 8));
            RtCromfsImage.WriteU32(BadOrigin, 256 + 8, 16);
            var OriginImg = RtCromfsImage.TryParse(BadOrigin);
            Assert.NotNull(OriginImg);
            Assert.False(OriginImg.Complete);
            Assert.Empty(Find(OriginImg, "hello.txt").Content);
            Assert.InRange(HelloPos, 256u, (uint)BadOrigin.Length);
        }
    }
}
