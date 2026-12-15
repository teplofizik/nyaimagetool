using System;
using System.IO;
using System.Linq;
using System.Text;
using NyaFs.ImageFormat;
using NyaFsAncientFs;
using Xunit;
using FsFile = NyaFs.Filesystem.Universal.Items.File;

namespace NyaFsTests
{
    public class Rt11Tests
    {
        private static string FixturePath =>
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "rt11", "rt11-256k.dsk");

        private static byte[] Fixture() => File.ReadAllBytes(FixturePath);

        [Fact]
        public void Parses_Fixture()
        {
            var Reader = new Rt11Reader(Fixture());

            Assert.True(Reader.IsComplete);
            Assert.Equal(262144, Reader.VolumeBytes);
            Assert.Equal(4, Reader.ReadDir("/").Length);

            Assert.Equal("Hello RT-11!\n", Encoding.ASCII.GetString(Reader.Read("HELLO.TXT")).TrimEnd('\0'));
            Assert.Equal("second segment\n", Encoding.ASCII.GetString(Reader.Read("SEG2.TXT")).TrimEnd('\0'));

            var Data = Reader.Read("DATA.BIN");
            Assert.NotNull(Data);
            Assert.Equal(1024, Data.Length);
            for (var I = 0; I < 1024; I++)
                Assert.Equal((byte)(I & 0xFF), Data[I]);

            var Root = Reader.ReadDir("/");
            Assert.Contains(Root, E => E.Path == "HELLO.TXT" && E.Mode == 0x1A4u);
            Assert.Contains(Root, E => E.Path == "RO.TXT" && E.Mode == 0x124u);
            Assert.Null(Reader.Read("missing"));
            Assert.Empty(Reader.ReadDir("sub"));
        }

        [Fact]
        public void Decodes_Radix50_Names()
        {
            var Reader = new Rt11Reader(Fixture());
            var Names = Array.ConvertAll(Reader.ReadDir("/"), E => E.Path);
            Assert.Contains("HELLO.TXT", Names);
            Assert.Contains("DATA.BIN", Names);
            Assert.Contains("RO.TXT", Names);
            Assert.Contains("SEG2.TXT", Names);
        }

        [Fact]
        public void Rejects_Non_Rt11_Images()
        {
            Assert.False(Rt11Reader.IsRt11(null));
            Assert.False(Rt11Reader.IsRt11(new byte[262144]));
            Assert.False(Rt11Reader.IsRt11(new byte[100]));

            var Data = Fixture();
            Data[6 * 512] = 0xFF;
            Data[6 * 512 + 1] = 0xFF;
            Assert.False(Rt11Reader.IsRt11(Data));
        }

        [Fact]
        public void Plugin_Detects_Fixture()
        {
            var Plugin = new Rt11FilesystemPlugin();
            var Data = Fixture();

            Assert.True(Plugin.DetectFilesystem(new ImageData(Data, "rt11.dsk")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[262144], "bad.dsk")));
            Assert.NotNull(Plugin.GetFilesystemReader(Data));
        }

        [Fact]
        public void Reads_Real_Rt11_Image_When_Corpus_Is_Present()
        {
            var Images = Environment.GetEnvironmentVariable("NYAIMAGETOOL_IMAGES");
            if (string.IsNullOrEmpty(Images))
                return;

            var Path = System.IO.Path.Combine(Images, "public", "ancient", "rt11v53.dsk");
            if (!File.Exists(Path))
                return;

            var Reader = new Rt11Reader(File.ReadAllBytes(Path));
            Assert.True(Reader.IsComplete);
            var Names = Array.ConvertAll(Reader.ReadDir("/"), E => E.Path);
            Assert.Contains("SWAP.SYS", Names);
            Assert.Contains("RT11FB.SYS", Names);
            Assert.Contains("V5NOTE.TXT", Names);
            Assert.True(Names.Length >= 200);
        }

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 7) & 0xFF)).ToArray();

        private static int Le16(byte[] Data, int Offset) =>
            Data[Offset] | (Data[Offset + 1] << 8);

        private static int SegmentOffset(int Segment) => (6 + (Segment - 1) * 2) * 512;

        private static int SegmentEntryCount(byte[] Image, int Segment)
        {
            int Base = SegmentOffset(Segment);
            for (int I = 0; I < 72; I++)
                if ((Le16(Image, Base + 10 + I * 14) & 0x0800) != 0)
                    return I;
            return 72;
        }

        [Fact]
        public void Writer_RoundTrip()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("HELLO.TXT", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("Hello RT-11!\n")));
            Fs.Fs.Root.Items.Add(new FsFile("DATA.BIN", 0, 0, 0x1A4, Pattern(1024)));
            Fs.Fs.Root.Items.Add(new FsFile("RO.TXT", 0, 0, 0x124,
                Encoding.ASCII.GetBytes("read only\n")));
            Fs.Fs.Root.Items.Add(new FsFile("BIG.DAT", 0, 0, 0x1A4, Pattern(10000)));
            Fs.Fs.Root.Items.Add(new FsFile("EMPTY.TXT", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FsFile("lower.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("lower case name\n")));
            Fs.FsSize = 262144;
            Fs.SetFilesystemOption("rt11", "label", "NYAFS");

            var Writer = new Rt11Writer();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal(262144, Image.Length);
            Assert.Equal(6, Le16(Image, 512 + 468));
            uint Sum = 0;
            for (int I = 0; I < 255; I++)
                Sum += (uint)Le16(Image, 512 + I * 2);
            Assert.Equal((int)(Sum & 0xFFFF), Le16(Image, 512 + 510));

            int Seg = SegmentOffset(1);
            Assert.Equal(4, Le16(Image, Seg + 0));
            Assert.Equal(0, Le16(Image, Seg + 2));
            Assert.Equal(1, Le16(Image, Seg + 4));
            Assert.Equal(14, Le16(Image, Seg + 8));
            Assert.Equal(6, SegmentEntryCount(Image, 1));

            var Reader = new Rt11Reader(Image);
            Assert.Equal(6, Reader.ReadDir("/").Length);
            Assert.Equal("Hello RT-11!\n",
                Encoding.ASCII.GetString(Reader.Read("HELLO.TXT")).TrimEnd('\0'));
            Assert.Equal(Pattern(1024), Reader.Read("DATA.BIN"));
            Assert.Equal(Pattern(10000), Reader.Read("BIG.DAT")[..10000]);
            Assert.Equal(0, Reader.Read("EMPTY.TXT").Length);
            Assert.Equal("lower case name\n",
                Encoding.ASCII.GetString(Reader.Read("LOWER.TXT")).TrimEnd('\0'));

            var Root = Reader.ReadDir("/");
            Assert.Equal(0x124u, Root.First(E => E.Path == "RO.TXT").Mode);
            Assert.Equal(10240u, Root.First(E => E.Path == "BIG.DAT").Size);
        }

        [Theory]
        [InlineData(72, 1)]
        [InlineData(73, 2)]
        [InlineData(144, 2)]
        [InlineData(200, 3)]
        public void Writer_MultiSegment(int Count, int Segments)
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            for (int I = 0; I < Count; I++)
                Fs.Fs.Root.Items.Add(new FsFile("X" + I.ToString("D3"), 0, 0, 0x1A4,
                    new[] { (byte)I }));
            Fs.FsSize = 262144;

            var Writer = new Rt11Writer();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal(Segments, Le16(Image, SegmentOffset(1) + 4)); // high
            Assert.Equal(4, Le16(Image, SegmentOffset(1) + 0));        // total
            Assert.Equal(14, Le16(Image, SegmentOffset(1) + 8));       // data start

            for (int S = 1; S <= Segments; S++)
            {
                int ExpectedNext = (S < Segments) ? S + 1 : 0;
                Assert.Equal(ExpectedNext, Le16(Image, SegmentOffset(S) + 2));
                int Entries = SegmentEntryCount(Image, S);
                int ExpectedEntries = Math.Min(72, Math.Max(0, Count - (S - 1) * 72));
                if (Entries < 72)
                    Assert.Equal(ExpectedEntries, Entries);
                if (ExpectedEntries < 72)
                    Assert.Equal(ExpectedEntries, Entries);
            }

            var Reader = new Rt11Reader(Image);
            Assert.Equal(Count, Reader.ReadDir("/").Length);
        }

        [Fact]
        public void Writer_RebuildsFixture()
        {
            var Reader = new Rt11Reader(Fixture());
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.FsSize = 262144;
            foreach (var Entry in Reader.ReadDir("/"))
                Fs.Fs.Root.Items.Add(new FsFile(Entry.ShortName, 0, 0, Entry.Mode,
                    Reader.Read(Entry.Path)));

            var Writer = new Rt11Writer();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            var Rebuilt = new Rt11Reader(Writer.RawStream);
            Assert.Equal(4, Rebuilt.ReadDir("/").Length);
            Assert.Equal(Reader.Read("HELLO.TXT"), Rebuilt.Read("HELLO.TXT"));
            Assert.Equal(Reader.Read("DATA.BIN"), Rebuilt.Read("DATA.BIN"));
            Assert.Equal(Reader.Read("RO.TXT"), Rebuilt.Read("RO.TXT"));
            Assert.Equal(Reader.Read("SEG2.TXT"), Rebuilt.Read("SEG2.TXT"));
            Assert.Equal(0x124u, Rebuilt.ReadDir("/").First(E => E.Path == "RO.TXT").Mode);
        }

        [Fact]
        public void Writer_RebuildsRealImage_When_Corpus_Is_Present()
        {
            var Images = Environment.GetEnvironmentVariable("NYAIMAGETOOL_IMAGES");
            if (string.IsNullOrEmpty(Images))
                return;

            var Path = System.IO.Path.Combine(Images, "public", "ancient", "rt11v53.dsk");
            if (!File.Exists(Path))
                return;

            var Source = File.ReadAllBytes(Path);
            var Reader = new Rt11Reader(Source);
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.FsSize = Source.Length;
            foreach (var Entry in Reader.ReadDir("/"))
                Fs.Fs.Root.Items.Add(new FsFile(Entry.ShortName, 0, 0, Entry.Mode,
                    Reader.Read(Entry.Path)));

            var Writer = new Rt11Writer();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            var Rebuilt = new Rt11Reader(Writer.RawStream);
            Assert.Equal(Reader.ReadDir("/").Length, Rebuilt.ReadDir("/").Length);
            Assert.Equal(Reader.Read("SWAP.SYS"), Rebuilt.Read("SWAP.SYS"));
            Assert.Equal(Reader.Read("RT11FB.SYS"), Rebuilt.Read("RT11FB.SYS"));
            Assert.Equal(Reader.Read("V5NOTE.TXT"), Rebuilt.Read("V5NOTE.TXT"));
        }

        [Fact]
        public void Writer_RejectsInvalidNames()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("TOOLONGNAME.TXT", 0, 0, 0x1A4, new byte[1]));
            Assert.False(new Rt11Writer().CheckFilesystem(Fs));

            var Duplicate = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Duplicate.Fs.Root.Items.Add(new FsFile("FILE.TXT", 0, 0, 0x1A4, new byte[1]));
            Duplicate.Fs.Root.Items.Add(new FsFile("file.txt", 0, 0, 0x1A4, new byte[1]));
            Assert.False(new Rt11Writer().CheckFilesystem(Duplicate));
        }
    }
}
