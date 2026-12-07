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
    public class MicrodosTests
    {
        private static string FixturePath(string Name) =>
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "microdos", Name);

        private static byte[] Fixture(string Name) => File.ReadAllBytes(FixturePath(Name));

        [Fact]
        public void Parses_Real_Microdos_Family_Image()
        {
            var Reader = new MicrodosReader(Fixture("bk-mkdos-chekit.img"));

            Assert.True(Reader.IsComplete);
            Assert.Equal(819200, Reader.VolumeBytes);

            var Root = Reader.ReadDir("/");
            Assert.Equal(8, Root.Length);
            Assert.All(Root, E => Assert.Equal(FilesystemItemType.Directory, E.NodeType));

            var Prog = Reader.ReadDir("PROG");
            Assert.Equal(15, Prog.Length);
            Assert.Contains(Prog, E => E.Path == "PROG/RYNOK" && E.NodeType == FilesystemItemType.Directory);
            Assert.Contains(Prog, E => E.Path == "PROG/XEROX" && E.NodeType == FilesystemItemType.File);

            var Rynok = Reader.ReadDir("PROG/RYNOK");
            Assert.Equal(16, Rynok.Length);
            Assert.Contains(Rynok, E => E.Path == "PROG/RYNOK/PICK_OUT" && E.Size == 7396u);

            Assert.Equal(9712, Reader.Read("PROG/XEROX").Length);
            Assert.Equal(16384, Reader.Read("PROG/RYNOK/System.Sys").Length);
            Assert.Equal(7396, Reader.Read("PROG/RYNOK/PICK_OUT").Length);
            Assert.Equal(6930, Reader.Read("ALMIC/ЗАРПЛАТА").Length);
            Assert.Equal(7834, Reader.Read("ALMIC/ВАЛЮТА").Length);
            Assert.Equal(6, Reader.ReadDir("ALMIC").Length);
            Assert.Equal(11, Reader.ReadDir("TEXT").Length);
            Assert.Equal(252, Reader.Read("ALMIC/KURS1994.4").Length);

            Assert.Null(Reader.Read("PROG/missing"));
            Assert.Empty(Reader.ReadDir("missing"));
        }

        [Fact]
        public void Reads_Norton_Image_With_Full_Catalog_Count()
        {
            var Reader = new MicrodosReader(Fixture("norton-102.bkd"));

            Assert.True(Reader.IsComplete);
            Assert.Equal(727552, Reader.VolumeBytes);

            var Root = Reader.ReadDir("/");
            Assert.Equal(34, Root.Length);
            Assert.All(Root, E => Assert.Equal(FilesystemItemType.File, E.NodeType));

            Assert.Equal(3584, Reader.Read("NORTON1.02.SYS").Length);
            Assert.Equal(7644, Reader.Read("SQ-TEST").Length);
            Assert.Equal(1596, Reader.Read("HELP DISC").Length);
            Assert.Equal(15376, Reader.Read("LONG_KILLER++").Length);

            Assert.DoesNotContain(Root, E => E.Path == "DIRECT");
            Assert.DoesNotContain(Root, E => E.Path == "/KATALOG");
            Assert.Null(Reader.Read("DIRECT"));

            var Sys = Root.Single(E => E.Path == "NORTON1.02.SYS");
            Assert.Equal(0x124u, Sys.Mode);
        }

        [Fact]
        public void Parses_Synthetic_Edge_Cases()
        {
            var Data = BuildSyntheticImage();
            var Reader = new MicrodosReader(Data);

            Assert.True(Reader.IsComplete);
            Assert.Equal("Hello", Encoding.ASCII.GetString(Reader.Read("HELLO")));
            Assert.Null(Reader.Read("GONE"));

            var Ro = Reader.ReadDir("/").Single(E => E.Path == "RO");
            Assert.Equal(0x124u, Ro.Mode);
            Assert.Equal("abc", Encoding.ASCII.GetString(Reader.Read("RO")));

            var Root = Reader.ReadDir("/");
            Assert.Equal(3, Root.Length);
            Assert.Contains(Root, E => E.Path == "SUB" && E.NodeType == FilesystemItemType.Directory);

            var DataFile = Reader.Read("SUB/DATA");
            Assert.NotNull(DataFile);
            Assert.Equal(512, DataFile.Length);
            Assert.Equal((byte)0, DataFile[0]);
            Assert.Equal((byte)255, DataFile[511]);

            Assert.Empty(Reader.ReadDir("missing"));
        }

        [Fact]
        public void Rejects_Non_Microdos_Images()
        {
            Assert.False(MicrodosReader.IsMicrodos(null));
            Assert.False(MicrodosReader.IsMicrodos(new byte[819200]));
            Assert.False(MicrodosReader.IsMicrodos(new byte[100]));

            var Data = Fixture("bk-mkdos-chekit.img");
            var Broken = (byte[])Data.Clone();
            Broken[0x100] = 0;
            Broken[0x101] = 0;
            Assert.False(MicrodosReader.IsMicrodos(Broken));

            var Nord = (byte[])Data.Clone();
            Encoding.ASCII.GetBytes("NORD ").CopyTo(Nord, 4);
            Assert.False(MicrodosReader.IsMicrodos(Nord));

            var AoDos = (byte[])Data.Clone();
            AoDos[4] = 0x1A;
            AoDos[6] = 0x00;
            AoDos[7] = 0x02;
            Assert.False(MicrodosReader.IsMicrodos(AoDos));
        }

        [Fact]
        public void Plugin_Detects_Fixture()
        {
            var Plugin = new MicrodosFilesystemPlugin();
            var Data = Fixture("bk-mkdos-chekit.img");

            Assert.True(Plugin.DetectFilesystem(new ImageData(Data, "disk.img")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[819200], "bad.img")));
            Assert.NotNull(Plugin.GetFilesystemReader(Data));
        }

        [Fact]
        public void Reads_Real_Corpus_Images_When_Present()
        {
            var Images = Environment.GetEnvironmentVariable("NYAIMAGETOOL_IMAGES");
            if (string.IsNullOrEmpty(Images))
                return;

            var Chekit = Path.Combine(Images, "public", "ancient", "bk-mkdos-chekit.img");
            if (File.Exists(Chekit))
            {
                var Reader = new MicrodosReader(File.ReadAllBytes(Chekit));
                Assert.True(Reader.IsComplete);
                Assert.Equal(8, Reader.ReadDir("/").Length);
                Assert.Equal(6930, Reader.Read("ALMIC/ЗАРПЛАТА").Length);
            }

            var Norton = Path.Combine(Images, "public", "ancient", "bk-norton-102.bkd");
            if (File.Exists(Norton))
            {
                var Reader = new MicrodosReader(File.ReadAllBytes(Norton));
                Assert.True(Reader.IsComplete);
                Assert.Equal(34, Reader.ReadDir("/").Length);
                Assert.Equal(3584, Reader.Read("NORTON1.02.SYS").Length);
            }
        }

        private static byte[] BuildSyntheticImage()
        {
            var Data = new byte[819200];
            WriteU16(Data, 0x100, 0xA72E);
            WriteU16(Data, 0x136, 1600);
            WriteU16(Data, 0x18, 6);

            // HELLO
            WriteRecord(Data, 0, 0, 0, "HELLO", 20, 1, 5);
            // SUB directory marker (number 1, parent root)
            WriteDirectory(Data, 1, 1, 0, "SUB");
            // DATA in SUB
            WriteRecord(Data, 2, 0, 1, "DATA", 21, 1, 512);
            // GONE (deleted)
            WriteRecord(Data, 3, 0xFF, 0xFF, "GONE", 22, 1, 4);
            // RO (protected)
            WriteRecord(Data, 4, 1, 0, "RO", 23, 1, 3);
            // Tail record: no name, first free block 30, 100 free blocks.
            WriteU16(Data, 0x140 + 5 * 24 + 16, 30);
            WriteU16(Data, 0x140 + 5 * 24 + 18, 100);

            Encoding.ASCII.GetBytes("Hello").CopyTo(Data, 20 * 512);
            for (var I = 0; I < 512; I++)
                Data[21 * 512 + I] = (byte)I;
            Encoding.ASCII.GetBytes("gone").CopyTo(Data, 22 * 512);
            Encoding.ASCII.GetBytes("abc").CopyTo(Data, 23 * 512);

            return Data;
        }

        private static void WriteDirectory(byte[] Data, int Index, int Number, int Parent, string Name)
        {
            int Off = 0x140 + Index * 24;
            Data[Off] = (byte)Number;
            Data[Off + 1] = (byte)Parent;
            Data[Off + 2] = 0x7F;
            Encoding.ASCII.GetBytes(Name).CopyTo(Data, Off + 3);
        }

        private static void WriteRecord(byte[] Data, int Index, int Status, int Parent,
            string Name, int Start, int Blocks, int Length)
        {
            int Off = 0x140 + Index * 24;
            Data[Off] = (byte)Status;
            Data[Off + 1] = (byte)Parent;
            Encoding.ASCII.GetBytes(Name).CopyTo(Data, Off + 2);
            WriteU16(Data, Off + 16, Start);
            WriteU16(Data, Off + 18, Blocks);
            WriteU16(Data, Off + 22, Length);
        }

        private static void WriteU16(byte[] Data, int Offset, int Value)
        {
            Data[Offset] = (byte)(Value & 0xFF);
            Data[Offset + 1] = (byte)((Value >> 8) & 0xFF);
        }
    }
}
