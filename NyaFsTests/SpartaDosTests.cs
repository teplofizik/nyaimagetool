using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFsAncientFs;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;

namespace NyaFsTests
{
    public class SpartaDosTests
    {
        private static byte[] ReadFixture()
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory,
                "Fixtures", "spartados", "spartados-test.atr.gz");
            Assert.True(File.Exists(Path), "missing fixture " + Path);
            using var Stream = File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static byte[] BigExpected()
        {
            var Result = new byte[63 * 128];
            for (int N = 15; N <= 77; N++)
            {
                int Off = (N - 15) * 128;
                for (int I = 0; I < 128; I++)
                    Result[Off + I] = (byte)((N * 7 + I * 3 + 1) & 0xFF);
            }
            return Result;
        }

        private static int SectorOffset(int Sector) => 16 + (Sector - 1) * 128;

        [Fact]
        public void SpartaDos_ReadsFixture()
        {
            var Data = ReadFixture();
            Assert.True(SpartaDosReader.IsSpartaDos(Data));
            Assert.False(AtariDosReader.IsAtariDos(Data, "spartados-test.atr"));

            var Reader = new SpartaDosReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal(0x20, Reader.Version);
            Assert.Equal("TESTDISK", Reader.VolumeName);
            Assert.Equal(720, Reader.TotalSectors);
            Assert.Equal(641, Reader.FreeSectors);
            Assert.Equal(1, Reader.BitmapCount);
            Assert.Equal(4, Reader.BitmapFirst);
            Assert.Equal(5, Reader.RootMap);
            Assert.Equal(128, Reader.FileSystemSectorSize);
            Assert.False(Reader.IsFreeSector(79));
            Assert.True(Reader.IsFreeSector(80));
            Assert.True(Reader.IsFreeSector(720));
            Assert.False(Reader.IsFreeSector(0));
            Assert.False(Reader.IsFreeSector(721));
            Assert.True(Reader.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0u, U);
            Assert.Equal(0u, G);
            Assert.Equal(0x1EDu, M);
            Assert.Equal("spartados:5", Reader.GetDirectoryIdentity("/"));
            Assert.Equal("spartados:11", Reader.GetDirectoryIdentity("/SUB"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(4, Root.Length);
            var Hello = Root.Single(E => E.ShortName == "HELLO.TXT");
            Assert.Equal(FilesystemItemType.File, Hello.NodeType);
            Assert.Equal(0x1A4u, Hello.Mode);
            Assert.Equal(5u, Hello.Size);
            Assert.Equal(new DateTime(2026, 11, 24, 12, 34, 56), Hello.Modified);
            Assert.Equal("hello", Encoding.ASCII.GetString(Reader.Read("/HELLO.TXT")));
            Assert.Equal("hello", Encoding.ASCII.GetString(Reader.Read("HELLO.TXT")));

            // SPARSE.BIN: 128 bytes of 'A' then a 64-byte hole (sector 0).
            var SparseExpected = new byte[192];
            Array.Fill(SparseExpected, (byte)'A', 0, 128);
            Assert.Equal(SparseExpected, Reader.Read("/SPARSE.BIN"));

            // BIG.BIN spans two sector maps: 62 + 1 data sectors.
            Assert.Equal(BigExpected(), Reader.Read("/BIG.BIN"));
            Assert.Equal(8064u, Root.Single(E => E.ShortName == "BIG.BIN").Size);

            var Sub = Root.Single(E => E.ShortName == "SUB");
            Assert.Equal(FilesystemItemType.Directory, Sub.NodeType);
            Assert.Equal(0x1EDu, Sub.Mode);
            var SubEntries = Reader.ReadDir("/SUB");
            Assert.Single(SubEntries);
            var Inner = SubEntries[0];
            Assert.Equal("INNER.BIN", Inner.ShortName);
            Assert.Equal(FilesystemItemType.File, Inner.NodeType);
            Assert.Equal(0x124u, Inner.Mode); // locked -> read-only
            Assert.Equal(3u, Inner.Size);
            Assert.Equal(new DateTime(2026, 11, 24, 12, 38, 0), Inner.Modified);
            Assert.Equal("abc", Encoding.ASCII.GetString(Reader.Read("/SUB/INNER.BIN")));
            Assert.Null(Reader.Read("/SUB/OLD.BIN"));
            Assert.Empty(Reader.ReadDir("/missing"));
        }

        [Fact]
        public void SpartaDos_Plugin_ImportsTree()
        {
            var Data = ReadFixture();
            var Plugin = new SpartaDosFilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new NyaFs.ImageFormat.ImageData(Data, "spartados-test.atr")));
            Assert.False(Plugin.DetectFilesystem(new NyaFs.ImageFormat.ImageData(new byte[4096])));

            var Fs = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Data).ReadToFs(Fs);
            Assert.True(Fs.ReadComplete);
            Assert.Equal(4, Fs.Fs.Root.Items.Count);
            var Hello = (FFile)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "HELLO.TXT");
            Assert.Equal("hello", Encoding.ASCII.GetString(Hello.Content));
            var Sparse = (FFile)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "SPARSE.BIN");
            Assert.Equal(192, Sparse.Content.Length);
            var Big = (FFile)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "BIG.BIN");
            Assert.Equal(BigExpected(), Big.Content);
            var Sub = (FDir)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "SUB");
            Assert.Single(Sub.Items);
            var Inner = (FFile)Sub.Items[0];
            Assert.Equal("INNER.BIN", Inner.ShortFilename);
            Assert.Equal(0x124u, Inner.Mode);
            Assert.Equal("abc", Encoding.ASCII.GetString(Inner.Content));
        }

        [Fact]
        public void SpartaDos_DamagedFileChain_FailsReadAndMarksIncomplete()
        {
            var Data = ReadFixture();
            // Make BIG.BIN's first sector map point to itself -> loop.
            int MapOff = SectorOffset(78);
            Data[MapOff] = 78;
            Data[MapOff + 1] = 0;

            var Reader = new SpartaDosReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Null(Reader.Read("/BIG.BIN"));
            Assert.False(Reader.IsComplete);
            Assert.Equal("hello", Encoding.ASCII.GetString(Reader.Read("/HELLO.TXT")));
        }

        [Fact]
        public void SpartaDos_Writer_RoundTrip()
        {
            var Big = new byte[63 * 128];
            for (int I = 0; I < Big.Length; I++)
                Big[I] = (byte)((I * 13 + 7) & 0xFF);
            var Sparse = new byte[3 * 128];
            Array.Fill(Sparse, (byte)0x55, 0, 128);

            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Modified = new DateTime(2024, 5, 6, 7, 8, 9);
            var Hello = new FFile("HELLO.TXT", 1, 2, 0x1A4, Encoding.ASCII.GetBytes("hello sparta"));
            Hello.Modified = new DateTime(2024, 5, 6, 7, 8, 10);
            Fs.Fs.Root.Items.Add(Hello);
            Fs.Fs.Root.Items.Add(new FFile("BIG.BIN", 0, 0, 0x1A4, Big));
            var Sp = new FFile("SPARSE.BIN", 0, 0, 0x1A4, Sparse);
            Sp.FileRanges.Add(new FileRange(128, 256, FileRangeKind.Hole));
            Fs.Fs.Root.Items.Add(Sp);
            Fs.Fs.Root.Items.Add(new FFile("LOCKED.DAT", 0, 0, 0x124, new byte[] { 1, 2, 3 }));
            Fs.Fs.Root.Items.Add(new FFile("EMPTY.BIN", 0, 0, 0x1A4, Array.Empty<byte>()));
            var Sub = new FDir("SUB", 0, 0, 0x1ED);
            Sub.Items.Add(new FFile("NEST.TXT", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("nested")));
            Fs.Fs.Root.Items.Add(Sub);
            Fs.Fs.Root.Items.Add(new FDir("NOFILES", 0, 0, 0x1ED));

            var Writer = new SpartaDosWriter
            {
                SectorSize = 128,
                TotalSectors = 720,
                VolumeName = "WRITEVOL"
            };
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;
            Assert.True(SpartaDosReader.IsSpartaDos(Image));

            var Reader = new SpartaDosReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal("WRITEVOL", Reader.VolumeName);
            Assert.Equal(0x20, Reader.Version);
            Assert.Equal(720, Reader.TotalSectors);
            Assert.Equal(128, Reader.FileSystemSectorSize);
            Assert.Equal("hello sparta", Encoding.ASCII.GetString(Reader.Read("/HELLO.TXT")));
            Assert.Equal(Big, Reader.Read("/BIG.BIN"));
            Assert.Equal(Sparse, Reader.Read("/SPARSE.BIN"));
            Assert.Equal(new byte[] { 1, 2, 3 }, Reader.Read("/LOCKED.DAT"));
            Assert.Empty(Reader.Read("/EMPTY.BIN"));
            Assert.Equal("nested", Encoding.ASCII.GetString(Reader.Read("/SUB/NEST.TXT")));
            Assert.Empty(Reader.ReadDir("/NOFILES"));

            var Root = Reader.ReadDir("/");
            var HelloEntry = Root.Single(E => E.ShortName == "HELLO.TXT");
            Assert.Equal(0x1A4u, HelloEntry.Mode);
            Assert.Equal(new DateTime(2024, 5, 6, 7, 8, 10), HelloEntry.Modified);
            Assert.Equal(0x124u, Root.Single(E => E.ShortName == "LOCKED.DAT").Mode);
            var SparseEntry = Root.Single(E => E.ShortName == "SPARSE.BIN");
            Assert.Equal(new[] { new FileRange(128, 256, FileRangeKind.Hole) }, SparseEntry.FileRanges);
            Assert.Empty(Root.Single(E => E.ShortName == "HELLO.TXT").FileRanges);
        }

        [Fact]
        public void SpartaDos_Plugin_OptionsAndSparsePolicy()
        {
            var Data = new byte[3 * 128];
            Array.Fill(Data, (byte)0x11, 0, 128);
            Array.Fill(Data, (byte)0x33, 256, 128);
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("ZEROS.BIN", 0, 0, 0x1A4, Data));
            Fs.SetFilesystemOption("spartados", "name", "PLUGVOL");
            Fs.SetFilesystemOption("spartados", "sector-size", "128");
            Fs.SetFilesystemOption("spartados", "sectors", "720");
            Fs.SetFilesystemOption("spartados", "sparse-files", "true");
            var Plugin = new SpartaDosFilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));

            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;
            var Reader = new SpartaDosReader(Image);
            Assert.Equal("PLUGVOL", Reader.VolumeName);
            Assert.Equal(Data, Reader.Read("/ZEROS.BIN"));
            Assert.Equal(new[] { new FileRange(128, 128, FileRangeKind.Hole) },
                Reader.ReadDir("/").Single(E => E.ShortName == "ZEROS.BIN").FileRanges);

            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            var ImportedFile = (FFile)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "ZEROS.BIN");
            Assert.Equal(new[] { new FileRange(128, 128, FileRangeKind.Hole) }, ImportedFile.FileRanges);

            // false: ignore ranges and write dense sectors.
            Fs.SetFilesystemOption("spartados", "sparse-files", "false");
            var DenseWriter = Plugin.GetFilesystemWriter(Fs);
            DenseWriter.WriteFs(Fs);
            var DenseReader = new SpartaDosReader(DenseWriter.RawStream);
            Assert.Equal(Data, DenseReader.Read("/ZEROS.BIN"));
            Assert.Empty(DenseReader.ReadDir("/").Single(E => E.ShortName == "ZEROS.BIN").FileRanges);

            // 256-byte sectors and version $21 through plugin options.
            Fs.SetFilesystemOption("spartados", "sector-size", "256");
            Fs.SetFilesystemOption("spartados", "version", "21");
            Fs.SetFilesystemOption("spartados", "sparse-files", "auto");
            var WideWriter = Plugin.GetFilesystemWriter(Fs);
            WideWriter.WriteFs(Fs);
            byte[] WideImage = WideWriter.RawStream;
            // Standard ATR layout for 256-byte sectors: three packed 128-byte
            // boot sectors, then 256-byte sectors.
            Assert.Equal(16 + 3 * 128 + (720 - 3) * 256, WideImage.Length);
            uint WideParagraphs = (uint)((WideImage.Length - 16) / 16);
            Assert.Equal((byte)(WideParagraphs & 0xFF), WideImage[2]);
            Assert.Equal((byte)((WideParagraphs >> 8) & 0xFF), WideImage[3]);
            Assert.Equal((byte)((WideParagraphs >> 16) & 0xFF), WideImage[6]);
            Assert.Equal((byte)((WideParagraphs >> 24) & 0xFF), WideImage[7]);
            var WideReader = new SpartaDosReader(WideImage);
            Assert.True(WideReader.IsComplete);
            Assert.Equal(256, WideReader.FileSystemSectorSize);
            Assert.Equal(0x21, WideReader.Version);
            Assert.Equal(720, WideReader.TotalSectors);
            Assert.Equal(Data, WideReader.Read("/ZEROS.BIN"));

            // Invalid option/types.
            Assert.False(Plugin.TryApplyOption(Fs, "spartados.name", "TOOLONGNAME", out _));
            var Bad = new LinuxFilesystem();
            Bad.Fs.Root.Mode = 0x1ED;
            Bad.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.SymLink("LINK", 0, 0, 0x1FF, "target"));
            Assert.False(Plugin.CheckFilesystem(Bad));
            Bad = new LinuxFilesystem();
            Bad.Fs.Root.Mode = 0x1ED;
            Bad.Fs.Root.Items.Add(new FFile("a.txt", 0, 0, 0x1A4, new byte[] { 1 }));
            Bad.Fs.Root.Items.Add(new FFile("A.TXT", 0, 0, 0x1A4, new byte[] { 2 }));
            Assert.False(Plugin.CheckFilesystem(Bad));
        }

        [Fact]
        public void SpartaDos_ReadsFull256SlotLayout()
        {
            var Content = new byte[100 * 256];
            for (int I = 0; I < Content.Length; I++)
                Content[I] = (byte)((I * 17 + 5) & 0xFF);
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("DATA.BIN", 0, 0, 0x1A4, Content));
            var Writer = new SpartaDosWriter { SectorSize = 256, TotalSectors = 720, VolumeName = "FULL256" };
            Writer.WriteFs(Fs);
            var Packed = Writer.RawStream;
            Assert.Equal(16 + 3 * 128 + (720 - 3) * 256, Packed.Length);

            // Convert to an ATR where every sector occupies a full 256-byte slot.
            var Full = new byte[16 + 720 * 256];
            Array.Copy(Packed, 0, Full, 0, 16);
            uint Para = (uint)((Full.Length - 16) / 16);
            Full[2] = (byte)(Para & 0xFF);
            Full[3] = (byte)((Para >> 8) & 0xFF);
            Full[6] = (byte)((Para >> 16) & 0xFF);
            Full[7] = (byte)((Para >> 24) & 0xFF);
            for (int S = 1; S <= 720; S++)
            {
                int Src = (S <= 3) ? 16 + (S - 1) * 128 : 16 + 3 * 128 + (S - 4) * 256;
                int Dst = 16 + (S - 1) * 256;
                int Len = (S <= 3) ? 128 : 256;
                Array.Copy(Packed, Src, Full, Dst, Len);
            }

            Assert.True(SpartaDosReader.IsSpartaDos(Full, "full.atr"));
            var Reader = new SpartaDosReader(Full, "full.atr");
            Assert.True(Reader.IsComplete);
            Assert.Equal("FULL256", Reader.VolumeName);
            Assert.Equal(256, Reader.FileSystemSectorSize);
            Assert.Equal(720, Reader.TotalSectors);
            Assert.Equal(Content, Reader.Read("/DATA.BIN"));
        }

        [Fact]
        public void SpartaDos_Writer_RejectsTooSmallDisk()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("BIG.BIN", 0, 0, 0x1A4, new byte[200 * 128]));
            var Writer = new SpartaDosWriter { SectorSize = 128, TotalSectors = 32 };
            Assert.Throws<InvalidOperationException>(() => Writer.WriteFs(Fs));
        }

        [Fact]
        public void SpartaDos_RejectsNonSpartaOrBrokenBoot()
        {
            var Data = ReadFixture();
            Assert.False(SpartaDosReader.IsSpartaDos(new byte[4096]));

            var WrongVersion = (byte[])Data.Clone();
            WrongVersion[SectorOffset(1) + 0x20] = 0x00;
            Assert.False(SpartaDosReader.IsSpartaDos(WrongVersion));

            var WrongSize = (byte[])Data.Clone();
            WrongSize[SectorOffset(1) + 0x1F] = 0x00; // claims 256-byte sectors
            Assert.False(SpartaDosReader.IsSpartaDos(WrongSize));

            var BadRoot = (byte[])Data.Clone();
            BadRoot[SectorOffset(1) + 0x09] = 0;
            BadRoot[SectorOffset(1) + 0x0A] = 0;
            Assert.False(SpartaDosReader.IsSpartaDos(BadRoot));

            var BadBitmap = (byte[])Data.Clone();
            BadBitmap[SectorOffset(1) + 0x0F] = 0;
            Assert.False(SpartaDosReader.IsSpartaDos(BadBitmap));
        }
    }
}
