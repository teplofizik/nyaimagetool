using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsDLink;
using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class DLinkCameraWrappersTests
    {
        private static byte[] Pattern(int Length, params byte[] Prefix)
        {
            var Data = new byte[Length];
            for (var I = 0; I < Length; I++)
                Data[I] = (byte)((I * 37 + 13) & 0xFF);
            Buffer.BlockCopy(Prefix, 0, Data, 0, Prefix.Length);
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

        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static ImageNode Inspect(string Name, byte[] Data, params CompositeImagePlugin[] Plugins)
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
                var Full = System.IO.Path.Combine(Root, "private", "vendor-raw", Name);
                if (File.Exists(Full))
                    return Full;
            }
            return null;
        }

        [Fact]
        public void Vernam_RoundTrip_And_Plugin()
        {
            var SectionA = Pattern(0x120, (byte)'A', (byte)'U', (byte)'T', (byte)'O');
            var SectionB = Pattern(0x220, (byte)'J', (byte)'F', (byte)'F', (byte)'S');
            var Decoded = new byte[128 + SectionA.Length + SectionB.Length];

            WriteLe16(Decoded, 0, 0xA55A);
            Decoded[2] = 2; // mtd
            Decoded[3] = 0; // AUTO
            WriteLe32(Decoded, 4, (uint)SectionA.Length);
            WriteLe32(Decoded, 8, 3); // flash offset in 0x4000 units
            Buffer.BlockCopy(SectionA, 0, Decoded, 128, SectionA.Length);

            WriteLe16(Decoded, 64, 0xA55A);
            Decoded[64 + 2] = 6;
            Decoded[64 + 3] = 1; // JFFS2
            WriteLe32(Decoded, 64 + 4, (uint)SectionB.Length);
            WriteLe32(Decoded, 64 + 8, 5);
            Buffer.BlockCopy(SectionB, 0, Decoded, 128 + SectionA.Length, SectionB.Length);

            var Encrypted = DLinkVernamImage.Encode(Decoded, 0x1234, 0x4321, 0xBEEF, 2);
            var Parsed = DLinkVernamImage.TryParse(Encrypted);
            Assert.NotNull(Parsed);
            Assert.Equal(0x1234, Parsed.MachineCode);
            Assert.Equal(0x4321, Parsed.Scramble);
            Assert.Equal(0xBEEF, Parsed.Checksum);
            Assert.Equal(2, Parsed.Sections.Length);
            Assert.Equal(2, Parsed.Sections[0].Mtd);
            Assert.Equal("AUTO", Parsed.Sections[0].TypeName);
            Assert.Equal(SectionA, Parsed.Sections[0].Data);
            Assert.Equal(6, Parsed.Sections[1].Mtd);
            Assert.Equal("JFFS2", Parsed.Sections[1].TypeName);
            Assert.Equal(SectionB, Parsed.Sections[1].Data);

            var Node = Inspect("dcs.bin", Encrypted, new NyaFsDLinkVernamPlugin());
            Assert.Equal("dlink-vernam", Node.Format);
            Assert.Equal(2, Node.Children.Count);
            Assert.Equal("mtd2", Node.Children[0].Name);
            Assert.Equal("mtd6", Node.Children[1].Name);
            Assert.Equal(SectionA.Length, Node.Children[0].Size);
            Assert.Equal(SectionB.Length, Node.Children[1].Size);

            var Bad = (byte[])Encrypted.Clone();
            Bad[16] ^= 0xFF; // corrupt the first decoded section header word
            Assert.Null(DLinkVernamImage.TryParse(Bad));
            Assert.Null(DLinkVernamImage.TryParse(new byte[0x100]));
        }

        [Fact]
        public void Vernam_Real_Dcs2130_If_Available()
        {
            var Path = Sample("dcs2130-vernam.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Parsed = DLinkVernamImage.TryParse(Data);
            Assert.NotNull(Parsed);
            Assert.Equal(0x2021, Parsed.MachineCode);
            Assert.Equal(0x645C, Parsed.Scramble);
            Assert.Equal(0xF3DF, Parsed.Checksum);
            Assert.Equal(4, Parsed.Sections.Length);
            Assert.Equal(new[] { 0, 3, 6, 7 }, Parsed.Sections.Select(S => S.Mtd).ToArray());
            Assert.Equal(new[] { "AUTO", "AUTO", "JFFS2", "JFFS2" },
                Parsed.Sections.Select(S => S.TypeName).ToArray());
            Assert.Equal(new uint[] { 16384, 1980416, 3483648, 7875584 },
                Parsed.Sections.Select(S => S.Size).ToArray());
            Assert.Equal(0x110 - 0x10, Parsed.Sections.Length * DLinkVernamImage.SectionHeaderSize);

            var Node = Inspect("DCS-2130.bin", Data, new NyaFsDLinkVernamPlugin());
            Assert.Equal("dlink-vernam", Node.Format);
            Assert.Equal(4, Node.Children.Count);
            Assert.Equal("mtd6", Node.Children[2].Name);
            Assert.Equal(3483648, Node.Children[2].Size);
        }

        private static byte[] EncryptAppro(byte[] Plain, int MachineCode)
        {
            var Words = Plain.Length / 2;
            var Input = new byte[(Words + 1) * 2];
            var Prev = (ushort)0x1234;
            WriteLe16(Input, 0, Prev);
            var Crypt = MachineCode & 0xFFFF;
            for (var I = 0; I < Words; I++)
            {
                var P = (ushort)(Plain[I * 2] | (Plain[I * 2 + 1] << 8));
                var Next = (ushort)(P ^ Crypt ^ Prev);
                WriteLe16(Input, (I + 1) * 2, Next);
                Crypt = ((Crypt & 1) != 0) ? ((Crypt >> 1) | 0x8000) : (Crypt >> 1);
                Prev = Next;
            }
            return Input;
        }

        [Fact]
        public void ApproB2x_RoundTrip_And_Plugin()
        {
            const int MachineCode = 0x3300;
            var Kernel = Pattern(0x120, (byte)'K');
            var Rootfs = Pattern(0x220, (byte)'R');
            const int HeaderSize = ApproB2xImage.GlobalSize + 2 * ApproB2xImage.SectionEntrySize;
            var Plain = new byte[HeaderSize + Kernel.Length + Rootfs.Length];
            WriteLe32(Plain, 0, 2);
            WriteLe32(Plain, 4, 0x80000000);
            WriteLe16(Plain, 8, 0x1234);
            WriteLe16(Plain, 10, (ushort)MachineCode);
            WriteLe32(Plain, 12, 0);

            var Pos = ApproB2xImage.GlobalSize;
            WriteLe32(Plain, Pos, (uint)HeaderSize);
            WriteLe32(Plain, Pos + 4, 0x1000);
            WriteLe32(Plain, Pos + 8, (uint)Kernel.Length);
            Plain[Pos + 12] = 1;
            Plain[Pos + 13] = 2;
            Encoding.ASCII.GetBytes("kernel").CopyTo(Plain, Pos + 16);

            Pos += ApproB2xImage.SectionEntrySize;
            WriteLe32(Plain, Pos, (uint)(HeaderSize + Kernel.Length));
            WriteLe32(Plain, Pos + 4, 0x2000);
            WriteLe32(Plain, Pos + 8, (uint)Rootfs.Length);
            Plain[Pos + 12] = 2;
            Plain[Pos + 13] = 0;
            Encoding.ASCII.GetBytes("rootfs.tar.gz").CopyTo(Plain, Pos + 16);

            Buffer.BlockCopy(Kernel, 0, Plain, HeaderSize, Kernel.Length);
            Buffer.BlockCopy(Rootfs, 0, Plain, HeaderSize + Kernel.Length, Rootfs.Length);

            var Encrypted = EncryptAppro(Plain, MachineCode);
            var Parsed = ApproB2xImage.TryParse(Encrypted);
            Assert.NotNull(Parsed);
            Assert.Equal("DNR-202L", Parsed.Model);
            Assert.Equal(MachineCode, Parsed.MachineCode);
            Assert.Equal(2, Parsed.Sections.Length);
            Assert.Equal("kernel", Parsed.Sections[0].FileName);
            Assert.Equal(Kernel, Parsed.Sections[0].Data);
            Assert.Equal("rootfs.tar.gz", Parsed.Sections[1].FileName);
            Assert.Equal(Rootfs, Parsed.Sections[1].Data);

            var Node = Inspect("DNR-202L.bin", Encrypted, new NyaFsApproB2xPlugin());
            Assert.Equal("appro-b2x", Node.Format);
            Assert.Equal(2, Node.Children.Count);
            Assert.Equal("kernel", Node.Children[0].Name);
            Assert.Equal("rootfs.tar.gz", Node.Children[1].Name);
            Assert.Equal(Kernel.Length, Node.Children[0].Size);

            var Bad = (byte[])Encrypted.Clone();
            Bad[0] ^= 0xFF;
            Assert.Null(ApproB2xImage.TryParse(Bad));
            Assert.Null(ApproB2xImage.TryParse(new byte[0x100]));
        }

        private static int IndexOf(byte[] Data, byte[] Needle)
        {
            for (var I = 0; I + Needle.Length <= Data.Length; I++)
            {
                var Match = true;
                for (var J = 0; J < Needle.Length; J++)
                    if (Data[I + J] != Needle[J])
                    {
                        Match = false;
                        break;
                    }
                if (Match)
                    return I;
            }
            return -1;
        }

        private static byte[] Swap32(byte[] Data)
        {
            var Result = new byte[Data.Length];
            for (var I = 0; I + 3 < Data.Length; I += 4)
            {
                Result[I] = Data[I + 3];
                Result[I + 1] = Data[I + 2];
                Result[I + 2] = Data[I + 1];
                Result[I + 3] = Data[I];
            }
            for (var I = Data.Length - (Data.Length % 4); I < Data.Length; I++)
                Result[I] = Data[I];
            return Result;
        }

        private static byte[] BuildAlphaWrapper(string Script, byte[] RawPayload)
        {
            var Header = Encoding.ASCII.GetBytes(Script + "=== Firmware Boundary ===\n");
            var Result = new byte[Header.Length + 0x400 + RawPayload.Length];
            Buffer.BlockCopy(Header, 0, Result, 0, Header.Length);
            Buffer.BlockCopy(RawPayload, 0, Result, Header.Length + 0x400, RawPayload.Length);
            return Result;
        }

        [Fact]
        public void AlphaWrapper_Byteswap_RoundTrip()
        {
            var Decoded = Pattern(0x200);
            Encoding.ASCII.GetBytes("MGZ").CopyTo(Decoded, 0);
            Decoded[3] = 0x80;
            Encoding.ASCII.GetBytes("zImage").CopyTo(Decoded, 16);
            var Raw = Swap32(Decoded);
            var Script = "#!/bin/sh\nVENDOR=\"AlphaNetworks\"\nHWBOARD=\"dcs942\"\nHWVERSION=\"1.0\"\n";
            var Image = BuildAlphaWrapper(Script, Raw);

            var Parsed = AlphaFirmwareImage.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Equal("byteswap32", Parsed.Transform);
            Assert.Equal("AlphaNetworks", Parsed.Vendor);
            Assert.Equal("dcs942", Parsed.HwBoard);
            Assert.Equal(Decoded, Parsed.Decoded);

            var Node = Inspect("dcs942.bin", Image, new NyaFsAlphaFirmwarePlugin());
            Assert.Equal("alpha-fwscript", Node.Format);
            Assert.Single(Node.Children);
            Assert.Equal("firmware", Node.Children[0].Name);
            Assert.Equal(Decoded.Length, Node.Children[0].Size);

            var Bad = (byte[])Image.Clone();
            var Marker = Encoding.ASCII.GetBytes("Firmware Boundary");
            var MarkerIndex = IndexOf(Bad, Marker);
            Assert.True(MarkerIndex > 0);
            Bad[MarkerIndex] ^= 0xFF;
            Assert.Null(AlphaFirmwareImage.TryParse(Bad));
            Assert.Null(AlphaFirmwareImage.TryParse(Image.Take(512).ToArray()));
        }

        [Fact]
        public void AlphaWrapper_Invert_RoundTrip()
        {
            var Decoded = Pattern(0x200);
            Decoded[0x40] = 0x45;
            Decoded[0x41] = 0x3D;
            Decoded[0x42] = 0xCD;
            Decoded[0x43] = 0x28;
            var Raw = Decoded.Select(B => (byte)~B).ToArray();
            var Script = "#!/bin/sh\nVENDOR=\"D-Link\"\nHWBOARD=\"dcs5605\"\nHWVERSION=\"1.0\"\n";
            var Image = BuildAlphaWrapper(Script, Raw);

            var Parsed = AlphaFirmwareImage.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Equal("invert", Parsed.Transform);
            Assert.Equal("D-Link", Parsed.Vendor);
            Assert.Equal("dcs5605", Parsed.HwBoard);
            Assert.Equal(Decoded, Parsed.Decoded);

            var Node = Inspect("dcs5605.bin", Image, new NyaFsAlphaFirmwarePlugin());
            Assert.Equal("alpha-fwscript", Node.Format);
            Assert.Single(Node.Children);
            Assert.Equal(Decoded.Length, Node.Children[0].Size);
        }
        [Fact]
        public void AlphaWrapper_Real_Samples_If_Available()
        {
            var Dcs942 = Sample("dcs942l-alpha.bin");
            if (Dcs942 != null)
            {
                var Parsed = AlphaFirmwareImage.TryParse(File.ReadAllBytes(Dcs942));
                Assert.NotNull(Parsed);
                Assert.Equal("byteswap32", Parsed.Transform);
                Assert.Equal("Alphanetworks", Parsed.Vendor);
                Assert.Equal("dcs942", Parsed.HwBoard);
                Assert.Equal(9860400, Parsed.Decoded.Length);
            }

            var Dcs5605 = Sample("dcs5605-alpha.bin");
            if (Dcs5605 != null)
            {
                var Parsed = AlphaFirmwareImage.TryParse(File.ReadAllBytes(Dcs5605));
                Assert.NotNull(Parsed);
                Assert.Equal("invert", Parsed.Transform);
                Assert.Equal("D-Link", Parsed.Vendor);
                Assert.Equal("dcs5605", Parsed.HwBoard);
                Assert.Equal(10878728, Parsed.Decoded.Length);
            }
        }

    }
}
