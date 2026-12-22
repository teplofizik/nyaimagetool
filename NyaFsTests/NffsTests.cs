using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFs.Processor.Scripting.Commands;
using NyaFsMcuFs;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class NffsTests
    {
        private const int MIB = 1024 * 1024;

        private static byte[] GzFixture(string Name)
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "nffs", Name);
            Assert.True(System.IO.File.Exists(Path), "Missing fixture " + Path);
            using var Stream = System.IO.File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static byte[] Pattern(int Length, int Mul, int Add) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * Mul + Add) & 255)).ToArray();

        private static string LongFileName()
        {
            var Sb = new StringBuilder("long_");
            for (int I = 0; I < 55; I++)
                Sb.Append("name");
            return Sb.ToString();
        }

        private static byte[] ExpectedConfig()
        {
            byte[] Config = Pattern(100, 1, 0);
            for (int I = 0; I < 20; I++)
                Config[50 + I] = (byte)((I * 3 + 11) & 255);
            return Config;
        }

        [Fact]
        public void Parses_Real_Mynewt_Nffs_Fixture()
        {
            byte[] Data = GzFixture("nffs-sample.bin.gz");
            Assert.Equal(MIB, Data.Length);

            var Image = NffsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(4, Image.Areas.Length);
            foreach (var A in Image.Areas)
            {
                Assert.Equal(256 * 1024u, A.Length);
                Assert.Equal(NffsImage.AreaVersion, A.Version);
                Assert.Equal((byte)0, A.Reserved);
            }
            Assert.True(Image.Areas[0].IsScratch);
            Assert.Equal(new byte[] { 1, 2, 3 }, Image.Areas.Skip(1).Select(A => A.Id).ToArray());

            Assert.Equal(42, Image.Entries.Length);
            Assert.Equal(4, Image.Entries.Count(E => E.IsDirectory));
            Assert.Equal(38, Image.Entries.Count(E => !E.IsDirectory));
            Assert.Contains(Image.Entries, E => E.Path == "lost+found" && E.IsDirectory);
            Assert.Contains(Image.Entries, E => E.Path == "many" && E.IsDirectory);
            Assert.Contains(Image.Entries, E => E.Path == "sub" && E.IsDirectory);
            Assert.Contains(Image.Entries, E => E.Path == "sub/deep" && E.IsDirectory);
            Assert.Contains(Image.Entries, E => E.Path == "renamed.txt" && !E.IsDirectory);
            Assert.DoesNotContain(Image.Entries, E => E.Path == "old.txt");
            Assert.DoesNotContain(Image.Entries, E => E.Path == "deleted.txt");

            var Reader = new NffsReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal(MIB, Reader.TotalSize);
            Assert.True(Reader.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0u, U);
            Assert.Equal(0u, G);
            Assert.Equal(0x1EDu, M);

            Assert.Equal("Hello NFFS!\n", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
            Assert.Empty(Reader.Read("empty.txt"));
            Assert.Equal(ExpectedConfig(), Reader.Read("config.bin"));
            Assert.Equal(Pattern(300000, 31, 7), Reader.Read("big.bin"));
            Assert.Equal("Nested NFFS file\n", Encoding.ASCII.GetString(Reader.Read("sub/nested.txt")));
            Assert.Equal(Pattern(3000, 13, 5), Reader.Read("sub/deep/leaf.bin"));
            string LongName = LongFileName();
            Assert.Equal("long name content\n", Encoding.ASCII.GetString(Reader.Read(LongName)));
            for (int I = 0; I < 30; I++)
                Assert.Equal($"file-{I:D2}-content\n",
                    Encoding.ASCII.GetString(Reader.Read($"many/f{I:D2}.txt")));
            Assert.Null(Reader.Read("missing.txt"));
            Assert.Null(Reader.Read("sub"));
            Assert.Null(Reader.ReadLink("hello.txt"));
            Assert.Null(Reader.ReadDevice("hello.txt"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(9, Root.Length);
            Assert.Contains(Root, E => E.Path == "lost+found" && E.NodeType == FilesystemItemType.Directory);
            Assert.Contains(Root, E => E.Path == "hello.txt" && E.NodeType == FilesystemItemType.File && E.Mode == 0x1A4);
            Assert.Contains(Root, E => E.Path == LongName && E.Size == 18);
            Assert.Equal(30, Reader.ReadDir("many").Length);
            Assert.Equal(2, Reader.ReadDir("sub").Length);
            Assert.Single(Reader.ReadDir("sub/deep"));
            Assert.Empty(Reader.ReadDir("hello.txt"));
            Assert.Equal(0, Reader.ReadDir("lost+found").Length);

            var Plugin = new NffsFilesystemPlugin();
            Assert.Equal("nffs", Plugin.Format);
            Assert.True(Plugin.SupportRead);
            Assert.True(Plugin.SupportWrite);
            Assert.Contains("mynewt-nffs", Plugin.Aliases);
            Assert.Contains("nffs", Plugin.Aliases);
            Assert.Contains(Plugin.Options, O => O.Name == "areas");
            Assert.False(string.IsNullOrWhiteSpace(Plugin.Description));
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[MIB])));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[64])));
        }

        [Fact]
        public void Parses_Real_Empty_Mynewt_Fixture()
        {
            byte[] Data = GzFixture("nffs-empty.bin.gz");
            Assert.Equal(MIB, Data.Length);
            var Image = NffsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(4, Image.Areas.Length);
            Assert.Single(Image.Entries);
            Assert.Equal("lost+found", Image.Entries[0].Path);
            Assert.True(Image.Entries[0].IsDirectory);

            var Reader = new NffsReader(Data);
            Assert.Single(Reader.ReadDir("/"));
            Assert.Empty(Reader.ReadDir("lost+found"));
            Assert.Null(Reader.Read("hello.txt"));
        }

        [Fact]
        public void Writer_Empty_Image_Matches_Official_Byte_For_Byte()
        {
            byte[] Official = GzFixture("nffs-empty.bin.gz");
            byte[] Built = new NffsBuilder(MIB, 4).GetFilesystemImage();
            Assert.Equal(Official, Built);

            var Image = NffsImage.TryParse(Built);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Single(Image.Entries);
            Assert.Equal("lost+found", Image.Entries[0].Path);
        }

        [Fact]
        public void Writer_RoundTrips_Real_Fixture_Through_Store()
        {
            byte[] Fixture = GzFixture("nffs-sample.bin.gz");
            string Temp = Path.Combine(Path.GetTempPath(), "nyafs-nffs-" + Guid.NewGuid().ToString("N") + ".bin");
            string Out = Path.Combine(Path.GetTempPath(), "nyafs-nffs-out-" + Guid.NewGuid().ToString("N") + ".bin");
            File.WriteAllBytes(Temp, Fixture);

            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new NffsFilesystemPlugin());

                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Temp + "\"" }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("nffs", Fs.FilesystemFormat);
                Assert.Equal(MIB, Fs.FsSize);
                Assert.Equal("4", Fs.GetFilesystemOption("nffs", "areas"));

                var Result = new Store().Get(new ScriptArgs(1, new[] { Out, "ramfs", "nffs" })).Exec(Proc);
                Assert.Equal(ScriptStepStatus.Ok, Result.Status);

                byte[] Built = File.ReadAllBytes(Out);
                Assert.Equal(MIB, Built.Length);
                var Image = NffsImage.TryParse(Built);
                Assert.NotNull(Image);
                Assert.True(Image.Complete);
                Assert.Equal(4, Image.Areas.Length);
                Assert.Equal(42, Image.Entries.Length);

                var Reader = new NffsReader(Built);
                Assert.Equal("Hello NFFS!\n", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
                Assert.Equal(ExpectedConfig(), Reader.Read("config.bin"));
                Assert.Equal(Pattern(300000, 31, 7), Reader.Read("big.bin"));
                Assert.Equal(Pattern(3000, 13, 5), Reader.Read("sub/deep/leaf.bin"));
                Assert.Equal("long name content\n", Encoding.ASCII.GetString(Reader.Read(LongFileName())));
                Assert.Equal("renamed content\n", Encoding.ASCII.GetString(Reader.Read("renamed.txt")));
                Assert.Null(Reader.Read("deleted.txt"));
                Assert.Null(Reader.Read("old.txt"));
                for (int I = 0; I < 30; I++)
                    Assert.Equal($"file-{I:D2}-content\n",
                        Encoding.ASCII.GetString(Reader.Read($"many/f{I:D2}.txt")));
            }
            finally
            {
                if (File.Exists(Temp)) File.Delete(Temp);
                if (File.Exists(Out)) File.Delete(Out);
            }
        }

        [Fact]
        public void Writer_Builds_Nested_Tree_With_Automatic_And_Explicit_Size()
        {
            string LongName = new string('x', 200);
            var Builder = new NffsBuilder(0, 4);
            Builder.Directory("/a", 0, 0, 0x1ED);
            Builder.Directory("/a/b", 0, 0, 0x1ED);
            Builder.File("/a/b/" + LongName, Pattern(5000, 17, 3), 0, 0, 0x1A4);
            Builder.File("/empty", Array.Empty<byte>(), 0, 0, 0x1A4);
            Builder.File("/a/small.txt", Encoding.ASCII.GetBytes("small"), 0, 0, 0x1A4);
            Builder.Directory("/lost+found", 0, 0, 0x1ED);
            Builder.File("/lost+found/recovered.bin", Pattern(3000, 29, 1), 0, 0, 0x1A4);

            byte[] ImageBytes = Builder.GetFilesystemImage();
            Assert.Equal(0, ImageBytes.Length % (4 * 4096));
            Assert.True(ImageBytes.Length >= 4 * 8192);

            var Image = NffsImage.TryParse(ImageBytes);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(4, Image.Areas.Length);
            var Reader = new NffsReader(ImageBytes);
            Assert.Equal(Pattern(5000, 17, 3), Reader.Read("a/b/" + LongName));
            Assert.Empty(Reader.Read("empty"));
            Assert.Equal("small", Encoding.ASCII.GetString(Reader.Read("a/small.txt")));
            Assert.Equal(Pattern(3000, 29, 1), Reader.Read("lost+found/recovered.bin"));
            Assert.Equal(3, Reader.ReadDir("/").Length);
            Assert.Equal(2, Reader.ReadDir("a").Length);
            Assert.Single(Reader.ReadDir("a/b"));

            byte[] Fixed = new NffsBuilder(65536, 4).GetFilesystemImage();
            Assert.Equal(65536, Fixed.Length);
            var FixedImage = NffsImage.TryParse(Fixed);
            Assert.NotNull(FixedImage);
            Assert.True(FixedImage.Complete);
            Assert.Equal(4, FixedImage.Areas.Length);
            Assert.All(FixedImage.Areas, A => Assert.Equal(16384u, A.Length));

            byte[] NonPow = new NffsBuilder(100000, 5).GetFilesystemImage();
            Assert.Equal(100000, NonPow.Length);
            var NonPowImage = NffsImage.TryParse(NonPow);
            Assert.NotNull(NonPowImage);
            Assert.Equal(5, NonPowImage.Areas.Length);
            Assert.Equal(20000u, NonPowImage.Areas[0].Length);
        }

        [Fact]
        public void Writer_Rejects_Invalid_Tree_And_Options()
        {
            var Link = new NffsBuilder(65536, 4);
            Link.SymLink("/x", "y", 0, 0, 0x1FF);
            Assert.Throws<InvalidOperationException>(() => Link.GetFilesystemImage());

            var Device = new NffsBuilder(65536, 4);
            Device.Char("/dev", 1, 3, 0, 0, 0x200);
            Assert.Throws<InvalidOperationException>(() => Device.GetFilesystemImage());

            var Duplicate = new NffsBuilder(65536, 4);
            Duplicate.File("/a.txt", new byte[] { 1 }, 0, 0, 0x1A4);
            Duplicate.File("/a.txt", new byte[] { 2 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Duplicate.GetFilesystemImage());

            var Conflict = new NffsBuilder(65536, 4);
            Conflict.Directory("/a", 0, 0, 0x1ED);
            Conflict.File("/a", new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Conflict.GetFilesystemImage());

            var BadName = new NffsBuilder(65536, 4);
            BadName.File("/bad\0name", new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => BadName.GetFilesystemImage());

            var DotName = new NffsBuilder(65536, 4);
            DotName.Directory("/..", 0, 0, 0x1ED);
            Assert.Throws<InvalidOperationException>(() => DotName.GetFilesystemImage());

            var TooLong = new NffsBuilder(65536, 4);
            TooLong.File("/" + new string('a', 257), new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => TooLong.GetFilesystemImage());

            var TooSmall = new NffsBuilder(65536, 4);
            TooSmall.File("/big", new byte[70000], 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => TooSmall.GetFilesystemImage());

            Assert.Throws<InvalidOperationException>(() => new NffsBuilder(100000, 3).GetFilesystemImage());
            Assert.Throws<InvalidOperationException>(() => new NffsBuilder(65536, 1).GetFilesystemImage());
            Assert.Throws<InvalidOperationException>(() => new NffsBuilder(65536, 65).GetFilesystemImage());
            Assert.Throws<InvalidOperationException>(() => new NffsBuilder(4 * 128, 4).GetFilesystemImage());
        }

        [Fact]
        public void Reader_Handles_Damaged_Areas_And_Records()
        {
            byte[] Empty = GzFixture("nffs-empty.bin.gz");

            byte[] BadMagic = (byte[])Empty.Clone();
            BadMagic[0] = 0;
            Assert.Null(NffsImage.TryParse(BadMagic));

            byte[] BadVersion = (byte[])Empty.Clone();
            BadVersion[256 * 1024 + 20] = 2;
            Assert.Null(NffsImage.TryParse(BadVersion));

            byte[] BadLength = (byte[])Empty.Clone();
            NffsImage.WriteU32(BadLength, 16, 0x7FFFFF);
            Assert.Null(NffsImage.TryParse(BadLength));

            byte[] Truncated = Empty.Take(Empty.Length - 1).ToArray();
            Assert.Null(NffsImage.TryParse(Truncated));

            byte[] NoScratch = (byte[])Empty.Clone();
            NoScratch[23] = 1;
            Assert.Null(NffsImage.TryParse(NoScratch));

            byte[] TooSmallScratch = (byte[])Empty.Clone();
            NffsImage.WriteU32(TooSmallScratch, 16, 128);
            Assert.Null(NffsImage.TryParse(TooSmallScratch));

            // A corrupted data-block CRC marks the image incomplete.
            var SingleBuilder = new NffsBuilder(65536, 4);
            SingleBuilder.File("/a.txt", Encoding.ASCII.GetBytes("hello"), 0, 0, 0x1A4);
            byte[] Good = SingleBuilder.GetFilesystemImage();
            byte[] BadBlock = (byte[])Good.Clone();
            int At = FindBytes(BadBlock, Encoding.ASCII.GetBytes("hello"));
            Assert.True(At > 0);
            BadBlock[At + 2] ^= 0x55;
            var Image = NffsImage.TryParse(BadBlock);
            Assert.NotNull(Image);
            Assert.False(Image.Complete);
            Assert.Contains(Image.Entries, E => E.Path == "lost+found");

            // Corrupting an inode record CRC is detected and marks the image
            // incomplete.
            byte[] BadName = (byte[])Good.Clone();
            int NameAt = FindBytes(BadName, Encoding.ASCII.GetBytes("a.txt"));
            Assert.True(NameAt > 0);
            BadName[NameAt] = (byte)'A';
            var NameImage = NffsImage.TryParse(BadName);
            Assert.NotNull(NameImage);
            Assert.False(NameImage.Complete);

            // Broken block chain (predecessor pointing to itself, CRC fixed):
            // the owning file is dropped and the image is incomplete.
            byte[] Cycle = (byte[])Good.Clone();
            int BlockAt = FindBytes(Cycle, Encoding.ASCII.GetBytes("hello")) - 20;
            Assert.True(BlockAt >= 0);
            Assert.True(NffsImage.ReadU32(Cycle, BlockAt) >= 0x80000000u);
            uint BlockId = NffsImage.ReadU32(Cycle, BlockAt);
            NffsImage.WriteU32(Cycle, BlockAt + 8, BlockId); // prev_id = self
            ushort Crc = NffsImage.Crc16(Cycle, BlockAt, 18);
            Crc = NffsImage.Crc16(Cycle, BlockAt + 20, NffsImage.ReadU16(Cycle, BlockAt + 16), Crc);
            NffsImage.WriteU16(Cycle, BlockAt + 18, Crc);
            var CycleImage = NffsImage.TryParse(Cycle);
            Assert.NotNull(CycleImage);
            Assert.False(CycleImage.Complete);
            Assert.DoesNotContain(CycleImage.Entries, E => E.Path == "a.txt");
            Assert.Contains(CycleImage.Entries, E => E.Path == "lost+found");
        }

        private static int FindBytes(byte[] Haystack, byte[] Needle)
        {
            for (int I = 0; I <= Haystack.Length - Needle.Length; I++)
            {
                bool Match = true;
                for (int J = 0; J < Needle.Length; J++)
                    if (Haystack[I + J] != Needle[J]) { Match = false; break; }
                if (Match) return I;
            }
            return -1;
        }
    }
}
