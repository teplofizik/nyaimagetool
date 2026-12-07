using System;
using System.IO;
using System.Linq;
using System.Text;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFsAncientFs;
using Xunit;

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
