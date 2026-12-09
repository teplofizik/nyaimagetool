using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsCbfs;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class CbfsTests
    {
        private static string Sample(string Name)
        {
            foreach (var Root in new[]
            {
                Environment.GetEnvironmentVariable("NYAIMAGETOOL_TEST_ROOT"),
                Environment.GetEnvironmentVariable("NYAIMAGETOOL_IMAGES"),
                @"F:\NYAFS\Images"
            })
            {
                if (String.IsNullOrEmpty(Root))
                    continue;

                foreach (var Dir in new[] { "test/cbfs", "private/vendor-raw" })
                {
                    var Corpus = System.IO.Path.Combine(Root, Dir.Replace('/', System.IO.Path.DirectorySeparatorChar), Name);
                    if (System.IO.File.Exists(Corpus))
                        return Corpus;
                }
            }

            return null;
        }

        [Fact]
        public void Parses_Real_Libreboot_Rom_If_Available()
        {
            var Path = Sample("seabios_x200_4mb_libgfxinit_txtmode.rom");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Image = CbfsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.Equal(4194304u, Image.RomSize);
            Assert.Equal(64u, Image.Alignment);

            var Payload = Image.File("fallback/payload");
            Assert.NotNull(Payload);
            Assert.Equal(72428, Payload.Data.Length);
            Assert.Equal(0x20u, Payload.Type);

            var Bootblock = Image.File("bootblock");
            Assert.NotNull(Bootblock);
            Assert.Equal(20480, Bootblock.Data.Length);
            Assert.Equal(0x1u, Bootblock.Type);

            var Config = Image.File("config");
            Assert.NotNull(Config);
            Assert.Equal(3065, Config.Data.Length);

            Assert.Contains("/fallback", Image.Directories("/"));
            Assert.Contains("/etc", Image.Directories("/"));
            Assert.Contains("/vgaroms", Image.Directories("/"));
            Assert.Contains("/img", Image.Directories("/"));

            var Files = Image.DirectFiles("/fallback").Select(F => F.Name).ToArray();
            Assert.Contains("fallback/payload", Files);
            Assert.Contains("fallback/romstage", Files);

            // Free-space components (type 0xFFFFFFFF) must not be listed as files.
            Assert.DoesNotContain(Image.Components, C => C.Type == 0xFFFFFFFF);
            Assert.DoesNotContain(Image.Components, C => C.Name.StartsWith("component_"));

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new CbfsFilesystemPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("cbfs.rom", Data, "cbfs.rom");
            Assert.Equal("cbfs", Root.Format);

            var Script = new ScriptParser(new ScriptBaseAll()).ParseScript("cbfs", new[] { "load \"" + Path + "\"" });
            Proc.Process(Script);
            var Fs = Proc.GetFs();
            Assert.True(Fs.Loaded);
            Assert.NotNull(Fs.GetElement("fallback/payload"));
            Assert.NotNull(Fs.GetElement("etc/ps2-keyboard-spinup"));
        }

        [Fact]
        public void Parses_Synthetic_Cbfs()
        {
            var Image = BuildSynthetic();
            var Parsed = CbfsImage.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Equal(4, Parsed.Components.Count(C => C.Type != 0xFFFFFFFF));

            var Master = Parsed.Components.First(C => C.Type == 0x2);
            Assert.Equal("cbfs_master_header", Master.Name);

            var Config = Parsed.File("config");
            Assert.NotNull(Config);
            Assert.Equal("synthetic cbfs", Encoding.ASCII.GetString(Config.Data));

            var Stage = Parsed.File("fallback/romstage");
            Assert.NotNull(Stage);
            Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, Stage.Data);

            Assert.Contains("/fallback", Parsed.Directories("/"));
            Assert.Contains("fallback/romstage", Parsed.DirectFiles("/fallback").Select(F => F.Name));

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new CbfsFilesystemPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("cbfs.bin", Image, "cbfs.bin");
            Assert.Equal("cbfs", Root.Format);

            var Reader = new CbfsReader(Image);
            Assert.True(Reader.Correct);
            Assert.NotNull(Reader.Read("/fallback/romstage"));
        }

        [Fact]
        public void Rejects_Random()
        {
            var Random = new byte[0x1000];
            new System.Random(61).NextBytes(Random);
            Assert.False(CbfsImage.Detect(Random));
            Assert.False(CbfsImage.Detect(Array.Empty<byte>()));
        }

        private static byte[] BuildSynthetic()
        {
            var Components = new List<byte[]>
            {
                Component("cbfs_master_header", 0x2, Master(0x400)),
                Component("config", 0x50, Encoding.ASCII.GetBytes("synthetic cbfs")),
                Component("fallback/romstage", 0x11, new byte[] { 1, 2, 3, 4, 5 }),
                Component("etc/settings", 0x50, Encoding.ASCII.GetBytes("a=b")),
                Component("", 0xFFFFFFFF, new byte[128])
            };

            var Result = new List<byte>();
            foreach (var Block in Components)
                Result.AddRange(Block);

            var Payload = Result.ToArray();
            // romsize is patched into the master header component data (offset 8 past ORBC).
            var MasterData = 24 + "cbfs_master_header".Length + 1;
            WriteBe32(Payload, MasterData + 8, (uint)Payload.Length);
            return Payload;
        }

        private static byte[] Master(uint RomSize)
        {
            var Data = new byte[32];
            Encoding.ASCII.GetBytes("ORBC").CopyTo(Data, 0);
            WriteBe32(Data, 4, 0x00010001);
            WriteBe32(Data, 8, RomSize);
            WriteBe32(Data, 12, 0);
            WriteBe32(Data, 16, 64);
            WriteBe32(Data, 20, 0);
            WriteBe32(Data, 24, 0);
            return Data;
        }

        private static byte[] Component(string Name, uint Type, byte[] Data)
        {
            var NameBytes = Encoding.ASCII.GetBytes(Name);
            var NameOffset = 24 + NameBytes.Length + 1;
            var Total = NameOffset + Data.Length;
            var Padded = (Total + 63) / 64 * 64;
            var Result = new byte[Padded];

            Encoding.ASCII.GetBytes("LARCHIVE").CopyTo(Result, 0);
            WriteBe32(Result, 8, (uint)Data.Length);
            WriteBe32(Result, 12, Type);
            WriteBe32(Result, 16, 0);
            WriteBe32(Result, 20, (uint)NameOffset);
            NameBytes.CopyTo(Result, 24);
            Data.CopyTo(Result, NameOffset);
            return Result;
        }

        private static void WriteBe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 24);
            Data[Offset + 1] = (byte)(Value >> 16);
            Data[Offset + 2] = (byte)(Value >> 8);
            Data[Offset + 3] = (byte)Value;
        }
    }
}
