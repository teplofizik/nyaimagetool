using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAncientFs;
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;
using FsDir = NyaFs.Filesystem.Universal.Items.Dir;
using FsFile = NyaFs.Filesystem.Universal.Items.File;

namespace NyaFsTests
{
    public class TrsDosTests
    {
        private static string Sample(string Name)
        {
            var Root = Environment.GetEnvironmentVariable("NYAIMAGETOOL_DMK_IMAGES");
            if (string.IsNullOrEmpty(Root)) Root = TestCorpus.Sample("dmk");
            var Path = System.IO.Path.Combine(Root, Name);
            return File.Exists(Path) ? Path : null;
        }

        [Fact]
        public void TrsDos_ReadChurchData()
        {
            var Path = Sample("sample0.dmk");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            Assert.True(TrsDosReader.TryDetect(Data, Path));

            var Reader = new TrsDosReader(Data);
            var Root = Reader.ReadDir("/");
            Assert.Equal(17, Root.Length);
            Assert.Contains(Root, E => E.ShortName == "BOOT.SYS");
            Assert.Contains(Root, E => E.ShortName == "DIR.SYS");
            Assert.Contains(Root, E => E.ShortName == "CHURCH00.DA2");
            Assert.Contains(Root, E => E.ShortName == "MONEY000.PR1");

            Assert.Equal(1280, Reader.Read("/BOOT.SYS").Length);
            Assert.Equal(4608, Reader.Read("/DIR.SYS").Length);
            Assert.Equal(410, Reader.Read("/CHURCH00.KEY").Length);
            Assert.Equal(2304, Reader.Read("/CHURCH00.LB1").Length);
            Assert.Equal(256, Reader.Read("/CHURCH00.MAP").Length);
            Assert.Equal(2304, Reader.Read("/CHURCH00.PM1").Length);
            Assert.Equal(315, Reader.Read("/MONEY000.KEY").Length);
            Assert.Equal(2048, Reader.Read("/MONEY000.PR1").Length);
            Assert.Equal(0, Reader.Read("/CHURCH00.DA2").Length);
            Assert.Equal("38358bdb17ffdf28b8d38f0f7938ca0344083b87506a3419f5d5325b08715e6f",
                Convert.ToHexString(SHA256.HashData(Reader.Read("/CHURCH00.PM1"))).ToLowerInvariant());
        }

        [Fact]
        public void TrsDos_ReadSecondChurchCopy()
        {
            var Path = Sample("sample1.dmk");
            if (Path == null)
                return;

            var Reader = new TrsDosReader(File.ReadAllBytes(Path));
            Assert.Equal(17, Reader.ReadDir("/").Length);
            Assert.Equal(2304, Reader.Read("/CHURCH00.PM1").Length);
            Assert.Equal(2304, Reader.Read("/MONEY000.PM1").Length);
        }

        [Fact]
        public void TrsDos_DoesNotClaimCpm()
        {
            var Path = Sample("sample2.dmk");
            if (Path == null)
                return;

            Assert.False(TrsDosReader.TryDetect(File.ReadAllBytes(Path), Path));
        }

        [Fact]
        public void TrsDos_Loads_Via_Pipeline()
        {
            var Source = Sample("sample0.dmk");
            if (Source == null)
                return;

            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs_trsdos.dmk");
            File.Copy(Source, Path, true);
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new TrsDosFilesystemPlugin());

                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Path + "\"" }));

                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("trsdos", Fs.FilesystemFormat);
                Assert.NotNull(Fs.GetElement("CHURCH00.PM1"));
                Assert.Equal(2304, Fs.GetElement("CHURCH00.PM1").Size);
            }
            finally
            {
                File.Delete(Path);
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
            }
        }

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 13 + 7) & 0xFF)).ToArray();

        private static byte[] ReadSector(byte[] Image, int Track, int Sector)
        {
            int TrackLength = Image[2] | (Image[3] << 8);
            int Base = 16 + Track * TrackLength;
            for (int Pointer = 0; Pointer < 64; Pointer++)
            {
                int IdamOffset = (Image[Base + Pointer * 2] | (Image[Base + Pointer * 2 + 1] << 8)) & 0x3FFF;
                if (IdamOffset == 0)
                    continue;
                int Idam = Base + IdamOffset;
                if (Image[Idam] != 0xFE || Image[Idam + 3] != Sector)
                    continue;

                for (int Offset = Idam + 7; Offset < Idam + 7 + 128; Offset++)
                {
                    if (Image[Offset] != 0xFB)
                        continue;
                    var Result = new byte[256];
                    Array.Copy(Image, Offset + 1, Result, 0, 256);
                    return Result;
                }
            }
            return null;
        }

        [Fact]
        public void TrsDos_WriterRoundTrip()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("HELLO.TXT", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("Hello TRSDOS!\n")));
            Fs.Fs.Root.Items.Add(new FsFile("BIG.BIN", 0, 0, 0x1A4, Pattern(40000)));
            Fs.Fs.Root.Items.Add(new FsFile("EMPTY.DAT", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FsFile("RO.TXT", 0, 0, 0x124, Encoding.ASCII.GetBytes("read only\n")));
            Fs.Fs.Root.Items.Add(new FsFile("SIX.BIN", 0, 0, 0x1A4, Pattern(1536)));

            var Writer = new TrsDosWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal(16 + 40 * 0x1900, Image.Length);
            Assert.Equal(40, Image[1]);
            Assert.Equal(0x1900, Image[2] | (Image[3] << 8));
            Assert.Equal(0x10, Image[4]);
            Assert.True(((Image[16] | (Image[17] << 8)) & 0x8000) != 0);
            Assert.Equal(0xFE, Image[16 + 0xAF]);

            var Gat = ReadSector(Image, 20, 0);
            Assert.NotNull(Gat);
            Assert.Equal(0xF9, Gat[0]); // boot granule used, two free
            Assert.Equal(0xFF, Gat[20]); // directory cylinder reserved
            Assert.Equal(0xF8, Gat[0x60]);
            Assert.Equal(0x63, Gat[0xCB]);
            Assert.Equal(0xCA, Gat[0xCD]);
            Assert.Equal("NYAIMAGE", Encoding.ASCII.GetString(Gat, 0xD0, 8).TrimEnd());

            var Hit = ReadSector(Image, 20, 1);
            Assert.NotNull(Hit);
            Assert.Equal(0xA2, Hit[0]);
            Assert.Equal(0xC4, Hit[1]);
            Assert.Equal(TrsDosReader.HashName(Bytes("HELLO   TXT")), Hit[2]);
            Assert.Equal(TrsDosReader.HashName(Bytes("BIG     BIN")), Hit[3]);

            var Reader = new TrsDosReader(Image);
            var Root = Reader.ReadDir("/");
            Assert.Equal(7, Root.Length); // five files plus BOOT.SYS and DIR.SYS
            Assert.Equal(14, Reader.Read("/HELLO.TXT").Length);
            Assert.Equal("Hello TRSDOS!\n", Encoding.ASCII.GetString(Reader.Read("/HELLO.TXT")));
            Assert.Equal(40000, Reader.Read("/BIG.BIN").Length);
            Assert.Equal(Pattern(40000), Reader.Read("/BIG.BIN"));
            Assert.Equal(0, Reader.Read("/EMPTY.DAT").Length);
            Assert.Equal(10, Reader.Read("/RO.TXT").Length);
            Assert.Equal(0x124u, Reader.ReadDir("/").First(E => E.ShortName == "RO.TXT").Mode);
            Assert.Equal(Pattern(1536), Reader.Read("/SIX.BIN"));
            Assert.Equal(1280, Reader.Read("/BOOT.SYS").Length);
            Assert.Equal(4608, Reader.Read("/DIR.SYS").Length);
        }

        [Fact]
        public void TrsDos_WriterRebuildsRealLsDosDataDisk()
        {
            var Path = Sample("sample0.dmk");
            if (Path == null)
                return;

            var Reader = new TrsDosReader(File.ReadAllBytes(Path));
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            int Count = 0;
            foreach (var Entry in Reader.ReadDir("/"))
            {
                if ((Entry.ShortName == "BOOT.SYS") || (Entry.ShortName == "DIR.SYS"))
                    continue;
                Fs.Fs.Root.Items.Add(new FsFile(Entry.ShortName, 0, 0, Entry.Mode,
                    Reader.Read("/" + Entry.ShortName)));
                Count++;
            }
            Assert.Equal(15, Count);

            var Writer = new TrsDosWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Rebuilt = new TrsDosReader(Writer.RawStream);

            var Root = Rebuilt.ReadDir("/");
            Assert.Equal(17, Root.Length);
            foreach (var Entry in Reader.ReadDir("/"))
            {
                if ((Entry.ShortName == "BOOT.SYS") || (Entry.ShortName == "DIR.SYS"))
                    continue;
                Assert.Equal(Entry.Size, Rebuilt.ReadDir("/").First(E => E.ShortName == Entry.ShortName).Size);
                Assert.Equal(Reader.Read("/" + Entry.ShortName), Rebuilt.Read("/" + Entry.ShortName));
            }
        }

        [Fact]
        public void TrsDos_WriterLimits()
        {
            var Writer = new TrsDosWriter();

            var Full = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            for (int I = 0; I < 126; I++)
                Full.Fs.Root.Items.Add(new FsFile("F" + I.ToString("D3"), 0, 0, 0x1A4,
                    Array.Empty<byte>()));
            Assert.True(Writer.CheckFilesystem(Full));
            Writer.WriteFs(Full);
            Assert.Equal(128, new TrsDosReader(Writer.RawStream).ReadDir("/").Length);

            var Over = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            for (int I = 0; I < 127; I++)
                Over.Fs.Root.Items.Add(new FsFile("F" + I.ToString("D3"), 0, 0, 0x1A4,
                    Array.Empty<byte>()));
            Assert.False(Writer.CheckFilesystem(Over));

            var Capacity = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Capacity.Fs.Root.Items.Add(new FsFile("BIG.BIN", 0, 0, 0x1A4, new byte[116 * 1536]));
            Assert.True(Writer.CheckFilesystem(Capacity));
            Writer.WriteFs(Capacity);
            Assert.Equal(116 * 1536, new TrsDosReader(Writer.RawStream).Read("/BIG.BIN").Length);

            var TooBig = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            TooBig.Fs.Root.Items.Add(new FsFile("BIG.BIN", 0, 0, 0x1A4, new byte[116 * 1536 + 1]));
            Assert.False(Writer.CheckFilesystem(TooBig));

            var Long = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Long.Fs.Root.Items.Add(new FsFile("TOOLONGNAME.TXT", 0, 0, 0x1A4, new byte[1]));
            Assert.False(Writer.CheckFilesystem(Long));

            var Duplicate = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Duplicate.Fs.Root.Items.Add(new FsFile("FILE.TXT", 0, 0, 0x1A4, new byte[1]));
            Duplicate.Fs.Root.Items.Add(new FsFile("file.txt", 0, 0, 0x1A4, new byte[1]));
            Assert.False(Writer.CheckFilesystem(Duplicate));

            var Nested = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Nested.Fs.Root.Items.Add(new FsDir("SUB", 0, 0, 0x1ED));
            Assert.False(Writer.CheckFilesystem(Nested));
        }

        [Fact]
        public void TrsDos_WriterEmptyVolume()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            var Writer = new TrsDosWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            var Reader = new TrsDosReader(Writer.RawStream);
            Assert.Equal(2, Reader.ReadDir("/").Length); // BOOT.SYS and DIR.SYS
            Assert.Equal(1280, Reader.Read("/BOOT.SYS").Length);
            Assert.Equal(4608, Reader.Read("/DIR.SYS").Length);
        }

        private static byte[] Bytes(string Text) => Encoding.ASCII.GetBytes(Text);
    }
}
