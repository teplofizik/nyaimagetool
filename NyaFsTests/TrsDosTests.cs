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
        public void Newdos80_WriterRoundTrip()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("HELLO.TXT", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("Hello NEWDOS/80!\n")));
            Fs.Fs.Root.Items.Add(new FsFile("BIG.BIN", 0, 0, 0x1A4, Pattern(40000)));
            Fs.Fs.Root.Items.Add(new FsFile("EMPTY.DAT", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FsFile("RO.TXT", 0, 0, 0x124,
                Encoding.ASCII.GetBytes("read only\n")));
            Fs.Fs.Root.Items.Add(new FsFile("SIX.BIN", 0, 0, 0x1A4, Pattern(1536)));

            var Writer = new Newdos80Writer();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal(16 + 40 * 0x1900, Image.Length);
            Assert.Equal(40, Image[1]);
            Assert.Equal(0x1900, Image[2] | (Image[3] << 8));
            Assert.Equal(0x10, Image[4]);

            var Pdrive = ReadSector(Image, 0, 2);
            Assert.NotNull(Pdrive);
            Assert.Equal(17, Pdrive[0]); // directory lump
            Assert.Equal(72, Pdrive[1]); // lumps
            Assert.Equal(40, Pdrive[3]); // tracks
            Assert.Equal(18, Pdrive[4]); // sectors per track
            Assert.Equal(2, Pdrive[5]); // granules per lump
            Assert.Equal(17, Pdrive[8]);
            Assert.Equal(4, Pdrive[9]); // directory granules

            var Boot = ReadSector(Image, 0, 0);
            Assert.NotNull(Boot);
            Assert.Equal(0x00, Boot[0]);
            Assert.Equal(0xFE, Boot[1]);
            Assert.Equal(17, Boot[2]); // directory lump

            var Gat = ReadSector(Image, 9, 8); // lump 17, sector 170
            Assert.NotNull(Gat);
            Assert.Equal(0x82, Gat[0xCB]);
            Assert.Equal("NYAIMAGE", Encoding.ASCII.GetString(Gat, 0xD0, 8).TrimEnd());

            var Hit = ReadSector(Image, 9, 9);
            Assert.NotNull(Hit);
            Assert.Equal(10, Hit[0x1F]); // 20 directory sectors
            Assert.Equal(0xA2, Hit[0]);
            Assert.Equal(0xC4, Hit[1]);

            Assert.True(Newdos80Reader.TryRead(Image, out var Reader));
            var Root = Reader.ReadDir("/");
            Assert.Equal(7, Root.Length); // five files plus BOOT.SYS and DIR.SYS
            Assert.Equal("Hello NEWDOS/80!\n", Encoding.ASCII.GetString(Reader.Read("/HELLO.TXT")));
            Assert.Equal(40000, Reader.Read("/BIG.BIN").Length);
            Assert.Equal(Pattern(40000), Reader.Read("/BIG.BIN"));
            Assert.Equal(0, Reader.Read("/EMPTY.DAT").Length);
            Assert.Equal(10, Reader.Read("/RO.TXT").Length);
            Assert.Equal(0x124u, Reader.ReadDir("/").First(E => E.ShortName == "RO.TXT").Mode);
            Assert.Equal(Pattern(1536), Reader.Read("/SIX.BIN"));
            Assert.Equal(1280, Reader.Read("/BOOT.SYS").Length);
            Assert.Equal(5120, Reader.Read("/DIR.SYS").Length);
        }

        [Fact]
        public void Dosplus_WriterRoundTrip()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("HELLO.TXT", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("Hello DOSPLUS!\n")));
            Fs.Fs.Root.Items.Add(new FsFile("BIG.BIN", 0, 0, 0x1A4, Pattern(40000)));
            Fs.Fs.Root.Items.Add(new FsFile("EMPTY.DAT", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FsFile("RO.TXT", 0, 0, 0x124,
                Encoding.ASCII.GetBytes("read only\n")));
            Fs.Fs.Root.Items.Add(new FsFile("SIX.BIN", 0, 0, 0x1A4, Pattern(1536)));

            var Writer = new DosplusWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal(16 + 40 * 0x1900, Image.Length);
            Assert.Equal(40, Image[1]);
            Assert.Equal(0x1900, Image[2] | (Image[3] << 8));
            Assert.Equal(0x10, Image[4]);

            var Boot = ReadSector(Image, 0, 0);
            Assert.NotNull(Boot);
            Assert.Equal(0x00, Boot[0]);
            Assert.Equal(0xFE, Boot[1]);
            Assert.Equal(20, Boot[2]);
            Assert.Equal(0x00, Boot[3]);

            var Gat = ReadSector(Image, 20, 0);
            Assert.NotNull(Gat);
            Assert.Equal(0x35, Gat[0xCB]);
            Assert.Equal(0x05, Gat[0xCC]);
            Assert.Equal(0x00, Gat[0xCD]);
            Assert.Equal(0xE0, Gat[0xCE]);
            Assert.Equal(0x42, Gat[0xCF]);
            Assert.Equal("NYAIMAGE", Encoding.ASCII.GetString(Gat, 0xD0, 8).TrimEnd());

            var Hit = ReadSector(Image, 20, 1);
            Assert.NotNull(Hit);
            Assert.Equal(0, Hit[0x1F]);
            Assert.Equal(0xA2, Hit[0]);
            Assert.Equal(0xC4, Hit[1]);

            var Reader = new TrsDosReader(Image);
            var Root = Reader.ReadDir("/");
            Assert.Equal(7, Root.Length);
            Assert.Equal("Hello DOSPLUS!\n", Encoding.ASCII.GetString(Reader.Read("/HELLO.TXT")));
            Assert.Equal(40000, Reader.Read("/BIG.BIN").Length);
            Assert.Equal(Pattern(40000), Reader.Read("/BIG.BIN"));
            Assert.Equal(0, Reader.Read("/EMPTY.DAT").Length);
            Assert.Equal(10, Reader.Read("/RO.TXT").Length);
            Assert.Equal(0x124u, Reader.ReadDir("/").First(E => E.ShortName == "RO.TXT").Mode);
            Assert.Equal(Pattern(1536), Reader.Read("/SIX.BIN"));
            Assert.Equal(1536, Reader.Read("/BOOT.SYS").Length);
            Assert.Equal(4608, Reader.Read("/DIR.SYS").Length);
        }

        [Fact]
        public void Multidos_WriterRoundTrip()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("HELLO.TXT", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("Hello MultiDOS!\n")));
            Fs.Fs.Root.Items.Add(new FsFile("BIG.BIN", 0, 0, 0x1A4, Pattern(40000)));
            Fs.Fs.Root.Items.Add(new FsFile("EMPTY.DAT", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FsFile("RO.TXT", 0, 0, 0x124,
                Encoding.ASCII.GetBytes("read only\n")));
            Fs.Fs.Root.Items.Add(new FsFile("SIX.BIN", 0, 0, 0x1A4, Pattern(1536)));

            var Writer = new MultidosWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal(16 + 40 * 0xCC0, Image.Length);
            Assert.Equal(40, Image[1]);
            Assert.Equal(0xCC0, Image[2] | (Image[3] << 8));
            Assert.Equal(0x50, Image[4]);

            var Boot = ReadSector(Image, 0, 0);
            Assert.NotNull(Boot);
            Assert.Equal(0x00, Boot[0]);
            Assert.Equal(0xFE, Boot[1]);
            Assert.Equal(17, Boot[2]);

            var Gat = ReadSector(Image, 17, 0);
            Assert.NotNull(Gat);
            Assert.Equal(0x00, Gat[0xCB]); // the resident 1.5SK template's GAT
            Assert.Equal(40, Gat[0xCC]);
            Assert.Equal(40, Gat[0xCD]);
            Assert.Equal(0xE0, Gat[0xCE]);
            Assert.Equal(0x42, Gat[0xCF]);
            Assert.Equal("NYAIMAGE", Encoding.ASCII.GetString(Gat, 0xD0, 8).TrimEnd());

            var Hit = ReadSector(Image, 17, 1);
            Assert.NotNull(Hit);
            Assert.Equal(0, Hit[0x1F]);
            Assert.Equal(0xAD, Hit[0]); // the template's "Index" entry

            var Reader = new TrsDosReader(Image);
            var Root = Reader.ReadDir("/");
            Assert.Contains(Root, E => E.ShortName == "Index");
            Assert.Contains(Root, E => E.ShortName == "CSn.sys");
            Assert.Contains(Root, E => E.ShortName == "HELLO.TXT");
            Assert.Equal("Hello MultiDOS!\n", Encoding.ASCII.GetString(Reader.Read("/HELLO.TXT")));
            Assert.Equal(40000, Reader.Read("/BIG.BIN").Length);
            Assert.Equal(Pattern(40000), Reader.Read("/BIG.BIN"));
            Assert.Equal(0, Reader.Read("/EMPTY.DAT").Length);
            Assert.Equal(10, Reader.Read("/RO.TXT").Length);
            Assert.Equal(0x124u, Reader.ReadDir("/").First(E => E.ShortName == "RO.TXT").Mode);
            Assert.Equal(Pattern(1536), Reader.Read("/SIX.BIN"));
        }

        [Fact]
        public void Multidos210_WriterRoundTrip()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("HELLO.TXT", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("Hello MultiDOS 2.10!\n")));
            Fs.Fs.Root.Items.Add(new FsFile("BIG.BIN", 0, 0, 0x1A4, Pattern(40000)));
            Fs.Fs.Root.Items.Add(new FsFile("EMPTY.DAT", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FsFile("RO.TXT", 0, 0, 0x124,
                Encoding.ASCII.GetBytes("read only\n")));
            Fs.Fs.Root.Items.Add(new FsFile("SIX.BIN", 0, 0, 0x1A4, Pattern(1536)));

            var Writer = new Multidos210Writer();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal(16 + 40 * 0x1900, Image.Length);
            Assert.Equal(40, Image[1]);
            Assert.Equal(0x1900, Image[2] | (Image[3] << 8));
            Assert.Equal(0x10, Image[4]);

            var Boot = ReadSector(Image, 0, 0);
            Assert.NotNull(Boot);
            Assert.Equal(0x00, Boot[0]);
            Assert.Equal(0x00, Boot[1]); // the resident 2.10 template's boot
            Assert.Equal(17, Boot[2]);

            var Gat = ReadSector(Image, 17, 0);
            Assert.NotNull(Gat);
            Assert.Equal(0xFF, Gat[0xCB]);
            Assert.Equal(5, Gat[0xCC]);
            Assert.Equal(0x42, Gat[0xCD]);
            Assert.Equal(0xE0, Gat[0xCE]);
            Assert.Equal(0x42, Gat[0xCF]);
            Assert.Equal("NYAIMAGE", Encoding.ASCII.GetString(Gat, 0xD0, 8).TrimEnd());

            var Hit = ReadSector(Image, 17, 1);
            Assert.NotNull(Hit);
            Assert.Equal(0, Hit[0x1F]);
            Assert.Equal(0x32, Hit[0]); // the template's "Command DOL" entry

            var Reader = new TrsDosReader(Image);
            var Root = Reader.ReadDir("/");
            Assert.Contains(Root, E => E.ShortName == "Command.DOL");
            Assert.Contains(Root, E => E.ShortName == "ERROR.BOL");
            Assert.Contains(Root, E => E.ShortName == "HELLO.TXT");
            Assert.Equal("Hello MultiDOS 2.10!\n",
                Encoding.ASCII.GetString(Reader.Read("/HELLO.TXT")));
            Assert.Equal(40000, Reader.Read("/BIG.BIN").Length);
            Assert.Equal(Pattern(40000), Reader.Read("/BIG.BIN"));
            Assert.Equal(0, Reader.Read("/EMPTY.DAT").Length);
            Assert.Equal(10, Reader.Read("/RO.TXT").Length);
            Assert.Equal(0x124u, Reader.ReadDir("/").First(E => E.ShortName == "RO.TXT").Mode);
            Assert.Equal(Pattern(1536), Reader.Read("/SIX.BIN"));
            Assert.Equal(4608, Reader.Read("/DIR.SYS").Length);
        }

        [Fact]
        public void TrsDos_LoadsMultiDosViaPipeline()
        {
            var Source = Sample("multidos15.dmk");
            if (Source == null)
                return;

            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "nyafs_multidos15.dmk");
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
                Assert.NotNull(Fs.GetElement("BASIC.CMD"));
                Assert.NotNull(Fs.GetElement("Index"));
            }
            finally
            {
                File.Delete(Path);
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
            }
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

        [Fact]
        public void TrsDos_ReadReal13SystemDisk()
        {
            var Path = Sample("trsdos-1.3-model3.dmk");
            if (Path == null)
                return;

            var Reader = new TrsDosReader(File.ReadAllBytes(Path));
            var Root = Reader.ReadDir("/");
            Assert.Equal(21, Root.Length);

            Assert.Equal(5120, Reader.Read("/BASIC.CMD").Length);
            Assert.Equal(40, Reader.Read("/HERZ50.BLD").Length);
            Assert.Equal(3840, Reader.Read("/SYS0.SYS").Length);
            Assert.Equal(768, Reader.Read("/SYS3.SYS").Length);
            Assert.Equal(768, Reader.Read("/SYS14.SYS").Length);
            Assert.Equal("b83ca8e9f7f5ef46a567758e1f4d973d508a43e13ac63ca39448c18c8f44ec96",
                Convert.ToHexString(SHA256.HashData(Reader.Read("/BASIC.CMD"))).ToLowerInvariant());
            Assert.Equal("24138396f06a1a1a263ded3acbcc36308e53f595fea61645c852ed2c7b4f2fb1",
                Convert.ToHexString(SHA256.HashData(Reader.Read("/SYS0.SYS"))).ToLowerInvariant());
        }

        [Fact]
        public void TrsDos_ReadSingleDensityModel1()
        {
            var Path = Sample("trsdos-2.3-model1.dmk");
            if (Path == null)
                return;

            var Reader = new TrsDosReader(File.ReadAllBytes(Path));
            Assert.Equal(21, Reader.ReadDir("/").Length);
            Assert.Equal(1280, Reader.Read("/BOOT.SYS").Length);
            Assert.Equal(3840, Reader.Read("/FORMAT.CMD").Length);
            Assert.Equal(455, Reader.Read("/RS232C.BAS").Length);
            Assert.Equal("0a5e1d1a02cd231bd8d945f3fc2a1055b4946d216b7a97f5a1370ea9ea720cad",
                Convert.ToHexString(SHA256.HashData(Reader.Read("/BOOT.SYS"))).ToLowerInvariant());
            Assert.Equal("46c022e60ee0941744abec8751c49e6ca4fd9c903f676a343bead8ccdb46eb4d",
                Convert.ToHexString(SHA256.HashData(Reader.Read("/FORMAT.CMD"))).ToLowerInvariant());
        }

        [Theory]
        [InlineData("trsdos-2.7dd-percom.dmk",
            "2427c06f47af1da05d78255fb319ecfcb1386eea505c800b071b076788b92bf5")]
        [InlineData("trsdos-2.7dd-rs.dmk",
            "cc4bed55fe7745b0af606867a6aae04470bc26a52a6d56966550f4f587a859bb")]
        public void TrsDos_Read27DD(string Name, string Sys0Hash)
        {
            var Path = Sample(Name);
            if (Path == null)
                return;

            var Reader = new TrsDosReader(File.ReadAllBytes(Path));
            Assert.Equal(29, Reader.ReadDir("/").Length);
            Assert.Equal(768, Reader.Read("/ULC").Length);
            Assert.Equal(5632, Reader.Read("/BASIC.CMD").Length);
            Assert.Equal(3840, Reader.Read("/SYS0.SYS").Length);
            Assert.Equal(1792, Reader.Read("/SYS23.SYS").Length);
            Assert.Equal("8acfcdb2f992f6b3408ea5c7d50d6f84a4e847d824ddb4b4dd50c89be7767afa",
                Convert.ToHexString(SHA256.HashData(Reader.Read("/ULC"))).ToLowerInvariant());
            Assert.Equal("eeb402f51cea7e4c6b16587c0e6dd2f2890cc1e560dd9c01a0f43c2f88bf79e8",
                Convert.ToHexString(SHA256.HashData(Reader.Read("/BASIC.CMD"))).ToLowerInvariant());
            Assert.Equal(Sys0Hash,
                Convert.ToHexString(SHA256.HashData(Reader.Read("/SYS0.SYS"))).ToLowerInvariant());
        }

        [Fact]
        public void TrsDos_ReadDoubleSidedLsdos()
        {
            var Path = Sample("lsdos-6.3.1-model4.dmk");
            if (Path == null)
                return;

            var Reader = new TrsDosReader(File.ReadAllBytes(Path));
            Assert.Equal(42, Reader.ReadDir("/").Length);
            Assert.Equal(4096, Reader.Read("/BOOT.SYS").Length);
            Assert.Equal("801da1ae58ea54dfe236042a4b219af691184ec4b592c3a2fe7729308593c58d",
                Convert.ToHexString(SHA256.HashData(Reader.Read("/BOOT.SYS"))).ToLowerInvariant());
        }

        [Fact]
        public void TrsDos_ReadDoubleSidedLdos()
        {
            var Path = Sample("ldos-5.3-ds.dmk");
            if (Path == null)
                return;

            var Reader = new TrsDosReader(File.ReadAllBytes(Path));
            Assert.Equal(4, Reader.ReadDir("/").Length);
            Assert.Equal(9000, Reader.Read("/DS2.BIN").Length);
            Assert.Equal("bf76d9252257e711d12ff7ddc865cad442b78ff320abcfe1604727028d950cc5",
                Convert.ToHexString(SHA256.HashData(Reader.Read("/DS2.BIN"))).ToLowerInvariant());
        }

        [Theory]
        [InlineData("newdos80-m1.dmk", 35, "BOOT.SYS", 1280,
            "558368bf628479c62e94c1b9e3afdd2cc863b67a19ebc4a75139d7f23f9ed322")]
        [InlineData("newdos80-m3-ds.dmk", 33, "BOOT.SYS", 1280,
            "ef187bfd0e976c36e09f8f3c3ce27f7da860175e21d3839f9810830573f6edfb")]
        [InlineData("newdos80-80t-ds.dmk", 36, "DOS0387.TXT", 14170,
            "c0721065a4ac1f7d03d5ebc94d49780c4f071abd8d7e036e6179dc17a33ccf6f")]
        public void Newdos80_ReadVariants(string Name, int Count, string FileName,
            int Size, string Hash)
        {
            var Path = Sample(Name);
            if (Path == null)
                return;

            Assert.True(Newdos80Reader.TryRead(File.ReadAllBytes(Path), out var Reader));
            Assert.Equal(Count, Reader.ReadDir("/").Length);

            var Data = Reader.Read("/" + FileName);
            Assert.NotNull(Data);
            Assert.Equal(Size, Data.Length);
            Assert.Equal(Hash, Convert.ToHexString(SHA256.HashData(Data)).ToLowerInvariant());
        }

        [Fact]
        public void Newdos80_DoesNotClaimOtherFormats()
        {
            foreach (var Name in new[]
            {
                "sample2.dmk", "trsdos-1.3-model3.dmk", "trsdos-2.7dd-rs.dmk"
            })
            {
                var Path = Sample(Name);
                if (Path == null)
                    continue;
                Assert.False(Newdos80Reader.TryRead(File.ReadAllBytes(Path), out _));
            }
        }

        [Theory]
        [InlineData("newdos80-m1.dmk", 35, "BOOT.SYS", 1280,
            "558368bf628479c62e94c1b9e3afdd2cc863b67a19ebc4a75139d7f23f9ed322")]
        [InlineData("dosplus35a.dmk", 38, "BOOT.SYS", 1280,
            "afbe78f1f068be37c3d92df3e5710841df0c6c965dbac43a0b45a6496b63bd63")]
        [InlineData("dosplus35b.dmk", 83, "BOOT.SYS", 1536,
            "c2a074d41e9e18d449250ad16d4dec40ad78790f19ba157d2e7a04ca70637a52")]
        [InlineData("dosplus4.dmk", 24, "BOOT.SYS", 1536,
            "3f208da023796af11e2f91c9adc8adc89e6c65ae0bbb1ec39c8c4674409e8af8")]
        [InlineData("multidos15.dmk", 12, "ERROR.sys", 1280,
            "96cfe9a721ca58c331264b21d63ce9f53105a05aadfb98a4af18b38b2db327c4")]
        [InlineData("multidos210.dmk", 49, "T4.CMD", 4319,
            "4f39b20aa3fc96b4d268d15643176bbd25af0da1dbb83db018f7c83abbe18194")]
        public void TrsDos_ReadOtherDosVariants(string Name, int Count,
            string FileName, int Size, string Hash)
        {
            var Path = Sample(Name);
            if (Path == null)
                return;

            var Reader = new TrsDosReader(File.ReadAllBytes(Path));
            Assert.Equal(Count, Reader.ReadDir("/").Length);

            var Data = Reader.Read("/" + FileName);
            Assert.NotNull(Data);
            Assert.Equal(Size, Data.Length);
            Assert.Equal(Hash, Convert.ToHexString(SHA256.HashData(Data)).ToLowerInvariant());
        }

        [Fact]
        public void TrsDos13_WriterRoundTrip()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("HELLO.TXT", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("Hello 1.3!\n")));
            Fs.Fs.Root.Items.Add(new FsFile("BIG.BIN", 0, 0, 0x1A4, Pattern(4000)));
            Fs.Fs.Root.Items.Add(new FsFile("EMPTY.DAT", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FsFile("RO.TXT", 0, 0, 0x124, Encoding.ASCII.GetBytes("read only\n")));

            var Writer = new TrsDos13Writer();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal(16 + 40 * 0x1900, Image.Length);
            Assert.Equal(0x10, Image[4]);
            Assert.Equal(1, Image[16 + 0xAF + 3]); // the first IDAM records sector 1

            var Boot = ReadSector(Image, 0, 1);
            Assert.NotNull(Boot);
            Assert.Equal(0xFE, Boot[0]);
            Assert.Equal(17, Boot[1]);

            var Gat = ReadSector(Image, 17, 1);
            Assert.NotNull(Gat);
            Assert.NotEqual(0, Gat[0] & 0x01); // boot granule
            Assert.Equal(0x3F, Gat[17]); // directory cylinder
            Assert.Equal(0xD3, Gat[0xCD]);

            var Hit = ReadSector(Image, 17, 2);
            Assert.NotNull(Hit);
            Assert.Equal(0xFF, Hit[0xFE]);
            Assert.Equal(0xFF, Hit[0xFF]);
            Assert.Equal(TrsDosReader.HashName(Bytes("HELLO   TXT")), Hit[0]);
            Assert.Equal(TrsDosReader.HashName(Bytes("BIG     BIN")), Hit[1]);

            var Reader = new TrsDosReader(Image);
            var Root = Reader.ReadDir("/");
            Assert.Equal(4, Root.Length);
            Assert.Equal(11, Reader.Read("/HELLO.TXT").Length);
            Assert.Equal("Hello 1.3!\n", Encoding.ASCII.GetString(Reader.Read("/HELLO.TXT")));
            Assert.Equal(4000, Reader.Read("/BIG.BIN").Length);
            Assert.Equal(Pattern(4000), Reader.Read("/BIG.BIN"));
            Assert.Equal(0, Reader.Read("/EMPTY.DAT").Length);
            Assert.Equal(10, Reader.Read("/RO.TXT").Length);
            Assert.Equal(0x124u, Reader.ReadDir("/").First(E => E.ShortName == "RO.TXT").Mode);
        }

        [Fact]
        public void TrsDos13_WriterEmptyVolume()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            var Writer = new TrsDos13Writer();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            var Image = Writer.RawStream;
            var Gat = ReadSector(Image, 17, 1);
            Assert.Equal(0x01, Gat[0]);
            Assert.Equal(0x3F, Gat[17]);
            Assert.Empty(new TrsDosReader(Image).ReadDir("/"));
        }

        [Fact]
        public void TrsDos13_WriterLimits()
        {
            var Writer = new TrsDos13Writer();

            var Full = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            for (int I = 0; I < 80; I++)
                Full.Fs.Root.Items.Add(new FsFile("F" + I.ToString("D3"), 0, 0, 0x1A4,
                    Array.Empty<byte>()));
            Assert.True(Writer.CheckFilesystem(Full));
            Writer.WriteFs(Full);
            Assert.Equal(80, new TrsDosReader(Writer.RawStream).ReadDir("/").Length);

            var Over = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            for (int I = 0; I < 81; I++)
                Over.Fs.Root.Items.Add(new FsFile("F" + I.ToString("D3"), 0, 0, 0x1A4,
                    Array.Empty<byte>()));
            Assert.False(Writer.CheckFilesystem(Over));

            var Capacity = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Capacity.Fs.Root.Items.Add(new FsFile("BIG.BIN", 0, 0, 0x1A4, new byte[233 * 768]));
            Assert.True(Writer.CheckFilesystem(Capacity));
            Writer.WriteFs(Capacity);
            Assert.Equal(233 * 768, new TrsDosReader(Writer.RawStream).Read("/BIG.BIN").Length);

            var TooBig = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            TooBig.Fs.Root.Items.Add(new FsFile("BIG.BIN", 0, 0, 0x1A4, new byte[233 * 768 + 1]));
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

        private static byte[] Bytes(string Text) => Encoding.ASCII.GetBytes(Text);
    }
}
