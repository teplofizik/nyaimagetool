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
    public class CocoDosTests
    {
        private static string Sample(string Name)
        {
            var Root = Environment.GetEnvironmentVariable("NYAIMAGETOOL_COCO_IMAGES");
            if (string.IsNullOrEmpty(Root)) Root = TestCorpus.Sample("coco");
            var Path = System.IO.Path.Combine(Root, Name);
            return File.Exists(Path) ? Path : null;
        }

        [Fact]
        public void CocoDos_ReadSample()
        {
            var Path = Sample("sample0.dsk");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            Assert.True(CocoDosReader.TryDetect(Data, Path));

            var Reader = new CocoDosReader(Data);
            var Root = Reader.ReadDir("/");
            Assert.Equal(12, Root.Length);
            Assert.Contains(Root, E => E.ShortName == "MENU.BAS");
            Assert.Contains(Root, E => E.ShortName == "NEUTROID.BIN");
            Assert.Equal(849, Reader.Read("/MENU.BAS").Length);
            Assert.Equal(99, Reader.Read("/NEUTROID.BAS").Length);
            Assert.Equal(10245, Reader.Read("/NEUTROID.BIN").Length);
            Assert.Equal(12298, Reader.Read("/GFX.BIN").Length);
            Assert.Equal("17336a70571372a42e367ca8b12f2ebba4cc7af0bae6856ca55884d438002766",
                Convert.ToHexString(SHA256.HashData(Reader.Read("/MENU.BAS"))).ToLowerInvariant());
            Assert.Equal("67fe6b0a79abba4f8290dac8a9a2340e6d27c424c9cc5f0eeadd3513441dd104",
                Convert.ToHexString(SHA256.HashData(Reader.Read("/GFX.BIN"))).ToLowerInvariant());
        }

        [Fact]
        public void CocoDos_Loads_Via_Pipeline()
        {
            var Source = Sample("sample0.dsk");
            if (Source == null)
                return;

            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs_coco.dsk");
            File.Copy(Source, Path, true);
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new CocoDosFilesystemPlugin());

                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Path + "\"" }));

                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("cocodos", Fs.FilesystemFormat);
                Assert.NotNull(Fs.GetElement("NEUTROID.BIN"));
                Assert.Equal(10245, Fs.GetElement("NEUTROID.BIN").Size);
            }
            finally
            {
                File.Delete(Path);
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
            }
        }

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 7) & 0xFF)).ToArray();

        private static int EntryOffset(byte[] Image, string Name)
        {
            int Directory = 17 * 18 * 256;
            for (int Sector = 3; Sector <= 11; Sector++)
                for (int Slot = 0; Slot < 8; Slot++)
                {
                    int Offset = Directory + (Sector - 1) * 256 + Slot * 32;
                    if (Image[Offset + 11] == 0xFF)
                        continue;
                    string Base = Encoding.ASCII.GetString(Image, Offset, 8).TrimEnd();
                    string Ext = Encoding.ASCII.GetString(Image, Offset + 8, 3).TrimEnd();
                    string Full = Ext.Length > 0 ? Base + "." + Ext : Base;
                    if (Full == Name)
                        return Offset;
                }
            return -1;
        }

        [Fact]
        public void CocoDos_WriterRoundTrip()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("MENU.BAS", 0, 0, 0x1A4, Pattern(849)));
            Fs.Fs.Root.Items.Add(new FsFile("DATA.DAT", 0, 0, 0x1A4, Pattern(3000)));
            Fs.Fs.Root.Items.Add(new FsFile("TXT.TXT", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("Hello CoCo text\n")));
            Fs.Fs.Root.Items.Add(new FsFile("CODE.BIN", 0, 0, 0x1A4, Pattern(10245)));
            Fs.Fs.Root.Items.Add(new FsFile("ASM.ASM", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("; source\n END\n")));
            Fs.FsSize = 35L * 18 * 256;

            var Writer = new CocoDosWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal(35 * 18 * 256, Image.Length);

            int Menu = EntryOffset(Image, "MENU.BAS");
            Assert.Equal(0, Image[Menu + 11]);
            Assert.Equal(0, Image[Menu + 12]);
            Assert.Equal(0, Image[Menu + 13]);
            Assert.Equal(81, (Image[Menu + 14] << 8) | Image[Menu + 15]);

            int Data = EntryOffset(Image, "DATA.DAT");
            Assert.Equal(1, Image[Data + 11]);
            Assert.Equal(0, Image[Data + 12]);
            Assert.Equal(1, Image[Data + 13]);
            Assert.Equal(184, (Image[Data + 14] << 8) | Image[Data + 15]);

            int Txt = EntryOffset(Image, "TXT.TXT");
            Assert.Equal(3, Image[Txt + 11]);
            Assert.Equal(0xFF, Image[Txt + 12]);

            int Code = EntryOffset(Image, "CODE.BIN");
            Assert.Equal(2, Image[Code + 11]);
            Assert.Equal(4, Image[Code + 13]);
            Assert.Equal(5, (Image[Code + 14] << 8) | Image[Code + 15]);

            int Asm = EntryOffset(Image, "ASM.ASM");
            Assert.Equal(1, Image[Asm + 11]);
            Assert.Equal(0xFF, Image[Asm + 12]);

            int Map = 17 * 18 * 256 + 256;
            Assert.Equal(0xC4, Image[Map + 0]);
            Assert.Equal(2, Image[Map + 1]);
            Assert.Equal(0xC3, Image[Map + 2]);
            Assert.Equal(0xC1, Image[Map + 3]);
            Assert.Equal(5, Image[Map + 4]);
            Assert.Equal(0xC5, Image[Map + 8]);
            Assert.Equal(0xC1, Image[Map + 9]);
            Assert.Equal(0xFF, Image[Map + 10]);

            var Reader = new CocoDosReader(Image);
            Assert.Equal(5, Reader.ReadDir("/").Length);
            Assert.Equal(Pattern(849), Reader.Read("/MENU.BAS"));
            Assert.Equal(Pattern(3000), Reader.Read("/DATA.DAT"));
            Assert.Equal(Pattern(10245), Reader.Read("/CODE.BIN"));
            Assert.Equal("Hello CoCo text\n", Encoding.ASCII.GetString(Reader.Read("/TXT.TXT")));
        }

        [Fact]
        public void CocoDos_Writer40Tracks()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("BIG.BIN", 0, 0, 0x1A4, Pattern(20000)));
            Fs.FsSize = 40L * 18 * 256;

            var Writer = new CocoDosWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            Assert.Equal(40 * 18 * 256, Writer.RawStream.Length);
            Assert.Equal(Pattern(20000), new CocoDosReader(Writer.RawStream).Read("/BIG.BIN"));
        }

        [Fact]
        public void CocoDos_WriterRebuildsRealSample()
        {
            var Path = Sample("sample0.dsk");
            if (Path == null)
                return;

            var Reader = new CocoDosReader(File.ReadAllBytes(Path));
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.FsSize = 35L * 18 * 256;
            foreach (var Entry in Reader.ReadDir("/"))
                Fs.Fs.Root.Items.Add(new FsFile(Entry.ShortName, 0, 0, Entry.Mode,
                    Reader.Read("/" + Entry.ShortName)));

            var Writer = new CocoDosWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Rebuilt = new CocoDosReader(Writer.RawStream);

            Assert.Equal(12, Rebuilt.ReadDir("/").Length);
            Assert.Equal(Reader.Read("/MENU.BAS"), Rebuilt.Read("/MENU.BAS"));
            Assert.Equal(Reader.Read("/NEUTROID.BIN"), Rebuilt.Read("/NEUTROID.BIN"));
            Assert.Equal(Reader.Read("/GFX.BIN"), Rebuilt.Read("/GFX.BIN"));
        }

        [Fact]
        public void CocoDos_WriterRejectsEmptyFilesAndLimits()
        {
            var Empty = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Empty.Fs.Root.Items.Add(new FsFile("EMPTY", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(new CocoDosWriter().CheckFilesystem(Empty));

            var Full = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            for (int I = 0; I < 72; I++)
                Full.Fs.Root.Items.Add(new FsFile("F" + I.ToString("D3"), 0, 0, 0x1A4,
                    new[] { (byte)I }));
            Full.FsSize = 40L * 18 * 256;
            var Writer = new CocoDosWriter();
            Assert.True(Writer.CheckFilesystem(Full));
            Writer.WriteFs(Full);
            Assert.Equal(72, new CocoDosReader(Writer.RawStream).ReadDir("/").Length);

            var Over = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            for (int I = 0; I < 73; I++)
                Over.Fs.Root.Items.Add(new FsFile("F" + I.ToString("D3"), 0, 0, 0x1A4,
                    new[] { (byte)I }));
            Assert.False(Writer.CheckFilesystem(Over));

            var TooBig = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            TooBig.Fs.Root.Items.Add(new FsFile("BIG", 0, 0, 0x1A4,
                new byte[68 * 9 * 256 + 1]));
            Assert.False(Writer.CheckFilesystem(TooBig));
        }

        [Fact]
        public void CocoDos_WriterRejectsInvalidNames()
        {
            var Long = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Long.Fs.Root.Items.Add(new FsFile("TOOLONGNAME.TXT", 0, 0, 0x1A4, new byte[1]));
            Assert.False(new CocoDosWriter().CheckFilesystem(Long));

            var Duplicate = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Duplicate.Fs.Root.Items.Add(new FsFile("FILE.TXT", 0, 0, 0x1A4, new byte[1]));
            Duplicate.Fs.Root.Items.Add(new FsFile("file.txt", 0, 0, 0x1A4, new byte[1]));
            Assert.False(new CocoDosWriter().CheckFilesystem(Duplicate));
        }
    }
}
