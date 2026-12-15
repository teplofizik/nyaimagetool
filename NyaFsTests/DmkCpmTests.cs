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
    public class DmkCpmTests
    {
        private static string Sample(string Name)
        {
            var Root = Environment.GetEnvironmentVariable("NYAIMAGETOOL_DMK_IMAGES");
            if (string.IsNullOrEmpty(Root)) Root = TestCorpus.Sample("dmk");
            var Path = System.IO.Path.Combine(Root, Name);
            return File.Exists(Path) ? Path : null;
        }

        [Fact]
        public void Dmk_ReadCpmQc()
        {
            var Path = Sample("sample2.dmk");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            Assert.True(DmkReader.TryDetect(Data, Path, out var Geometry));
            Assert.Equal("trs80-dmk", Geometry.Name);
            Assert.Equal(40, Geometry.Tracks);
            Assert.Equal(18, Geometry.SectorsPerTrack);
            Assert.Equal(256, Geometry.SectorSize);

            var Reader = new DmkReader(Data);
            var Root = Reader.ReadDir("/");
            Assert.Equal(20, Root.Length);
            Assert.Contains(Root, E => E.ShortName == "GETMOR.OVL");
            Assert.Contains(Root, E => E.ShortName == "MENU.OVL");
            Assert.Contains(Root, E => E.ShortName == "XCMD.OVL");
            Assert.Equal(7424, Reader.Read("/GETMOR.OVL").Length);
            Assert.Equal(7808, Reader.Read("/MENU.OVL").Length);
            Assert.Equal(8192, Reader.Read("/XCMD.OVL").Length);
            Assert.Equal(32896, Reader.Read("/QC.COM").Length);
            Assert.Equal("9ab75916e8edae46342f1406a5027c99b05416b68357d2c9a7d31e73f74e7c36",
                Convert.ToHexString(SHA256.HashData(Reader.Read("/GETMOR.OVL"))).ToLowerInvariant());
            Assert.Equal("3403f3b842937e3649bcac900f49446a87ded7c38c0931c594493e1682963695",
                Convert.ToHexString(SHA256.HashData(Reader.Read("/MENU.OVL"))).ToLowerInvariant());
            Assert.Equal("34c312d020777fb695c8798148ef0c28737b421b263e276c7b7c109c8dfee77b",
                Convert.ToHexString(SHA256.HashData(Reader.Read("/QC.COM"))).ToLowerInvariant());
        }

        [Fact]
        public void Dmk_DoesNotClaimTrsDos()
        {
            var Path = Sample("sample0.dmk");
            if (Path == null)
                return;

            Assert.False(DmkReader.TryDetect(File.ReadAllBytes(Path), Path, out _));
        }
        [Fact]
        public void Dmk_Loads_Via_Pipeline()
        {
            var Source = Sample("sample2.dmk");
            if (Source == null)
                return;

            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs_dmk_cpm.dmk");
            File.Copy(Source, Path, true);
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new DmkCpmFilesystemPlugin());

                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Path + "\"" }));

                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("dmk-cpm", Fs.FilesystemFormat);
                Assert.NotNull(Fs.GetElement("GETMOR.OVL"));
                Assert.Equal(7424, Fs.GetElement("GETMOR.OVL").Size);
            }
            finally
            {
                File.Delete(Path);
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
            }
        }

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 7) & 0xFF)).ToArray();

        private static int Le16(byte[] Data, int Offset) =>
            Data[Offset] | (Data[Offset + 1] << 8);

        [Fact]
        public void DmkCpm_WriterRoundTrip()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("HELLO.TXT", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("Hello CP/M!\n")));
            Fs.Fs.Root.Items.Add(new FsFile("BIG.BIN", 0, 0, 0x1A4, Pattern(40000)));
            Fs.Fs.Root.Items.Add(new FsFile("EMPTY.DAT", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FsFile("RO.TXT", 0, 0, 0x124, new byte[] { 1, 2, 3 }));

            var User = new FsDir("u01", 0, 0, 0x1ED);
            User.Items.Add(new FsFile("FILE.TXT", 0, 0, 0x1A4, Pattern(300)));
            Fs.Fs.Root.Items.Add(User);

            var Writer = new DmkCpmWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal(16 + 40 * 0x1900, Image.Length);
            Assert.Equal(40, Image[1]);
            Assert.Equal(0x1900, Le16(Image, 2));
            Assert.Equal(0x10, Image[4]);
            Assert.True((Le16(Image, 16) & 0x8000) != 0);
            Assert.Equal(0xFE, Image[16 + 0xBC]);

            var Reader = new DmkReader(Image);
            Assert.Equal(5, Reader.ReadDir("/").Length);
            Assert.Equal(128, Reader.Read("/HELLO.TXT").Length);
            Assert.Equal("Hello CP/M!\n", Encoding.ASCII.GetString(
                Reader.Read("/HELLO.TXT")).Substring(0, 12));
            Assert.Equal(40064, Reader.Read("/BIG.BIN").Length);
            Assert.Equal(Pattern(40000), Reader.Read("/BIG.BIN")[..40000]);
            Assert.Equal(0, Reader.Read("/EMPTY.DAT").Length);
            Assert.Equal(128, Reader.Read("/RO.TXT").Length);
            Assert.Equal(0x124u, Reader.ReadDir("/").First(E => E.Path == "RO.TXT").Mode);
            Assert.Equal(384, Reader.Read("u01/FILE.TXT").Length);
            Assert.Equal(Pattern(300), Reader.Read("u01/FILE.TXT")[..300]);
        }

        [Fact]
        public void DmkCpm_WriterRebuildsRealCpm()
        {
            var Path = Sample("sample2.dmk");
            if (Path == null)
                return;

            var Reader = new DmkReader(File.ReadAllBytes(Path));
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            foreach (var Entry in Reader.ReadDir("/"))
                Fs.Fs.Root.Items.Add(new FsFile(Entry.ShortName, 0, 0, Entry.Mode,
                    Reader.Read("/" + Entry.ShortName)));

            var Writer = new DmkCpmWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Rebuilt = new DmkReader(Writer.RawStream);

            Assert.Equal(20, Rebuilt.ReadDir("/").Length);
            Assert.Equal(Reader.Read("/GETMOR.OVL"), Rebuilt.Read("/GETMOR.OVL"));
            Assert.Equal(Reader.Read("/MENU.OVL"), Rebuilt.Read("/MENU.OVL"));
            Assert.Equal(Reader.Read("/QC.COM"), Rebuilt.Read("/QC.COM"));
            Assert.Equal(Reader.Read("/XCMD.OVL"), Rebuilt.Read("/XCMD.OVL"));
        }

        [Fact]
        public void DmkCpm_WriterLimits()
        {
            var Full = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            for (int I = 0; I < 128; I++)
                Full.Fs.Root.Items.Add(new FsFile("F" + I.ToString("D3"), 0, 0, 0x1A4,
                    Array.Empty<byte>()));
            var Writer = new DmkCpmWriter();
            Assert.True(Writer.CheckFilesystem(Full));
            Writer.WriteFs(Full);
            Assert.Equal(128, new DmkReader(Writer.RawStream).ReadDir("/").Length);

            var Over = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            for (int I = 0; I < 129; I++)
                Over.Fs.Root.Items.Add(new FsFile("F" + I.ToString("D3"), 0, 0, 0x1A4,
                    Array.Empty<byte>()));
            Assert.False(Writer.CheckFilesystem(Over));

            var Blocks = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            for (int I = 0; I < 83; I++)
                Blocks.Fs.Root.Items.Add(new FsFile("B" + I.ToString("D3"), 0, 0, 0x1A4,
                    new byte[] { (byte)I }));
            Assert.True(Writer.CheckFilesystem(Blocks));
            Writer.WriteFs(Blocks);
            Assert.Equal(83, new DmkReader(Writer.RawStream).ReadDir("/").Length);

            var TooManyBlocks = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            for (int I = 0; I < 84; I++)
                TooManyBlocks.Fs.Root.Items.Add(new FsFile("B" + I.ToString("D3"), 0, 0, 0x1A4,
                    new byte[] { (byte)I }));
            Assert.False(Writer.CheckFilesystem(TooManyBlocks));
        }

        [Fact]
        public void DmkCpm_WriterEmptyVolume()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            var Writer = new DmkCpmWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            Assert.Empty(new DmkReader(Writer.RawStream).ReadDir("/"));
        }

        [Fact]
        public void DmkCpm_WriterRejectsInvalidNamesAndLayout()
        {
            var Long = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Long.Fs.Root.Items.Add(new FsFile("TOOLONGNAME.TXT", 0, 0, 0x1A4, new byte[1]));
            Assert.False(new DmkCpmWriter().CheckFilesystem(Long));

            var Duplicate = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Duplicate.Fs.Root.Items.Add(new FsFile("FILE.TXT", 0, 0, 0x1A4, new byte[1]));
            Duplicate.Fs.Root.Items.Add(new FsFile("file.txt", 0, 0, 0x1A4, new byte[1]));
            Assert.False(new DmkCpmWriter().CheckFilesystem(Duplicate));

            var BadUser = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            BadUser.Fs.Root.Items.Add(new FsDir("NOTUSER", 0, 0, 0x1ED));
            Assert.False(new DmkCpmWriter().CheckFilesystem(BadUser));
        }
    }
}
