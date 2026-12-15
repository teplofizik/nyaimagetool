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
    public class TrDosTests
    {
        private static string FixturePath =>
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "trdos", "e96info2.trd");

        private static byte[] Fixture() => File.ReadAllBytes(FixturePath);

        [Fact]
        public void Parses_Fixture()
        {
            var Reader = new TrDosReader(Fixture());

            Assert.True(Reader.IsComplete);
            Assert.Equal(16896, Reader.VolumeBytes);
            Assert.Equal(2, Reader.ReadDir("/").Length);

            var Program = Reader.Read("E96INFO2.B");
            Assert.NotNull(Program);
            Assert.Equal(12544, Program.Length);
            Assert.Equal(0x00, Program[0]);
            Assert.Equal(0x01, Program[1]);

            var Boot = Reader.Read("boot.B");
            Assert.NotNull(Boot);
            Assert.Equal(32, Boot.Length);
            Assert.Equal(0x00, Boot[0]);
            Assert.Equal(0x01, Boot[1]);
        }

        [Fact]
        public void Reader_Exposes_Flat_Files()
        {
            var Reader = new TrDosReader(Fixture());

            var Root = Reader.ReadDir("/");
            Assert.Equal(2, Root.Length);
            Assert.Contains(Root, E => E.Path == "E96INFO2.B" && E.Size == 12544u);
            Assert.Contains(Root, E => E.Path == "boot.B" && E.Size == 32u);
            Assert.Null(Reader.Read("missing"));
            Assert.Empty(Reader.ReadDir("sub"));
        }

        [Fact]
        public void Rejects_Non_Trdos_Images()
        {
            Assert.False(TrDosReader.IsTrDos(null));
            Assert.False(TrDosReader.IsTrDos(new byte[16896]));
            Assert.False(TrDosReader.IsTrDos(new byte[100]));

            var Data = Fixture();
            Data[0x800 + 227] = 0;
            Assert.False(TrDosReader.IsTrDos(Data));

            var Header = Fixture();
            Header[0x800] = 0x59;
            Assert.False(TrDosReader.IsTrDos(Header));
        }

        [Fact]
        public void Plugin_Detects_Fixture()
        {
            var Plugin = new TrDosFilesystemPlugin();
            var Data = Fixture();

            Assert.True(Plugin.DetectFilesystem(new ImageData(Data, "disk.trd")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[16896], "bad.trd")));
            Assert.NotNull(Plugin.GetFilesystemReader(Data));
        }

        [Fact]
        public void Reads_Real_Full_Image_When_Corpus_Is_Present()
        {
            var Images = Environment.GetEnvironmentVariable("NYAIMAGETOOL_IMAGES");
            if (string.IsNullOrEmpty(Images))
                return;

            var Path = System.IO.Path.Combine(Images, "public", "ancient", "trdos-size-matters.trd");
            if (!File.Exists(Path))
                return;

            var Reader = new TrDosReader(File.ReadAllBytes(Path));
            Assert.True(Reader.IsComplete);
            Assert.Equal(8, Reader.ReadDir("/").Length);

            Assert.Equal(24064, Reader.Read("EFFECT.C").Length);
            Assert.Equal(7346, Reader.Read("PAGE0.C").Length);
            Assert.Equal(429, Reader.Read("PREVIEW.B").Length);
        }

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 7) & 0xFF)).ToArray();

        private static int Le16(byte[] Data, int Offset) =>
            Data[Offset] | (Data[Offset + 1] << 8);

        [Fact]
        public void Writer_RoundTrip()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("HELLO.B", 0, 0, 0x1A4, Pattern(100)));
            Fs.Fs.Root.Items.Add(new FsFile("CODE.C", 0, 0, 0x1A4, Pattern(1000)));
            Fs.Fs.Root.Items.Add(new FsFile("ARR.D", 0, 0, 0x1A4, Pattern(500)));
            Fs.Fs.Root.Items.Add(new FsFile("NOEXT", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("no extension here\n")));
            Fs.Fs.Root.Items.Add(new FsFile("EMPTY.B", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.SetFilesystemOption("trdos", "label", "TEST");
            Fs.SetFilesystemOption("trdos", "address", "32768");

            var Writer = new TrDosWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal(655360, Image.Length);
            Assert.Equal(22, Image[0x800 + 227]);
            Assert.Equal(5, Image[0x800 + 228]);
            Assert.Equal(0x10, Image[0x800 + 231]);
            Assert.Equal("TEST", Encoding.ASCII.GetString(Image, 0x800 + 245, 4));

            // Catalogue: B/C/D parameters, contiguous allocation from track 1.
            Assert.Equal(0, Image[32 + 9] | (Image[32 + 10] << 8));   // ARR.D P1
            Assert.Equal(500, Image[32 + 11] | (Image[32 + 12] << 8)); // ARR.D P2

            var Reader = new TrDosReader(Image);
            Assert.Equal(5, Reader.ReadDir("/").Length);
            Assert.Equal(Pattern(100), Reader.Read("HELLO.B"));
            Assert.Equal(Pattern(1000), Reader.Read("CODE.C"));
            Assert.Equal(Pattern(500), Reader.Read("ARR.D"));
            Assert.Equal("no extension here\n",
                Encoding.ASCII.GetString(Reader.Read("NOEXT.B")));
            Assert.Equal(0, Reader.Read("EMPTY.B").Length);
        }

        [Theory]
        [InlineData(22, 655360)]
        [InlineData(23, 327680)]
        [InlineData(24, 327680)]
        [InlineData(25, 163840)]
        public void Writer_Geometries(int Type, int Size)
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("ONE.B", 0, 0, 0x1A4, Pattern(300)));
            Fs.Fs.Root.Items.Add(new FsFile("TWO.C", 0, 0, 0x1A4, Pattern(700)));
            Fs.FsSize = Size;
            Fs.SetFilesystemOption("trdos", "type", Type.ToString());
            Fs.SetFilesystemOption("trdos", "label", "GEO");

            var Writer = new TrDosWriter();
            Writer.WriteFs(Fs);
            Assert.Equal(Size, Writer.RawStream.Length);
            Assert.Equal(Type, Writer.RawStream[0x800 + 227]);
            Assert.Equal(0x10, Writer.RawStream[0x800 + 231]);

            int Total = Size / 256;
            int Used = 2 + 3;
            Assert.Equal(Total - 16 - Used, Le16(Writer.RawStream, 0x800 + 229));

            var Reader = new TrDosReader(Writer.RawStream);
            Assert.Equal(Pattern(300), Reader.Read("ONE.B"));
            Assert.Equal(Pattern(700), Reader.Read("TWO.C"));
        }

        [Fact]
        public void Writer_FullCatalogue()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            for (int I = 0; I < 128; I++)
                Fs.Fs.Root.Items.Add(new FsFile("T" + I.ToString("D3") + ".B", 0, 0, 0x1A4,
                    new[] { (byte)I }));

            var Writer = new TrDosWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            Assert.Equal(128, Writer.RawStream[0x800 + 228]);

            var Reader = new TrDosReader(Writer.RawStream);
            Assert.Equal(128, Reader.ReadDir("/").Length);
        }

        [Fact]
        public void Writer_RejectsOversizedFiles()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("BIG.B", 0, 0, 0x1A4,
                new byte[255 * 256 + 1]));

            var Writer = new TrDosWriter();
            Assert.False(Writer.CheckFilesystem(Fs));
        }

        [Fact]
        public void Writer_RebuildsFixture()
        {
            var Reader = new TrDosReader(Fixture());
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.FsSize = 655360;
            foreach (var Entry in Reader.ReadDir("/"))
                Fs.Fs.Root.Items.Add(new FsFile(Entry.ShortName, 0, 0, Entry.Mode,
                    Reader.Read(Entry.Path)));

            var Writer = new TrDosWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            var Rebuilt = new TrDosReader(Writer.RawStream);
            Assert.Equal(2, Rebuilt.ReadDir("/").Length);
            Assert.Equal(Reader.Read("E96INFO2.B"), Rebuilt.Read("E96INFO2.B"));
            Assert.Equal(Reader.Read("boot.B"), Rebuilt.Read("boot.B"));
        }
    }
}
