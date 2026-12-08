using System;
using System.IO;
using System.Linq;
using System.Text;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFsAncientFs;
using Xunit;
using FsDir = NyaFs.Filesystem.Universal.Items.Dir;
using FsFile = NyaFs.Filesystem.Universal.Items.File;

namespace NyaFsTests
{
    public class NordTests
    {
        private static string FixturePath(string Name) =>
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "nord", Name);

        private static byte[] Fixture(string Name) => File.ReadAllBytes(FixturePath(Name));

        [Fact]
        public void Parses_Nord_35_Image()
        {
            var Reader = new NordReader(Fixture("nord-1.bkd"));

            Assert.True(Reader.IsComplete);
            Assert.Equal(819200, Reader.VolumeBytes);

            var Root = Reader.ReadDir("/");
            Assert.Equal(12, Root.Length);
            Assert.Equal(8, Root.Count(E => E.NodeType == FilesystemItemType.Directory));
            Assert.Equal(4, Root.Count(E => E.NodeType == FilesystemItemType.File));
            Assert.Contains(Root, E => E.Path == "DRIVERS" && E.NodeType == FilesystemItemType.Directory);
            Assert.Contains(Root, E => E.Path == "1.BAT" && E.Size == 300u);

            var Drivers = Reader.ReadDir("DRIVERS");
            Assert.Equal(6, Drivers.Length);
            Assert.Contains(Drivers, E => E.Path == "DRIVERS/DRIVERS.DOC" && E.NodeType == FilesystemItemType.Directory);
            Assert.Contains(Drivers, E => E.Path == "DRIVERS/SDVIG-12.COM" && E.Size == 40u);

            Assert.Equal(300, Reader.Read("1.BAT").Length);
            Assert.Equal(1138, Reader.Read("MENU.BAT").Length);
            Assert.Equal(40, Reader.Read("DRIVERS/SDVIG-12.COM").Length);
            Assert.Equal(66, Reader.Read("DRIVERS/PROT-ALL").Length);

            var ReadOnly = Root.Single(E => E.Path == "NORD-10-11v3.5");
            Assert.Equal(1024u, ReadOnly.Size);
            Assert.Equal(0x124u, ReadOnly.Mode);

            Assert.Equal(5, Reader.ReadDir("PASCAL").Length);
            Assert.Contains(Reader.ReadDir("PASCAL"), E => E.Path == "PASCAL/SAMPLES");
            Assert.Equal(13, Reader.ReadDir("PASCAL/PASCAL.DOC").Length);

            var Base = Reader.ReadDir("БК-11(М)+BASE/BASE");
            Assert.Equal(10, Base.Length);
            Assert.Contains(Base, E => E.Path == "БК-11(М)+BASE/BASE/ДИСК_СТРУК.F_");
            Assert.Contains(Base, E => E.Path == "БК-11(М)+BASE/BASE/ДИСК_БАЗ.N_");

            const string StructureDisk = "БК-11(М)+BASE/BASE/ДИСК_СТРУК.F_";
            var StructureFiles = Reader.ReadDir(StructureDisk);
            Assert.Equal(8, StructureFiles.Length);
            var Help = StructureFiles.Single(E => E.Path.Contains("HELP"));
            Assert.Equal(16384u, Help.Size);
            Assert.Equal(16384, Reader.Read(Help.Path).Length);
            var NewMax = StructureFiles.Single(E => E.Path.Contains("NEWMAX"));
            Assert.Equal(469, Reader.Read(NewMax.Path).Length);

            Assert.Null(Reader.Read("missing"));
            Assert.Empty(Reader.ReadDir("missing"));
        }

        [Fact]
        public void Parses_Nord_211_Image()
        {
            var Reader = new NordReader(Fixture("nord-bk10-v211.bkd"));

            Assert.True(Reader.IsComplete);
            Assert.Equal(829440, Reader.VolumeBytes);

            var Root = Reader.ReadDir("/");
            Assert.Equal(10, Root.Length);
            Assert.Equal(4, Root.Count(E => E.NodeType == FilesystemItemType.Directory));
            Assert.Equal(6, Root.Count(E => E.NodeType == FilesystemItemType.File));

            Assert.Equal(3042, Reader.Read("AUTOEXEC.BAT").Length);
            Assert.Equal(1306, Reader.Read("USER10.BAT").Length);
            Assert.Equal(72, Reader.Read("README10.BAT").Length);
            Assert.Equal(23830, Reader.Read("HELP_NORDv2.11").Length);
            Assert.Equal(17408, Reader.Read("NORD2.12copy10").Length);

            var ReadOnly = Root.Single(E => E.Path == "NORD_БK10v2.11");
            Assert.Equal(512u, ReadOnly.Size);
            Assert.Equal(0x124u, ReadOnly.Mode);

            Assert.Equal(11, Reader.ReadDir(".com.bat").Length);
            Assert.Equal(3, Reader.ReadDir("documents").Length);
            Assert.Contains(Reader.ReadDir("documents"), E => E.Path == "documents/sysdoc");
            Assert.Contains(Reader.ReadDir("documents"), E => E.Path == "documents/focaldoc");
            Assert.Equal(6, Reader.ReadDir("documents/sysdoc").Length);
        }

        private static int Le16(byte[] Data, int Offset) =>
            Data[Offset] | (Data[Offset + 1] << 8);

        private static int RecordOffset(byte[] Image, string Name)
        {
            for (int I = 0; I < 157; I++)
            {
                int Offset = 0x140 + I * 24;
                if ((Image[Offset] == 0) && (Image[Offset + 2] == 0))
                    break;

                bool Directory = Image[Offset + 2] == 0x7F;
                int Start = Offset + 2 + (Directory ? 1 : 0);
                int Length = 14 - (Directory ? 1 : 0);
                string Text = Encoding.ASCII.GetString(Image, Start, Length);
                Text = Text.Split('\0')[0].TrimEnd(' ');
                if (Text == Name)
                    return Offset;
            }
            return -1;
        }

        private static string EndMarker(byte[] Image)
        {
            for (int I = 0; I < 157; I++)
            {
                int Offset = 0x140 + I * 24;
                if ((Image[Offset] == 0) && (Image[Offset + 2] == 0))
                    return "0";
                if ((Image[Offset] == 0xFF) && (Image[Offset + 1] == 0xFF) &&
                    (Image[Offset + 2] == (byte)'-') && (Image[Offset + 3] == (byte)'?'))
                    return "2";
                if ((Image[Offset] == 0xFF) &&
                    (Le16(Image, Offset + 18) == 0xFFFF) &&
                    (Le16(Image, Offset + 20) == 0xFFFF) &&
                    (Le16(Image, Offset + 22) == 0xFFFF))
                    return "35";
            }
            return "";
        }

        private static void ImportTree(NordReader Reader, FsDir Target, string Path)
        {
            foreach (var Entry in Reader.ReadDir(Path))
            {
                if (Entry.NodeType == FilesystemItemType.Directory)
                {
                    var Child = new FsDir(Entry.ShortName, Entry.User, Entry.Group, Entry.Mode);
                    Target.Items.Add(Child);
                    ImportTree(Reader, Child, Entry.Path);
                }
                else
                {
                    Target.Items.Add(new FsFile(Entry.ShortName, Entry.User, Entry.Group,
                        Entry.Mode, Reader.Read(Entry.Path)));
                }
            }
        }

        [Fact]
        public void Writer_RoundTrip()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("HELLO", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("Hello NORD!")));
            Fs.Fs.Root.Items.Add(new FsFile("DATA", 0, 0, 0x1A4,
                Enumerable.Range(0, 3000).Select(I => (byte)((I * 7 + 3) & 0xFF)).ToArray()));
            Fs.Fs.Root.Items.Add(new FsFile("BIG", 0, 0, 0x1A4,
                Enumerable.Range(0, 70000).Select(I => (byte)((I * 13) & 0xFF)).ToArray()));
            Fs.Fs.Root.Items.Add(new FsFile("EMPTY", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FsFile("RO", 0, 0, 0x124, new byte[] { 1, 2, 3 }));

            var Logical = new FsDir("ДИСК_СТРУК.F_", 0, 0, 0x1ED);
            Logical.Items.Add(new FsFile("NESTED", 0, 0, 0x1A4,
                Enumerable.Range(0, 100).Select(I => (byte)(I * 3)).ToArray()));
            Fs.Fs.Root.Items.Add(Logical);
            Fs.FsSize = 819200;
            Fs.SetFilesystemOption("nord", "label", "NORD v3.5");

            var Writer = new NordWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal(819200, Image.Length);
            Assert.Equal(0xA72E, Le16(Image, 0x100));
            Assert.Equal(3, Le16(Image, 0x24));
            Assert.Equal(1600, Le16(Image, 0x136));
            Assert.Equal(20, Le16(Image, 0x138));
            Assert.Equal(7, Le16(Image, 0x18));
            Assert.Equal(166, Le16(Image, 0x1A));
            Assert.Equal("NORD v3.5", Encoding.ASCII.GetString(Image, 4, 9));
            Assert.Equal(Image[0..5120], Image[5120..10240]);
            Assert.Equal("35", EndMarker(Image));

            int Big = RecordOffset(Image, "BIG");
            Assert.Equal(137, Le16(Image, Big + 18));
            Assert.Equal(70000 & 0xFFFF, Le16(Image, Big + 22));

            int Ro = RecordOffset(Image, "RO");
            Assert.Equal(4, Image[Ro + 0]);

            bool SawColon = false;
            for (int I = 0; I < 157; I++)
            {
                int Offset = 0x140 + I * 24;
                if (Image[Offset + 2] == 0x7F)
                {
                    SawColon = Image[Offset + 3 + (14 - 1) - 1] == (byte)':';
                    break;
                }
            }
            Assert.True(SawColon);

            var Reader = new NordReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(6, Reader.ReadDir("/").Length);
            Assert.Equal("Hello NORD!", Encoding.ASCII.GetString(Reader.Read("HELLO")));
            Assert.Equal(70000, Reader.Read("BIG").Length);
            Assert.Equal(100, Reader.Read("ДИСК_СТРУК.F_/NESTED").Length);
            Assert.Equal(0, Reader.Read("EMPTY").Length);
            Assert.Equal(0x124u, Reader.ReadDir("/").First(E => E.Path == "RO").Mode);
        }

        [Fact]
        public void Writer_RebuildsNord35Fixture()
        {
            var Reader = new NordReader(Fixture("nord-1.bkd"));
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.FsSize = 819200;
            ImportTree(Reader, Fs.Fs.Root, "/");
            Fs.SetFilesystemOption("nord", "label", "NORD v3.5");

            var Writer = new NordWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal(144, Le16(Image, 0x18));
            Assert.Equal(1600, Le16(Image, 0x136));
            Assert.Equal(1522, Le16(Image, 0x1A));
            Assert.Equal("35", EndMarker(Image));

            var Rebuilt = new NordReader(Image);
            Assert.Equal(12, Rebuilt.ReadDir("/").Length);
            Assert.Equal(8, Rebuilt.ReadDir("/").Count(E => E.NodeType == FilesystemItemType.Directory));
            Assert.Equal(300, Rebuilt.Read("1.BAT").Length);
            Assert.Equal(1138, Rebuilt.Read("MENU.BAT").Length);
            Assert.Equal(0x124u, Rebuilt.ReadDir("/").First(E => E.Path == "NORD-10-11v3.5").Mode);
            Assert.Equal(Reader.Read("DRIVERS/SDVIG-12.COM"), Rebuilt.Read("DRIVERS/SDVIG-12.COM"));
        }

        [Fact]
        public void Writer_RebuildsNord211Fixture()
        {
            var Reader = new NordReader(Fixture("nord-bk10-v211.bkd"));
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.FsSize = 829440;
            ImportTree(Reader, Fs.Fs.Root, "/");
            Fs.SetFilesystemOption("nord", "label", "NORD v2.11");

            var Writer = new NordWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal(829440, Image.Length);
            Assert.Equal(1600, Le16(Image, 0x136));
            Assert.Equal(86, Le16(Image, 0x18));
            Assert.Equal(905, Le16(Image, 0x1A));
            Assert.Equal("2", EndMarker(Image));

            var Rebuilt = new NordReader(Image);
            Assert.Equal(10, Rebuilt.ReadDir("/").Length);
            Assert.Equal(3042, Rebuilt.Read("AUTOEXEC.BAT").Length);
            Assert.Equal(23830, Rebuilt.Read("HELP_NORDv2.11").Length);
            Assert.Equal(Reader.Read("NORD2.12copy10"), Rebuilt.Read("NORD2.12copy10"));
        }

        [Fact]
        public void Writer_RecordLimits()
        {
            var Full = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            for (int I = 0; I < 157; I++)
                Full.Fs.Root.Items.Add(new FsFile("F" + I.ToString("D3"), 0, 0, 0x1A4,
                    new[] { (byte)I }));
            Full.FsSize = 819200;
            var Writer = new NordWriter();
            Assert.True(Writer.CheckFilesystem(Full));
            Writer.WriteFs(Full);
            Assert.Equal(157, new NordReader(Writer.RawStream).ReadDir("/").Length);

            var Over = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            for (int I = 0; I < 158; I++)
                Over.Fs.Root.Items.Add(new FsFile("F" + I.ToString("D3"), 0, 0, 0x1A4,
                    new[] { (byte)I }));
            Assert.False(Writer.CheckFilesystem(Over));

            var Dirs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            for (int I = 0; I < 127; I++)
                Dirs.Fs.Root.Items.Add(new FsDir("D" + I.ToString("D3"), 0, 0, 0x1ED));
            Assert.True(Writer.CheckFilesystem(Dirs));
            Writer.WriteFs(Dirs);
            Assert.Equal(127, new NordReader(Writer.RawStream).ReadDir("/").Length);

            var TooManyDirs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            for (int I = 0; I < 128; I++)
                TooManyDirs.Fs.Root.Items.Add(new FsDir("D" + I.ToString("D3"), 0, 0, 0x1ED));
            Assert.False(Writer.CheckFilesystem(TooManyDirs));
        }

        [Fact]
        public void Writer_EmptyVolume()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.FsSize = 819200;
            Fs.SetFilesystemOption("nord", "label", "NORD v3.5");

            var Writer = new NordWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            Assert.Equal(0, Le16(Writer.RawStream, 0x18));
            Assert.Equal(20, Le16(Writer.RawStream, 0x1A));
            Assert.Equal("35", EndMarker(Writer.RawStream));
            Assert.Empty(new NordReader(Writer.RawStream).ReadDir("/"));
        }

        [Fact]
        public void Writer_RejectsBadLabelAndInvalidNames()
        {
            var Label = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Label.Fs.Root.Items.Add(new FsFile("FILE", 0, 0, 0x1A4, new byte[1]));
            Label.FsSize = 819200;
            Label.SetFilesystemOption("nord", "label", "NYAFS");
            Assert.Throws<InvalidOperationException>(() => new NordWriter().WriteFs(Label));

            var Long = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Long.Fs.Root.Items.Add(new FsFile("123456789012345", 0, 0, 0x1A4, new byte[1]));
            Assert.False(new NordWriter().CheckFilesystem(Long));

            var Duplicate = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Duplicate.Fs.Root.Items.Add(new FsFile("FILE", 0, 0, 0x1A4, new byte[1]));
            Duplicate.Fs.Root.Items.Add(new FsFile("FILE", 0, 0, 0x1A4, new byte[1]));
            Assert.False(new NordWriter().CheckFilesystem(Duplicate));
        }

        [Fact]
        public void Rejects_Non_Nord_Images()
        {
            Assert.False(NordReader.IsNord(null));
            Assert.False(NordReader.IsNord(new byte[819200]));
            Assert.False(NordReader.IsNord(new byte[100]));

            var Data = Fixture("nord-1.bkd");
            var Broken = (byte[])Data.Clone();
            Broken[0x100] = 0;
            Broken[0x101] = 0;
            Assert.False(NordReader.IsNord(Broken));

            var NoLabel = (byte[])Data.Clone();
            Encoding.ASCII.GetBytes("XXXX ").CopyTo(NoLabel, 4);
            Assert.False(NordReader.IsNord(NoLabel));
            Assert.True(MicrodosReader.IsMicrodos(NoLabel));
        }

        [Fact]
        public void Plugin_Detects_Fixture()
        {
            var Plugin = new NordFilesystemPlugin();
            var Data = Fixture("nord-1.bkd");

            Assert.True(Plugin.DetectFilesystem(new ImageData(Data, "disk.bkd")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[819200], "bad.bkd")));
            Assert.NotNull(Plugin.GetFilesystemReader(Data));

            Assert.False(new MicrodosFilesystemPlugin().DetectFilesystem(new ImageData(Data, "disk.bkd")));
        }

        [Fact]
        public void Reads_Real_Corpus_Images_When_Present()
        {
            var Images = Environment.GetEnvironmentVariable("NYAIMAGETOOL_IMAGES");
            if (string.IsNullOrEmpty(Images))
                return;

            var Nord35 = Path.Combine(Images, "public", "ancient", "nord-1.bkd");
            if (File.Exists(Nord35))
            {
                var Reader = new NordReader(File.ReadAllBytes(Nord35));
                Assert.True(Reader.IsComplete);
                Assert.Equal(12, Reader.ReadDir("/").Length);
                Assert.Equal(300, Reader.Read("1.BAT").Length);
            }

            var Nord211 = Path.Combine(Images, "public", "ancient", "nord-bk10-v211.bkd");
            if (File.Exists(Nord211))
            {
                var Reader = new NordReader(File.ReadAllBytes(Nord211));
                Assert.True(Reader.IsComplete);
                Assert.Equal(10, Reader.ReadDir("/").Length);
                Assert.Equal(3042, Reader.Read("AUTOEXEC.BAT").Length);
            }
        }
    }
}
