using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAncientFs;
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;
using FsFile = NyaFs.Filesystem.Universal.Items.File;

namespace NyaFsTests
{
    public class CbmDosTests
    {
        private static string Sample(string Name)
        {
            var Root = Environment.GetEnvironmentVariable("NYAIMAGETOOL_D64_IMAGES");
            if (string.IsNullOrEmpty(Root)) Root = TestCorpus.Sample("d64_samples");
            var Path = System.IO.Path.Combine(Root, Name);
            return File.Exists(Path) ? Path : null;
        }

        [Fact]
        public void CbmDos_ReadD64()
        {
            var Path = Sample("cool.d64");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            Assert.True(CbmDosReader.IsCbmDos(Data, "cool.d64"));

            var Reader = new CbmDosReader(Data);
            var Root = Reader.ReadDir("/");
            Assert.Contains(Root, E => E.ShortName == "WORM");
            Assert.Contains(Root, E => E.ShortName == "MENU");
            Assert.Equal(6096, Reader.Read("/WORM").Length);
            Assert.Equal("6a6232f31c75f781d25fdf9349f65eddff3460e9fe7e034c869b73d8c32bdf8f",
                Convert.ToHexString(SHA256.HashData(Reader.Read("/WORM"))).ToLowerInvariant());
            Assert.Equal(new byte[] { 0x01, 0x08 }, Reader.Read("/WORM")[0..2]);
        }

        [Fact]
        public void CbmDos_C128Disk()
        {
            var Path = Sample("c128.d64");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Reader = new CbmDosReader(Data);
            var Root = Reader.ReadDir("/");
            Assert.NotEmpty(Root);
            Assert.Contains(Root, E => E.ShortName.EndsWith(".BBS"));
        }

        [Fact]
        public void CbmDos_Loads_Via_Pipeline()
        {
            var Source = Sample("cool.d64");
            if (Source == null)
                return;

            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs_cbm_sample.d64");
            File.Copy(Source, Path, true);
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new CbmDosFilesystemPlugin());

                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Path + "\"" }));

                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("cbm", Fs.FilesystemFormat);
                Assert.NotNull(Fs.GetElement("WORM"));
                Assert.Equal(6096, Fs.GetElement("WORM").Size);
            }
            finally
            {
                File.Delete(Path);
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
            }
        }
        private static byte[] Fixture(string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "cbm", Name);
            return File.Exists(Path) ? File.ReadAllBytes(Path) : null;
        }

        private static byte[] TrimZeros(byte[] Data)
        {
            int End = Data.Length;
            while ((End > 0) && (Data[End - 1] == 0))
                End--;
            var Result = new byte[End];
            Array.Copy(Data, Result, End);
            return Result;
        }

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 7) & 0xFF)).ToArray();

        [Theory]
        [InlineData("d64-test.d64")]
        [InlineData("d71-test.d71")]
        [InlineData("d81-test.d81")]
        public void CbmDos_ReadsImageVariants(string Name)
        {
            var Data = Fixture(Name);
            if (Data == null)
                return;

            Assert.True(CbmDosReader.IsCbmDos(Data, Name));
            var Reader = new CbmDosReader(Data, Name);
            var Root = Reader.ReadDir("/");

            Assert.Equal(3, Root.Length);
            Assert.Contains(Root, E => E.ShortName == "HELLO");
            Assert.Contains(Root, E => E.ShortName == "DATA");
            Assert.Contains(Root, E => E.ShortName == "NOTES");

            var DataEntry = Root.First(E => E.ShortName == "DATA");
            Assert.Equal(0x124u, DataEntry.Mode); // write-protected
            Assert.Equal(1016u, DataEntry.Size);  // 4 blocks x 254 data bytes

            var Hello = Reader.Read("/HELLO");
            Assert.Equal(254u, (uint)Hello.Length);
            Assert.StartsWith("HELLO FROM CBM", Encoding.ASCII.GetString(Hello));
            Assert.Equal(Pattern(1000), TrimZeros(Reader.Read("/DATA")));
        }

        [Fact]
        public void CbmDos_Loads_D81_Via_Pipeline()
        {
            var Source = Fixture("d81-test.d81");
            if (Source == null)
                return;

            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs_cbm_d81.d81");
            File.WriteAllBytes(Path, Source);
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new CbmDosFilesystemPlugin());

                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Path + "\"" }));

                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("cbm", Fs.FilesystemFormat);
                Assert.NotNull(Fs.GetElement("DATA"));
                Assert.Equal(1016, Fs.GetElement("DATA").Size);
            }
            finally
            {
                File.Delete(Path);
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
            }
        }

        [Fact]
        public void CbmDos_WriterRoundTrip()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("HELLO", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("HELLO FROM CBM WRITER\nSECOND LINE\n")));
            Fs.Fs.Root.Items.Add(new FsFile("DATA", 0, 0, 0x124, Pattern(1000)));
            Fs.Fs.Root.Items.Add(new FsFile("EMPTY", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.SetFilesystemOption("cbm", "name", "NYAFS TEST");
            Fs.SetFilesystemOption("cbm", "id", "42");

            var Writer = new CbmDosWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal(174848, Image.Length);
            Assert.Equal(18, Image[(17 * 21) * 256]);
            Assert.Equal(1, Image[(17 * 21) * 256 + 1]);
            Assert.Equal(0x41, Image[(17 * 21) * 256 + 2]);
            Assert.Equal(0x00, Image[(17 * 21) * 256 + 3]);
            int NameOffset = (17 * 21) * 256 + 0x90;
            Assert.Equal(new byte[] { 0xCE, 0xD9, 0xC1, 0xC6, 0xD3, 0x20,
                0xD4, 0xC5, 0xD3, 0xD4 }, Image[NameOffset..(NameOffset + 10)]);

            var Reader = new CbmDosReader(Image, "written.d64");
            var Root = Reader.ReadDir("/");
            Assert.Equal(3, Root.Length);
            Assert.Equal("HELLO FROM CBM WRITER\nSECOND LINE\n",
                Encoding.ASCII.GetString(TrimZeros(Reader.Read("/HELLO"))));
            Assert.Equal(Pattern(1000), TrimZeros(Reader.Read("/DATA")));
            Assert.Equal(0, Reader.Read("/EMPTY").Length);
            Assert.Equal(0x124u, Root.First(E => E.ShortName == "DATA").Mode);
            Assert.Equal(254u, Root.First(E => E.ShortName == "HELLO").Size);
            Assert.Equal(1016u, Root.First(E => E.ShortName == "DATA").Size);

            // Directory block counts (entry offsets 28/29) must match the chains.
            int Directory = (17 * 21 + 1) * 256;
            Assert.Equal(1, Image[Directory + 2 + 28]);
            Assert.Equal(4, Image[Directory + 2 + 32 + 28]);
            Assert.Equal(0, Image[Directory + 2 + 64 + 28]);

            CheckBam(Image, D64SectorCounts());
        }

        [Theory]
        [InlineData("d71", 349696)]
        [InlineData("d81", 819200)]
        public void CbmDos_WriterGeometries(string Geometry, int Size)
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("ONE", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("first")));
            Fs.Fs.Root.Items.Add(new FsFile("TWO", 0, 0, 0x1A4, Pattern(600)));
            Fs.FsSize = Size;
            Fs.SetFilesystemOption("cbm", "geometry", Geometry);

            var Writer = new CbmDosWriter();
            Writer.WriteFs(Fs);
            Assert.Equal(Size, Writer.RawStream.Length);

            var Reader = new CbmDosReader(Writer.RawStream, "written." + Geometry);
            var Root = Reader.ReadDir("/");
            Assert.Equal(2, Root.Length);
            Assert.Equal("first", Encoding.ASCII.GetString(TrimZeros(Reader.Read("/ONE"))));
            Assert.Equal(Pattern(600), TrimZeros(Reader.Read("/TWO")));

            if (Geometry == "d71")
            {
                var Bam = (17 * 21) * 256;
                Assert.Equal(0x80, Writer.RawStream[Bam + 3]);
                CheckBam(Writer.RawStream, D71SectorCounts());
            }
            else
            {
                Assert.Equal(40, Writer.RawStream[(39 * 40) * 256]);
                Assert.Equal(0x44, Writer.RawStream[(39 * 40) * 256 + 2]);
                Assert.Equal(0xBB, Writer.RawStream[(39 * 40 + 1) * 256 + 3]);
                CheckBam(Writer.RawStream, Enumerable.Repeat(40, 80).ToArray());
            }
        }

        [Theory]
        [InlineData("d64-test.d64")]
        [InlineData("d71-test.d71")]
        [InlineData("d81-test.d81")]
        public void CbmDos_WriterRebuildsFixture(string Name)
        {
            var Source = Fixture(Name);
            if (Source == null)
                return;

            var Reader = new CbmDosReader(Source, Name);
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.FsSize = Source.Length;
            foreach (var Entry in Reader.ReadDir("/"))
            {
                Fs.Fs.Root.Items.Add(new FsFile(Entry.ShortName, 0, 0, Entry.Mode,
                    Reader.Read("/" + Entry.ShortName)));
            }

            var Writer = new CbmDosWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            var Rebuilt = new CbmDosReader(Writer.RawStream, Name);
            var Root = Rebuilt.ReadDir("/");
            Assert.Equal(3, Root.Length);
            Assert.StartsWith("HELLO FROM CBM", Encoding.ASCII.GetString(
                Rebuilt.Read("/HELLO")));
            Assert.Equal(Pattern(1000), TrimZeros(Rebuilt.Read("/DATA")));
            Assert.Equal(0x124u, Root.First(E => E.ShortName == "DATA").Mode);
            Assert.Equal(1016u, Root.First(E => E.ShortName == "DATA").Size);
        }

        private static int[] D64SectorCounts() =>
            Enumerable.Repeat(21, 17).Concat(Enumerable.Repeat(19, 7))
                .Concat(Enumerable.Repeat(18, 6)).Concat(Enumerable.Repeat(17, 5))
                .ToArray();

        private static int[] D71SectorCounts() =>
            D64SectorCounts().Concat(D64SectorCounts()).ToArray();

        private static void CheckBam(byte[] Image, int[] SectorsPerTrack)
        {
            bool D81 = Image.Length == 819200;
            bool D71 = Image.Length == 349696;
            int Bam = D81 ? (40 * 40 + 1) * 256 : (17 * 21) * 256;

            for (int Track = 1; Track <= SectorsPerTrack.Length; Track++)
            {
                int Sectors = SectorsPerTrack[Track - 1];
                int Entry;
                if (D81)
                {
                    int Block = (Track <= 40) ? 1 : 2;
                    Entry = (40 * 40 + Block) * 256 + 10 +
                        ((Track <= 40) ? Track : Track - 40) * 6;
                }
                else if (D71 && (Track > 35))
                {
                    Entry = (683 + 357) * 256 + (Track - 36) * 3;
                }
                else
                {
                    Entry = Bam + Track * 4;
                }

                int Free = 0;
                int Bitmap = (D71 && (Track > 35)) ? Entry : Entry + 1;
                for (int Sector = 0; Sector < Sectors; Sector++)
                    if (((Image[Bitmap + Sector / 8] >> (Sector % 8)) & 1) != 0)
                        Free++;

                int FreeCount = D81 ? Image[Entry]
                    : (D71 && (Track > 35)) ? Image[Bam + 0xDD + Track - 36]
                    : Image[Entry];
                Assert.True(FreeCount == Free,
                    $"track {Track}: bitmap free {Free}, count {FreeCount}");
            }
        }
    }
}
