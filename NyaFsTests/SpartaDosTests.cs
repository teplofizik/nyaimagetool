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
