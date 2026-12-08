using System;
using System.IO;
using System.Linq;
using System.Text;
using NyaFs.ImageFormat;
using NyaFsAncientFs;
using Xunit;
using FsDir = NyaFs.Filesystem.Universal.Items.Dir;
using FsFile = NyaFs.Filesystem.Universal.Items.File;

namespace NyaFsTests
{
    public class AndosTests
    {
        private static string FixturePath =>
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "andos", "andos-800k.img");

        private static byte[] Fixture() => File.ReadAllBytes(FixturePath);

        [Fact]
        public void Parses_Fixture()
        {
            var Reader = new AndosReader(Fixture());

            Assert.True(Reader.IsComplete);
            Assert.Equal(819200, Reader.VolumeBytes);
            Assert.Equal(4, Reader.ReadDir("/").Length);

            Assert.Equal(47104, Reader.Read("ANDOS.SYS").Length);
            Assert.Equal("Hello ANDOS!", Encoding.ASCII.GetString(Reader.Read("HELLO")));
            Assert.Equal("ANDOS text file\n", Encoding.ASCII.GetString(Reader.Read("TEXT")));

            var Data = Reader.Read("DATA");
            Assert.NotNull(Data);
            Assert.Equal(3000, Data.Length);
            for (var I = 0; I < Data.Length; I++)
                Assert.Equal((byte)((I * 7 + 3) & 0xFF), Data[I]);
        }

        [Fact]
        public void Reader_Exposes_Flat_Root()
        {
            var Reader = new AndosReader(Fixture());

            var Root = Reader.ReadDir("/");
            Assert.Equal(4, Root.Length);
            Assert.Contains(Root, E => E.Path == "ANDOS.SYS" && E.Size == 47104u);
            Assert.Contains(Root, E => E.Path == "HELLO" && E.Size == 12u);
            Assert.Contains(Root, E => E.Path == "DATA" && E.Size == 3000u);
            Assert.Contains(Root, E => E.Path == "TEXT" && E.Size == 16u);
            Assert.Null(Reader.Read("missing"));
            Assert.Empty(Reader.ReadDir("sub"));
        }

        [Fact]
        public void Builds_Subdirectory_Tree()
        {
            var Data = (byte[])Fixture().Clone();
            const int Root = (1 + 2 * 2) * 512; // reserved=1, 2 FATs, 2 sectors each

            // Turn the first free entry into subdirectory marker 1 / "SUB".
            var Marker = Root + 4 * 32;
            Array.Clear(Data, Marker, 32);
            Buffer.BlockCopy(Encoding.ASCII.GetBytes("SUB"), 0, Data, Marker, 3);
            Data[Marker + 11] = 0x10; // directory
            Data[Marker + 20] = 1;    // this subdirectory number
            Data[Marker + 21] = 0;    // parent = root

            // Move HELLO into subdirectory 1.
            Data[Root + 1 * 32 + 21] = 1;

            var Reader = new AndosReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal("Hello ANDOS!", Encoding.ASCII.GetString(Reader.Read("SUB/HELLO")));
            Assert.Contains(Reader.ReadDir("/"), E => E.Path == "SUB" && E.NodeType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory);
            Assert.Contains(Reader.ReadDir("SUB"), E => E.Path == "SUB/HELLO" && E.Size == 12u);
        }

        [Fact]
        public void Rejects_Non_Andos_Images()
        {
            Assert.False(AndosReader.IsAndos(null));
            Assert.False(AndosReader.IsAndos(new byte[819200]));
            Assert.False(AndosReader.IsAndos(new byte[100]));

            var Data = Fixture();
            Data[4] = (byte)'X';
            Assert.False(AndosReader.IsAndos(Data));
        }

        [Fact]
        public void Plugin_Detects_Fixture()
        {
            var Plugin = new AndosFilesystemPlugin();
            var Data = Fixture();

            Assert.True(Plugin.DetectFilesystem(new ImageData(Data, "disk.img")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[819200], "bad.img")));
            Assert.NotNull(Plugin.GetFilesystemReader(Data));
        }

        [Fact]
        public void Reads_Real_Andos_Image_When_Corpus_Is_Present()
        {
            var Images = Environment.GetEnvironmentVariable("NYAIMAGETOOL_IMAGES");
            if (string.IsNullOrEmpty(Images))
                return;

            var Path = System.IO.Path.Combine(Images, "public", "ancient", "andos-800k.img");
            if (!File.Exists(Path))
                return;

            var Reader = new AndosReader(File.ReadAllBytes(Path));
            Assert.True(Reader.IsComplete);
            Assert.Single(Reader.ReadDir("/"));
            Assert.Equal(47104, Reader.Read("ANDOS.SYS").Length);
        }

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 7) & 0xFF)).ToArray();

        private static int RawNameOffset(byte[] Image, string Name)
        {
            const int Root = (1 + 2 * 2) * 512;
            for (int I = 0; I < 112; I++)
            {
                int Offset = Root + I * 32;
                if (Image[Offset] == 0)
                    break;
                string Base = Encoding.ASCII.GetString(Image, Offset, 8).TrimEnd();
                string Ext = Encoding.ASCII.GetString(Image, Offset + 8, 3).TrimEnd();
                if ((Ext.Length > 0) ? (Base + "." + Ext == Name) : (Base == Name))
                    return Offset;
            }
            return -1;
        }

        [Fact]
        public void Writer_RoundTrip()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("ANDOS.SYS", 0, 0, 0x1A4, Pattern(47104)));
            Fs.Fs.Root.Items.Add(new FsFile("HELLO", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("Hello ANDOS!")));
            Fs.Fs.Root.Items.Add(new FsFile("DATA", 0, 0, 0x1A4,
                Enumerable.Range(0, 3000).Select(I => (byte)((I * 7 + 3) & 0xFF)).ToArray()));
            Fs.Fs.Root.Items.Add(new FsFile("TEXT", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("ANDOS text file\n")));
            Fs.Fs.Root.Items.Add(new FsFile("EMPTY", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FsFile("RO", 0, 0, 0x124, new byte[] { 1, 2, 3 }));

            var Sub = new FsDir("SUB", 0, 0, 0x1ED);
            Sub.Items.Add(new FsFile("NESTED", 0, 0, 0x1A4, Pattern(100)));
            Fs.Fs.Root.Items.Add(Sub);
            Fs.FsSize = 819200;
            Fs.SetFilesystemOption("andos", "label", "NYAFS");

            var Writer = new AndosWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal(819200, Image.Length);
            Assert.Equal((byte)'A', Image[4]);
            Assert.Equal((byte)'N', Image[5]);
            Assert.Equal((byte)'D', Image[6]);
            Assert.Equal((byte)'O', Image[7]);
            Assert.Equal((byte)'S', Image[8]);
            Assert.Equal(0x0200, Image[11] | (Image[12] << 8));
            Assert.Equal(4, Image[13]);
            Assert.Equal(112, Image[17] | (Image[18] << 8));
            Assert.Equal(1600, Image[19] | (Image[20] << 8));
            Assert.Equal(0xF9, Image[21]);
            Assert.Equal("FAT12   ", Encoding.ASCII.GetString(Image, 54, 8));

            var Fat1 = Image[512..1536];
            var Fat2 = Image[1536..2560];
            Assert.Equal(Fat1, Fat2);
            Assert.Equal(0xF9, Fat1[0]);
            Assert.Equal(0xFF, Fat1[1]);
            Assert.Equal(0xFF, Fat1[2]);

            int SubOffset = RawNameOffset(Image, "SUB");
            Assert.True(SubOffset >= 0);
            Assert.Equal(0x10, Image[SubOffset + 11]);
            Assert.Equal(1, Image[SubOffset + 20]);
            Assert.Equal(0, Image[SubOffset + 21]);
            Assert.Equal(0, Image[SubOffset + 26] | (Image[SubOffset + 27] << 8));

            int NestedOffset = RawNameOffset(Image, "NESTED");
            Assert.Equal(1, Image[NestedOffset + 21]);

            int RoOffset = RawNameOffset(Image, "RO");
            Assert.Equal(0x01, Image[RoOffset + 11]);

            var Reader = new AndosReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(7, Reader.ReadDir("/").Length);
            Assert.Equal(Pattern(47104), Reader.Read("ANDOS.SYS"));
            Assert.Equal("Hello ANDOS!", Encoding.ASCII.GetString(Reader.Read("HELLO")));
            Assert.Equal(Pattern(100), Reader.Read("SUB/NESTED"));
            Assert.Equal(0, Reader.Read("EMPTY").Length);
            Assert.Equal(0x124u, Reader.ReadDir("/").First(E => E.Path == "RO").Mode);
            Assert.Contains(Reader.ReadDir("SUB"), E => E.Path == "SUB/NESTED");
        }

        [Fact]
        public void Writer_RebuildsFixture()
        {
            var Source = Fixture();
            var Reader = new AndosReader(Source);
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.FsSize = 819200;
            foreach (var Entry in Reader.ReadDir("/"))
                Fs.Fs.Root.Items.Add(new FsFile(Entry.ShortName, 0, 0, Entry.Mode,
                    Reader.Read(Entry.Path)));

            var Writer = new AndosWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            // Same file order and sizes give the same FAT12 allocation.
            Assert.Equal(Source[512..2560], Writer.RawStream[512..2560]);

            var Rebuilt = new AndosReader(Writer.RawStream);
            Assert.Equal(4, Rebuilt.ReadDir("/").Length);
            Assert.Equal(Reader.Read("ANDOS.SYS"), Rebuilt.Read("ANDOS.SYS"));
            Assert.Equal(Reader.Read("HELLO"), Rebuilt.Read("HELLO"));
            Assert.Equal(Reader.Read("DATA"), Rebuilt.Read("DATA"));
            Assert.Equal(Reader.Read("TEXT"), Rebuilt.Read("TEXT"));
        }

        [Fact]
        public void Writer_NestedDirectories()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            var A = new FsDir("A", 0, 0, 0x1ED);
            var B = new FsDir("B", 0, 0, 0x1ED);
            A.Items.Add(new FsFile("ONE", 0, 0, 0x1A4, new byte[] { 1 }));
            B.Items.Add(new FsFile("TWO", 0, 0, 0x1A4, new byte[] { 2 }));
            A.Items.Add(B);
            Fs.Fs.Root.Items.Add(A);
            Fs.FsSize = 819200;

            var Writer = new AndosWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            var Reader = new AndosReader(Writer.RawStream);
            Assert.Equal(1, Reader.Read("A/ONE").Length);
            Assert.Equal(1, Reader.Read("A/B/TWO").Length);
            Assert.Contains(Reader.ReadDir("/A"), E => E.Path == "A/B" &&
                E.NodeType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory);
        }

        [Fact]
        public void Writer_AcceptsFullRootAndRejectsOverflow()
        {
            var Full = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            for (int I = 0; I < 112; I++)
                Full.Fs.Root.Items.Add(new FsFile("F" + I.ToString("D3"), 0, 0, 0x1A4,
                    new[] { (byte)I }));
            Full.FsSize = 819200;
            var Writer = new AndosWriter();
            Assert.True(Writer.CheckFilesystem(Full));
            Writer.WriteFs(Full);
            Assert.Equal(112, new AndosReader(Writer.RawStream).ReadDir("/").Length);

            var Over = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            for (int I = 0; I < 113; I++)
                Over.Fs.Root.Items.Add(new FsFile("F" + I.ToString("D3"), 0, 0, 0x1A4,
                    new[] { (byte)I }));
            Assert.False(Writer.CheckFilesystem(Over));
        }

        [Fact]
        public void Writer_EmptyVolume()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.FsSize = 819200;

            var Writer = new AndosWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            var Reader = new AndosReader(Writer.RawStream);
            Assert.True(Reader.IsComplete);
            Assert.Empty(Reader.ReadDir("/"));
        }

        [Fact]
        public void Writer_RejectsInvalidNames()
        {
            var Long = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Long.Fs.Root.Items.Add(new FsFile("TOOLONGNAME.TXT", 0, 0, 0x1A4, new byte[1]));
            Assert.False(new AndosWriter().CheckFilesystem(Long));

            var Duplicate = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Duplicate.Fs.Root.Items.Add(new FsFile("FILE.TXT", 0, 0, 0x1A4, new byte[1]));
            Duplicate.Fs.Root.Items.Add(new FsFile("file.txt", 0, 0, 0x1A4, new byte[1]));
            Assert.False(new AndosWriter().CheckFilesystem(Duplicate));
        }
    }
}
