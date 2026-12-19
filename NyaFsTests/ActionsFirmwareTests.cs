using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsActions;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class ActionsFirmwareTests
    {
        private static byte[] Pattern(int Length, byte Seed = 0x31)
        {
            var Data = new byte[Length];
            byte State = Seed;
            for (int I = 0; I < Length; I++)
            {
                State = (byte)(State * 37 + 17);
                Data[I] = State;
            }
            return Data;
        }

        private static void WriteLe16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        private static void WriteLe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static uint Sum32(byte[] Data, int Offset, int Length)
        {
            uint Sum = 0;
            for (int I = 0; I + 4 <= Length; I += 4)
                Sum += (uint)(Data[Offset + I] | (Data[Offset + I + 1] << 8) |
                              (Data[Offset + I + 2] << 16) | (Data[Offset + I + 3] << 24));
            return Sum;
        }

        private static ushort Sum16(byte[] Data, int Offset, int Length)
        {
            ushort Sum = 0;
            for (int I = 0; I + 2 <= Length; I += 2)
                Sum = unchecked((ushort)(Sum + (ushort)(Data[Offset + I] | (Data[Offset + I + 1] << 8))));
            return Sum;
        }

        private static void WriteLfiEntry(byte[] Lfi, int Index, string Name, uint Sector, uint Length, uint Checksum)
        {
            int Pos = 0x200 + Index * 0x20;
            string[] Parts = Name.Split('.');
            string BaseName = Parts[0].PadRight(8, ' ').Substring(0, 8);
            string Ext = (Parts.Length > 1 ? Parts[1] : "").PadRight(3, ' ').Substring(0, 3);
            Encoding.ASCII.GetBytes(BaseName).CopyTo(Lfi, Pos);
            Encoding.ASCII.GetBytes(Ext).CopyTo(Lfi, Pos + 8);
            WriteLe32(Lfi, Pos + 0x10, Sector);
            WriteLe32(Lfi, Pos + 0x14, Length);
            WriteLe32(Lfi, Pos + 0x1C, Checksum);
        }

        private static byte[] BuildLfi(byte[] Payload, string Version, bool NewVariant, string FileName = "TEST.BIN", byte Seed = 0x31)
        {
            const int DataStart = 0x2000;
            int Length = DataStart + Math.Max(0x200, ((Payload.Length + 0x1FF) & ~0x1FF));
            // Add room for the directory checksum area even for tiny LFI images.
            if (Length < 0x2000) Length = 0x2000;
            var Lfi = new byte[Length];
            Lfi[0] = 0x55;
            Lfi[1] = 0xAA;
            Lfi[2] = NewVariant ? (byte)0xF0 : (byte)0xF2;
            Lfi[3] = 0x0F;
            Encoding.ASCII.GetBytes(Version).CopyTo(Lfi, 4);
            if (!NewVariant)
                WriteLe32(Lfi, 0x18, 0x11011DE1u);

            Buffer.BlockCopy(Payload, 0, Lfi, DataStart, Payload.Length);
            WriteLfiEntry(Lfi, 0, FileName, 0x10, (uint)Payload.Length, Sum32(Payload, 0, Payload.Length));

            uint DirSum = Sum32(Lfi, 0x200, 0x1E00);
            if (NewVariant)
            {
                WriteLe32(Lfi, 0x10, DirSum);
                WriteLe16(Lfi, 0x1FE, Sum16(Lfi, 0, 0x1FE));
            }
            else
            {
                WriteLe32(Lfi, 0x1C, DirSum);
            }
            return Lfi;
        }

        private static byte[] BuildEzTool(byte[] FirmSection, byte[] ExtraSection)
        {
            int TableEnd = 0x40 + 2 * 0x20;
            int ExtraOffset = 0x100;
            int FirmOffset = 0x400;
            int Total = FirmOffset + FirmSection.Length;
            var Data = new byte[Total];

            Encoding.ASCII.GetBytes("ActionsFirmware\0").CopyTo(Data, 0);
            Encoding.ASCII.GetBytes("EZToolVer:v1.06\0").CopyTo(Data, 0x10);
            Encoding.ASCII.GetBytes("CHECKSUM\0").CopyTo(Data, 0x20);
            WriteLe32(Data, 0x30, 0x40);
            WriteLe32(Data, 0x34, (uint)(Total - 0x40));
            WriteLe32(Data, 0x38, 0);

            Encoding.ASCII.GetBytes("ADECadfus\0").CopyTo(Data, 0x40);
            WriteLe32(Data, 0x50, (uint)ExtraOffset);
            WriteLe32(Data, 0x54, (uint)ExtraSection.Length);
            WriteLe32(Data, 0x58, 0);
            WriteLe32(Data, 0x5C, 0);
            Buffer.BlockCopy(ExtraSection, 0, Data, ExtraOffset, ExtraSection.Length);

            Encoding.ASCII.GetBytes("FIRM\0").CopyTo(Data, 0x60);
            WriteLe32(Data, 0x70, (uint)FirmOffset);
            WriteLe32(Data, 0x74, (uint)(FirmSection.Length + 0x100)); // alternate size field
            WriteLe32(Data, 0x78, (uint)FirmSection.Length);
            WriteLe32(Data, 0x7C, 0);
            Buffer.BlockCopy(FirmSection, 0, Data, FirmOffset, FirmSection.Length);
            WriteLe32(Data, 0x3C, Sum32(Data, 0x40, Total - 0x40));

            return Data;
        }

        private static byte[] BuildFwu(byte[] Payload, uint BlockSize = 512, byte Version = 0x0E, byte Variant = 0xD0)
        {
            var Data = new byte[BlockSize + Payload.Length];
            ActionsFwuImage.Signature.CopyTo(Data, 0);
            WriteLe32(Data, 0x10, (uint)Payload.Length);
            WriteLe32(Data, 0x14, BlockSize);
            Data[0x18] = Version;
            Data[0x19] = Variant;
            for (int I = 0; I < 16; I++)
                Data[0x1A + I] = (byte)(0xA0 + I);
            Buffer.BlockCopy(Payload, 0, Data, (int)BlockSize, Payload.Length);
            return Data;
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

        private static ImageNode Inspect(string Name, byte[] Data, params CompositeImagePlugin[] Plugins)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            foreach (var Plugin in Plugins)
                Proc.Plugins.Load(Plugin);
            return new ImageInspector(Proc.Plugins).Inspect(Name, Data, Name);
        }

        private static Dictionary<string, string> Options(CompositeImagePlugin Plugin, byte[] Data) =>
            Plugin.ReadOptions(new ImageData(Data)).ToDictionary(X => X.Key, X => X.Value);

        [Fact]
        public void EzTool_FirmSection_And_Lfi_Are_Parsed()
        {
            var Payload = Pattern(0x400, 0x42);
            var Lfi = BuildLfi(Payload, "0000.0000.201", false, "PHOTO.APP", 0x42);
            var Data = BuildEzTool(Lfi, Pattern(0x40, 0x11));

            var Ez = ActionsFirmwareImage.TryParse(Data);
            Assert.NotNull(Ez);
            Assert.True(Ez.Correct);
            Assert.Equal("v1.06", Ez.EzToolVersion);
            Assert.Equal(2, Ez.Sections.Length);
            Assert.Equal("ADECadfus", Ez.Sections[0].Name);
            Assert.Equal("FIRM", Ez.Sections[1].Name);
            Assert.Equal(0x400, Ez.Sections[1].Offset);
            Assert.Equal(Lfi.Length, Ez.Sections[1].Size);
            Assert.True(Ez.ChecksumValid);

            var EzPlugin = new NyaFsActionsFirmwarePlugin();
            var LfiPlugin = new NyaFsActionsLfiPlugin();
            Assert.True(EzPlugin.DetectImage(new ImageData(Data)));
            Assert.True(LfiPlugin.DetectImage(new ImageData(Lfi)));

            var Sig = LfiPlugin.GetImages(new ImageData(Lfi));
            Assert.Single(Sig);
            Assert.Equal("PHOTO.APP", Sig[0].Name);
            Assert.Equal(Payload, Sig[0].Open().Materialize());

            var Opt = Options(LfiPlugin, Lfi);
            Assert.Equal("0000.0000.201", Opt["version"]);
            Assert.Equal("f2", Opt["variant"]);
            Assert.Equal("1", Opt["files"]);
            Assert.Equal("0x" + Sum32(Lfi, 0x200, 0x1E00).ToString("x8"), Opt["dir-checksum"]);

            var Node = Inspect("AMAMUPUP.bin", Data, EzPlugin, LfiPlugin);
            Assert.Equal("actions-firmware", Node.Format);
            Assert.Contains("EZTool", Node.Description);
            Assert.Equal(2, Node.Children.Count);
            var FirmNode = Node.Children.Single(C => C.Name == "FIRM.bin");
            Assert.Equal("lfi", FirmNode.Format);
            Assert.Single(FirmNode.Children);
            Assert.Equal("PHOTO.APP", FirmNode.Children[0].Name);
            Assert.NotNull(FirmNode.Children[0].Source);
            Assert.Equal(Payload, FirmNode.Children[0].Source.Materialize());

            var EzOpt = Options(EzPlugin, Data);
            Assert.Equal("v1.06", EzOpt["ez-tool"]);
            Assert.Equal("2", EzOpt["sections"]);
            Assert.Contains("name=FIRM", EzOpt["section1"]);
        }

        [Fact]
        public void Lfi_New_Variant_F0_Is_Parsed_And_Checked()
        {
            var Payload = Pattern(0x200, 0x55);
            var Lfi = BuildLfi(Payload, "1.101.56", true, "HELLO.TXT", 0x55);

            var Parsed = ActionsLfiImage.TryParse(Lfi);
            Assert.NotNull(Parsed);
            Assert.Equal("f0", Parsed.Variant);
            Assert.Equal("1.101.56", Parsed.Version);
            Assert.True(Parsed.DirectoryChecksumValid);
            Assert.True(Parsed.HeadChecksumValid);
            Assert.Single(Parsed.Files);
            Assert.True(Parsed.Files[0].ChecksumValid);

            var Plugin = new NyaFsActionsLfiPlugin();
            var Opt = Options(Plugin, Lfi);
            Assert.Equal("f0", Opt["variant"]);
            Assert.Equal("ok", Opt["head-checksum"]);

            // Corrupt the header checksum only: still readable, reported as bad.
            var BadHead = (byte[])Lfi.Clone();
            BadHead[0x1FE] ^= 0xFF;
            var ParsedBadHead = ActionsLfiImage.TryParse(BadHead);
            Assert.NotNull(ParsedBadHead);
            Assert.False(ParsedBadHead.HeadChecksumValid);

            // Corrupt a directory byte: directory checksum fails and the image is rejected.
            var BadDir = (byte[])Lfi.Clone();
            BadDir[0x200] ^= 0x01;
            Assert.Null(ActionsLfiImage.TryParse(BadDir));

            // Corrupt a file byte: checksum fails and the image is rejected.
            var BadFile = (byte[])Lfi.Clone();
            BadFile[0x2000] ^= 0x01;
            Assert.Null(ActionsLfiImage.TryParse(BadFile));
        }

        [Fact]
        public void EzTool_Bad_Checksum_And_Truncation_Are_Rejected()
        {
            var Lfi = BuildLfi(Pattern(0x200), "0000.0000.201", false);
            var Data = BuildEzTool(Lfi, Pattern(0x40));

            var Plugin = new NyaFsActionsFirmwarePlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));

            var Bad = (byte[])Data.Clone();
            Bad[0x100] ^= 0x01;
            Assert.Null(ActionsFirmwareImage.TryParse(Bad));
            Assert.False(Plugin.DetectImage(new ImageData(Bad)));

            Assert.Null(ActionsFirmwareImage.TryParse(Data.Take(Data.Length - 4).ToArray()));
            Assert.Null(ActionsFirmwareImage.TryParse(new byte[0x40]));
        }

        [Fact]
        public void Fwu_Header_Is_Parsed_And_Plugin_Reports_Metadata()
        {
            var Body = Pattern(0x400, 0x77);
            var Data = BuildFwu(Body, 512, 0x0E, 0xD0);

            var Fwu = ActionsFwuImage.TryParse(Data);
            Assert.NotNull(Fwu);
            Assert.Equal(0x400u, Fwu.FirmwareSize);
            Assert.Equal(512u, Fwu.BlockSize);
            Assert.Equal(2u, Fwu.Blocks);
            Assert.Equal(0x0E, Fwu.Version);
            Assert.Equal("ATJ213x v2", Fwu.CryptoVariant);
            Assert.Equal(0, Fwu.TrailingBytes);

            var Plugin = new NyaFsActionsFwuPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            Assert.Empty(Plugin.GetImages(new ImageData(Data)));
            var Opt = Options(Plugin, Data);
            Assert.Equal("0x0e", Opt["version"]);
            Assert.Equal("2", Opt["blocks"]);
            Assert.Equal("0x400", Opt["fw-size"]);
            Assert.Contains("Actions FWU", Plugin.ReadDescription(new ImageData(Data)));

            var BadSig = (byte[])Data.Clone();
            BadSig[0] ^= 0xFF;
            Assert.Null(ActionsFwuImage.TryParse(BadSig));

            var BadSize = (byte[])Data.Clone();
            WriteLe32(BadSize, 0x10, 0x300);
            Assert.Null(ActionsFwuImage.TryParse(BadSize));
        }

        [Fact]
        public void Real_Micca_PhotoFrame_Samples_IfAvailable()
        {
            var EzPath = Sample("micca-m1503zm-AMAMUPUP.bin");
            if (EzPath != null)
            {
                var Raw = File.ReadAllBytes(EzPath);
                var Ez = ActionsFirmwareImage.TryParse(Raw);
                Assert.NotNull(Ez);
                Assert.Equal("v1.06", Ez.EzToolVersion);
                Assert.Equal(7, Ez.Sections.Length);
                Assert.Equal(0xC7C60934u, Ez.StoredChecksum);
                var FirmSec = Ez.Sections.Single(S => S.Name == "FIRM");
                Assert.Equal(0x14800, FirmSec.Offset);
                Assert.Equal(0x2DA800, FirmSec.Size);

                var Node = Inspect("AMAMUPUP.bin", Raw,
                    new NyaFsActionsFirmwarePlugin(), new NyaFsActionsLfiPlugin());
                Assert.Equal("actions-firmware", Node.Format);
                Assert.Equal(7, Node.Children.Count);
                var FirmNode = Node.Children.Single(C => C.Name == "FIRM.bin");
                Assert.Equal("lfi", FirmNode.Format);
                Assert.Equal("0000.0000.201", FirmNode.Options["version"]);
                Assert.Equal("f2", FirmNode.Options["variant"]);
                Assert.Equal(89, FirmNode.Children.Count);
                Assert.Contains(FirmNode.Children, C => C.Name == "PHOTO.APP");
                Assert.Contains(FirmNode.Children, C => C.Name == "CALENDAR.APP");
                Assert.Contains(FirmNode.Children, C => C.Name == "UPGRADE.DRV");
                Assert.Equal(0x2DA800, FirmNode.Size);
            }

            var FwuPath = Sample("micca-n7-fwimage.upg");
            if (FwuPath != null)
            {
                var Raw = File.ReadAllBytes(FwuPath);
                var Fwu = ActionsFwuImage.TryParse(Raw);
                Assert.NotNull(Fwu);
                Assert.Equal(0x7Eu, Fwu.Version);
                Assert.Equal(0x61DC00u, Fwu.FirmwareSize);
                Assert.Equal(512u, Fwu.BlockSize);
                Assert.Equal(12526u, Fwu.Blocks);
                Assert.Equal("ATJ227X/ATJ2127 v3", Fwu.CryptoVariant);
                var Node = Inspect("fwimage.upg", Raw, new NyaFsActionsFwuPlugin());
                Assert.Equal("actions-fwu", Node.Format);
                Assert.Contains("FWU", Node.Description);
                Assert.Empty(Node.Children);
            }
        }
    }
}
