using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAmbaRomfs;
using NyaFsAmbarella;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class AmbaFirmwareTests
    {
        private static byte[] Pattern(int Length, byte Seed = 0x71)
        {
            var Data = new byte[Length];
            byte State = Seed;
            for (int I = 0; I < Length; I++)
            {
                State = (byte)(State * 53 + 11);
                Data[I] = State;
            }
            return Data;
        }

        private static void WriteLe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static uint Le32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static byte[] BuildH22Romfs(params (string Name, byte[] Data)[] Files)
        {
            const int HeaderSize = 6144;
            int EntryEnd = 8 + Files.Length * AmbaRomfsImage.H22EntrySize;
            int Cursor = Math.Max(HeaderSize, (EntryEnd + 2047) & ~2047);
            var Offsets = new int[Files.Length];
            for (int I = 0; I < Files.Length; I++)
            {
                Offsets[I] = Cursor;
                Cursor = (Cursor + Files[I].Data.Length + 2047) & ~2047;
            }

            var Result = new byte[Cursor];
            WriteLe32(Result, 0, AmbaRomfsImage.HeaderMagic);
            WriteLe32(Result, 4, (uint)Files.Length);
            for (int I = 0; I < Files.Length; I++)
            {
                int Base = 8 + I * AmbaRomfsImage.H22EntrySize;
                var Name = Encoding.ASCII.GetBytes(Files[I].Name);
                Buffer.BlockCopy(Name, 0, Result, Base, Math.Min(Name.Length, AmbaRomfsImage.H22NameSize));
                WriteLe32(Result, Base + 64, (uint)Files[I].Data.Length);
                WriteLe32(Result, Base + 68, (uint)Offsets[I]);
                WriteLe32(Result, Base + 72, AmbaRomfsImage.Crc32(Files[I].Data, 0, Files[I].Data.Length));
                Buffer.BlockCopy(Files[I].Data, 0, Result, Offsets[I], Files[I].Data.Length);
            }
            return Result;
        }

        private static byte[] BuildSection(byte[] Payload, uint Load = 0, uint Version = 0x01010000, uint Stamp = 0x007B3CAC)
        {
            var Result = new byte[256 + Payload.Length];
            WriteLe32(Result, 0x00, AmbaRomfsImage.Crc32(Payload, 0, Payload.Length));
            WriteLe32(Result, 0x04, Version);
            WriteLe32(Result, 0x08, Stamp);
            WriteLe32(Result, 0x0C, (uint)Payload.Length);
            WriteLe32(Result, 0x10, Load);
            WriteLe32(Result, 0x14, 0x2097D400u);
            WriteLe32(Result, 0x18, AmbaFirmwareImage.SectionMagic);
            WriteLe32(Result, 0x1C, 0);
            Buffer.BlockCopy(Payload, 0, Result, 256, Payload.Length);
            return Result;
        }

        private static byte[] BuildAmbaFirmware(params (byte[] Payload, uint Load)[] Sections)
        {
            const int HeaderSize = 0x100;
            using (var Stream = new MemoryStream())
            {
                Stream.Write(new byte[HeaderSize], 0, HeaderSize);
                foreach (var Sec in Sections)
                    Stream.Write(BuildSection(Sec.Payload, Sec.Load), 0, 256 + Sec.Payload.Length);
                var Data = Stream.ToArray();
                WriteLe32(Data, 0x20, AmbaFirmwareImage.OuterMagic);
                WriteLe32(Data, 0x24, AmbaRomfsImage.Crc32(Data, HeaderSize, Data.Length - HeaderSize));
                return Data;
            }
        }

        private static ImageNode Inspect(string Name, byte[] Data, params NyaPlugin[] Plugins)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            foreach (var Plugin in Plugins)
                Proc.Plugins.Load(Plugin);
            return new ImageInspector(Proc.Plugins).Inspect(Name, Data, Name);
        }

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
                var Full = Path.Combine(Root, "private", "vendor-raw", Name);
                if (File.Exists(Full))
                    return Full;
            }
            return null;
        }

        private static Dictionary<string, string> Options(CompositeImagePlugin Plugin, byte[] Data) =>
            Plugin.ReadOptions(new ImageData(Data)).ToDictionary(X => X.Key, X => X.Value);

        [Fact]
        public void AmbaFirmware_Parses_Sections_And_H22_Romfs()
        {
            var Romfs = BuildH22Romfs(
                ("orccode.bin", Encoding.ASCII.GetBytes("dsp-code")),
                ("tuning.bin", Pattern(0x80, 0x22)));
            var Raw = Pattern(0x40, 0x11);
            var Data = BuildAmbaFirmware((Romfs, 0), (Raw, 0x3C608000));

            var Fw = AmbaFirmwareImage.TryParse(Data);
            Assert.NotNull(Fw);
            Assert.Equal(0x100, Fw.HeaderSize);
            Assert.Equal(2, Fw.Sections.Length);
            Assert.Equal("Ambarella ROMFS", Fw.Sections[0].Kind);
            Assert.Equal("data", Fw.Sections[1].Kind);
            Assert.Equal(0x3C608000u, Fw.Sections[1].LoadAddress);
            Assert.True(Fw.Sections[0].CrcValid);
            Assert.True(Fw.Sections[1].CrcValid);

            var R = AmbaRomfsImage.TryParse(Romfs);
            Assert.NotNull(R);
            Assert.Equal("h22", R.Layout);
            Assert.Equal(2, R.Files.Length);
            Assert.True(R.Files[0].HasCrc);
            Assert.True(R.Files[0].CrcValid);
            Assert.True(R.Files[1].CrcValid);
            Assert.Equal("dsp-code", Encoding.ASCII.GetString(R.ReadFile("orccode.bin")));

            var Plugin = new NyaFsAmbarellaPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Children = Plugin.GetImages(new ImageData(Data));
            Assert.Equal(2, Children.Length);
            Assert.Equal("section0.bin", Children[0].Name);
            Assert.Equal(Romfs, Children[0].Open().Materialize());
            Assert.Equal(Raw, Children[1].Open().Materialize());

            var Opt = Options(Plugin, Data);
            Assert.Equal("ambarella-fw", Opt["format"]);
            Assert.Equal("0x100", Opt["header-size"]);
            Assert.Equal("2", Opt["sections"]);
            Assert.Contains("kind=Ambarella ROMFS", Opt["section0"]);

            var Node = Inspect("AmbaSysFW.bin", Data, Plugin, new AmbaRomfsFilesystemPlugin());
            Assert.Equal("ambarella-fw", Node.Format);
            Assert.Contains("Ambarella firmware", Node.Description);
            Assert.Equal(2, Node.Children.Count);
            Assert.Equal("ambarella-romfs", Node.Children[0].Format);
            Assert.Equal(Raw, Node.Children[1].Source.Materialize());
        }

        [Fact]
        public void AmbaFirmware_Rejects_Bad_Crc_And_Malformed_Chain()
        {
            var Data = BuildAmbaFirmware((Pattern(0x100), 0));
            Assert.NotNull(AmbaFirmwareImage.TryParse(Data));

            var BadFileCrc = (byte[])Data.Clone();
            BadFileCrc[0x180] ^= 0x01;
            Assert.Null(AmbaFirmwareImage.TryParse(BadFileCrc));
            Assert.False(new NyaFsAmbarellaPlugin().DetectImage(new ImageData(BadFileCrc)));

            // Corrupt payload byte and fix outer file CRC: section CRC must reject.
            var BadSectionCrc = (byte[])Data.Clone();
            BadSectionCrc[0x100 + 256] ^= 0x01;
            WriteLe32(BadSectionCrc, 0x24, AmbaRomfsImage.Crc32(BadSectionCrc, 0x100, BadSectionCrc.Length - 0x100));
            Assert.Null(AmbaFirmwareImage.TryParse(BadSectionCrc));

            var BadMagic = (byte[])Data.Clone();
            WriteLe32(BadMagic, 0x20, 0x12345678);
            Assert.Null(AmbaFirmwareImage.TryParse(BadMagic));

            Assert.Null(AmbaFirmwareImage.TryParse(Data.Take(Data.Length - 4).ToArray()));
            Assert.Null(AmbaFirmwareImage.TryParse(Pattern(0x200)));
        }

        [Fact]
        public void Real_SJCAM_H22_Samples_IfAvailable()
        {
            var Sj8Path = Sample("sjcam-sj8pro-rtw-1.5.2.bin");
            if (Sj8Path != null)
            {
                var Raw = File.ReadAllBytes(Sj8Path);
                var Fw = AmbaFirmwareImage.TryParse(Raw);
                Assert.NotNull(Fw);
                Assert.Equal(0x230, Fw.HeaderSize);
                Assert.Equal(0xF42E70F8u, Fw.FileCrcStored);
                Assert.Equal(5, Fw.Sections.Length);
                Assert.Equal("Ambarella ROMFS", Fw.Sections[1].Kind);
                Assert.Equal("Ambarella ROMFS", Fw.Sections[2].Kind);
                Assert.Equal("SquashFS", Fw.Sections[4].Kind);
                Assert.All(Fw.Sections, S => Assert.True(S.CrcValid));

                var Plugin = new NyaFsAmbarellaPlugin();
                var Children = Plugin.GetImages(new ImageData(Raw));
                Assert.Equal(5, Children.Length);
                var R1 = AmbaRomfsImage.TryParse(Children[1].Open().Materialize());
                Assert.NotNull(R1);
                Assert.Equal("h22", R1.Layout);
                Assert.Equal(3u, R1.FileCount);
                Assert.All(R1.Files, F => Assert.True(F.CrcValid));
                var R2 = AmbaRomfsImage.TryParse(Children[2].Open().Materialize());
                Assert.NotNull(R2);
                Assert.Equal("h22", R2.Layout);
                Assert.True(R2.FileCount > 50);
                Assert.All(R2.Files, F => Assert.True(F.CrcValid));
            }

            var Sj10Path = Sample("sjcam-sj10pro-rtl-1.1.8.bin");
            if (Sj10Path != null)
            {
                var Raw = File.ReadAllBytes(Sj10Path);
                var Fw = AmbaFirmwareImage.TryParse(Raw);
                Assert.NotNull(Fw);
                Assert.Equal(0x230, Fw.HeaderSize);
                Assert.Equal(0x808C08B4u, Fw.FileCrcStored);
                Assert.Equal(5, Fw.Sections.Length);
                var Plugin = new NyaFsAmbarellaPlugin();
                var Children = Plugin.GetImages(new ImageData(Raw));
                Assert.Equal(5, Children.Length);
                Assert.Equal("section1.bin", Children[1].Name);

                var R1 = AmbaRomfsImage.TryParse(Children[1].Open().Materialize());
                Assert.NotNull(R1);
                Assert.Equal("sj10", R1.Layout);
                Assert.Equal(3u, R1.FileCount);
                Assert.Equal(new[] { "orccode.bin", "orcme.bin", "default_binary.bin" },
                    R1.Files.Select(F => F.Name).ToArray());
                Assert.All(R1.Files, F => Assert.True(F.CrcValid));
                Assert.Equal(3008292, R1.Find("orccode.bin").Length);

                var R2 = AmbaRomfsImage.TryParse(Children[2].Open().Materialize());
                Assert.NotNull(R2);
                Assert.Equal("sj10", R2.Layout);
                Assert.Equal(55u, R2.FileCount);
                Assert.All(R2.Files, F => Assert.True(F.CrcValid));
                Assert.NotNull(R2.Find("bitmaps.bin"));

                var Node = Inspect("SJ10PRO_RTL_FWUPDATE_V1_1.bin", Raw, Plugin, new AmbaRomfsFilesystemPlugin());
                Assert.Equal("ambarella-fw", Node.Format);
                Assert.Equal("ambarella-romfs", Node.Children[1].Format);
                Assert.Equal("ambarella-romfs", Node.Children[2].Format);
                Assert.Equal("squashfs", Node.Children[4].Format);
            }
        }

        [Fact]
        public void Real_AmbaSysFW_Samples_IfAvailable()
        {
            var Path31 = Sample("ambarella-akaso-brave8-3.1.bin");
            if (Path31 != null)
            {
                var Raw = File.ReadAllBytes(Path31);
                var Fw = AmbaFirmwareImage.TryParse(Raw);
                Assert.NotNull(Fw);
                Assert.Equal(0x234, Fw.HeaderSize);
                Assert.Equal(0x03643A88u, Fw.FileCrcStored);
                Assert.Equal(6, Fw.Sections.Length);
                Assert.Equal(new long[] { 0x234, 0x1053914, 0x140CA14, 0x1C7CB14, 0x221FBB4, 0x2F4CCB4 },
                    Fw.Sections.Select(S => S.Offset).ToArray());
                Assert.Equal(new long[] { 0x10535E0, 0x3B9000, 0x870000, 0x5A2FA0, 0xD2D000, 0x5E5B },
                    Fw.Sections.Select(S => S.Size).ToArray());
                Assert.Equal(new[]
                {
                    "data", "Ambarella ROMFS", "Ambarella ROMFS", "data", "SquashFS", "DTB"
                }, Fw.Sections.Select(S => S.Kind).ToArray());
                Assert.All(Fw.Sections, S => Assert.True(S.CrcValid));

                var Plugin = new NyaFsAmbarellaPlugin();
                var Children = Plugin.GetImages(new ImageData(Raw));
                Assert.Equal(6, Children.Length);
                Assert.Equal("section1.bin", Children[1].Name);

                var R1 = AmbaRomfsImage.TryParse(Children[1].Open().Materialize());
                Assert.NotNull(R1);
                Assert.Equal("h22", R1.Layout);
                Assert.Equal(3u, R1.FileCount);
                Assert.Equal(new[] { "orccode.bin", "orcme.bin", "default_binary.bin" },
                    R1.Files.Select(F => F.Name).ToArray());
                Assert.All(R1.Files, F => Assert.True(F.CrcValid));
                Assert.Equal(3077036, R1.Find("orccode.bin").Length);

                var R2 = AmbaRomfsImage.TryParse(Children[2].Open().Materialize());
                Assert.NotNull(R2);
                Assert.Equal(92u, R2.FileCount);
                Assert.All(R2.Files, F => Assert.True(F.CrcValid));
                Assert.NotNull(R2.Find("fonts.ttf"));
            }

            var Path24 = Sample("ambarella-akaso-brave8-2.4.bin");
            if (Path24 != null)
            {
                var Raw = File.ReadAllBytes(Path24);
                var Fw = AmbaFirmwareImage.TryParse(Raw);
                Assert.NotNull(Fw);
                Assert.Equal(0x234, Fw.HeaderSize);
                Assert.Equal(0xD18AF76Bu, Fw.FileCrcStored);
                Assert.Equal(6, Fw.Sections.Length);
                Assert.Equal("Ambarella ROMFS", Fw.Sections[1].Kind);
                Assert.Equal("DTB", Fw.Sections[5].Kind);
            }
        }
    }
}
