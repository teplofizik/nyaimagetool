using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsDLink;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class HikvisionTests
    {
        private static byte[] Pattern(int Length, params byte[] Prefix)
        {
            var Data = new byte[Length];
            for (var I = 0; I < Length; I++)
                Data[I] = (byte)((I * 37 + 11) & 0xFF);
            Buffer.BlockCopy(Prefix, 0, Data, 0, Math.Min(Prefix.Length, Length));
            return Data;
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

        private static void XorEncode(byte[] Data)
        {
            for (var I = 0; I < Data.Length; I++)
                Data[I] ^= HikvisionFirmwareImage.KeyXor[(I + (I >> 4)) & 0xF];
        }

        private static void WriteEntry(byte[] Header, int Pos, string Name, uint Offset, uint Length, uint Checksum)
        {
            var NameBytes = Encoding.ASCII.GetBytes(Name);
            Array.Clear(Header, Pos, 32);
            Buffer.BlockCopy(NameBytes, 0, Header, Pos, Math.Min(NameBytes.Length, 32));
            WriteLe32(Header, Pos + 32, Offset);
            WriteLe32(Header, Pos + 36, Length);
            WriteLe32(Header, Pos + 40, Checksum);
        }

        private static byte[] BuildSwkhSection(params (string Name, byte[] Data, uint Checksum)[] Entries)
        {
            var Plain = BuildSwkhSectionPlain(Entries);
            var HeaderLen = (int)ReadLe32(Plain, 8);
            var Head = EncodeXor(Plain.AsSpan(0, HeaderLen).ToArray());
            Buffer.BlockCopy(Head, 0, Plain, 0, HeaderLen);
            return Plain;
        }

        private static byte[] BuildHkws(params (string Name, byte[] Data, uint Checksum)[] Entries) =>
            BuildSwkhSection(Entries);

        private static byte[] BuildHk20(params byte[][] Sections)
        {
            const int OuterLen = 0x6C;
            var Total = OuterLen + Sections.Sum(S => S.Length);
            var Image = new byte[Total];
            Encoding.ASCII.GetBytes("02KH").CopyTo(Image, 0);
            WriteLe32(Image, 8, OuterLen);
            WriteLe32(Image, 12, 0);
            WriteLe32(Image, 16, (uint)Total);
            WriteLe32(Image, 20, (uint)Sections.Length);
            var Pos = OuterLen;
            foreach (var Sec in Sections)
            {
                Buffer.BlockCopy(Sec, 0, Image, Pos, Sec.Length);
                Pos += Sec.Length;
            }
            var Head = Image.AsSpan(0, OuterLen).ToArray();
            XorEncode(Head);
            Buffer.BlockCopy(Head, 0, Image, 0, OuterLen);
            return Image;
        }

        private static byte[] BuildSwkhSectionPlain(params (string Name, byte[] Data, uint Checksum)[] Entries)
        {
            var HeaderLen = 0x40 + Entries.Length * 44;
            var Total = HeaderLen + Entries.Sum(E => E.Data.Length);
            var Section = new byte[Total];
            Encoding.ASCII.GetBytes("SWKH").CopyTo(Section, 0);
            WriteLe32(Section, 8, (uint)HeaderLen);
            WriteLe32(Section, 12, (uint)Entries.Length);
            WriteLe32(Section, 16, 2);
            var Pos = HeaderLen;
            for (var I = 0; I < Entries.Length; I++)
            {
                WriteEntry(Section, 0x40 + I * 44, Entries[I].Name, (uint)Pos, (uint)Entries[I].Data.Length, Entries[I].Checksum);
                Buffer.BlockCopy(Entries[I].Data, 0, Section, Pos, Entries[I].Data.Length);
                Pos += Entries[I].Data.Length;
            }
            return Section;
        }

        private static byte[] EncodeXor(byte[] Plain)
        {
            var Encoded = Plain.ToArray();
            for (var I = 0; I < Encoded.Length; I++)
                Encoded[I] ^= HikvisionFirmwareImage.KeyXor[(I + (I >> 4)) & 0xF];
            return Encoded;
        }

        private static byte[] AesEcbEncryptPadded(byte[] Data, byte[] Key)
        {
            var PaddedLength = (Data.Length + 15) & ~15;
            var Input = new byte[PaddedLength];
            Buffer.BlockCopy(Data, 0, Input, 0, Data.Length);
            using (var Cipher = Aes.Create())
            {
                Cipher.KeySize = 256;
                Cipher.Mode = CipherMode.ECB;
                Cipher.Padding = PaddingMode.None;
                Cipher.Key = Key;
                using (var Enc = Cipher.CreateEncryptor())
                    return Enc.TransformFinalBlock(Input, 0, PaddedLength);
            }
        }

        private static readonly byte[] R6HeaderSeed = Convert.FromHexString("b64ec50866c49b757f1b2726a3755f2252abdfe9fbbb151e247d0d806ae425db");
        private static readonly byte[] R6FileSeed = Convert.FromHexString("bddc070b81fc4e47d03a7ed04c5b58d072e7215d4ad4634754b2e5b68732bd37");

        private static byte[] BuildHk20Hk30(byte[] HeaderSeed, byte[] FileSeed, params (string Name, byte[] Data, uint Checksum)[] Entries)
        {
            const int OuterLen = 0x6C;
            const int HeadLen = 16;
            var BodySize = 0x200;
            var Table = new byte[BodySize];
            var RelPos = HeadLen + BodySize;
            var PayloadCiphers = new List<byte[]>();
            for (var I = 0; I < Entries.Length; I++)
            {
                var Pos = 0xF0 + I * 0x40;
                if (Pos + 0x2C > BodySize)
                    throw new InvalidOperationException("HK30 table too small");
                WriteEntry(Table, Pos, Entries[I].Name, (uint)RelPos, (uint)Entries[I].Data.Length, Entries[I].Checksum);
                var Cipher = AesEcbEncryptPadded(Entries[I].Data, HikvisionFirmwareImage.GenAesKey(FileSeed));
                PayloadCiphers.Add(Cipher);
                RelPos += Cipher.Length;
            }

            var BodyCipher = AesEcbEncryptPadded(Table, HikvisionFirmwareImage.GenAesKey(HeaderSeed));
            var SecHead = new byte[HeadLen];
            Encoding.ASCII.GetBytes("03KH").CopyTo(SecHead, 0);
            WriteLe32(SecHead, 8, (uint)BodySize);
            XorEncode(SecHead);

            var Total = OuterLen + HeadLen + BodyCipher.Length + PayloadCiphers.Sum(P => P.Length);
            var Image = new byte[Total];
            Encoding.ASCII.GetBytes("02KH").CopyTo(Image, 0);
            WriteLe32(Image, 8, OuterLen);
            WriteLe32(Image, 12, 0);
            WriteLe32(Image, 16, (uint)Total);
            WriteLe32(Image, 20, 1);
            var OuterHead = EncodeXor(Image.AsSpan(0, OuterLen).ToArray());
            Buffer.BlockCopy(OuterHead, 0, Image, 0, OuterLen);

            Buffer.BlockCopy(SecHead, 0, Image, OuterLen, HeadLen);
            var Cursor = OuterLen + HeadLen;
            Buffer.BlockCopy(BodyCipher, 0, Image, Cursor, BodyCipher.Length);
            Cursor += BodyCipher.Length;
            foreach (var Payload in PayloadCiphers)
            {
                Buffer.BlockCopy(Payload, 0, Image, Cursor, Payload.Length);
                Cursor += Payload.Length;
            }
            return Image;
        }

        private static ImageNode Inspect(string Name, byte[] Data, CompositeImagePlugin Plugin)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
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

        [Fact]
        public void Hkws_Xor_RoundTrip_And_Plugin()
        {
            var Data1 = Pattern(0x123, (byte)'K', (byte)'E', (byte)'R');
            var Data2 = Pattern(0x77, (byte)'R', (byte)'O', (byte)'O', (byte)'T');
            var Image = BuildHkws(
                ("uImage", Data1, 0x11223344u),
                ("rootfs.img", Data2, 0x55667788u));

            var Parsed = HikvisionFirmwareImage.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Equal("HKWS", Parsed.Layout);
            Assert.False(Parsed.Encrypted);
            Assert.Equal(2, Parsed.Files.Length);
            Assert.Equal("uImage", Parsed.Files[0].Name);
            Assert.Equal(Data1.Length, Parsed.Files[0].Size);
            Assert.Equal(0x11223344u, Parsed.Files[0].Checksum);
            Assert.Equal("rootfs.img", Parsed.Files[1].Name);
            Assert.Equal(Data2.Length, Parsed.Files[1].Size);

            var Plugin = new NyaFsHikvisionPlugin();
            var Children = Plugin.GetImages(new ImageData(Image));
            Assert.Equal(2, Children.Length);
            Assert.Equal("uImage", Children[0].Name);
            Assert.Equal(Data1, Children[0].Open().Materialize());
            Assert.Equal("rootfs.img", Children[1].Name);
            Assert.Equal(Data2, Children[1].Open().Materialize());

            var Node = Inspect("digicap.dav", Image, Plugin);
            Assert.Equal("hikvision", Node.Format);
            Assert.Equal(2, Node.Children.Count);
            Assert.Equal("uImage", Node.Children[0].Name);
            Assert.Equal(Data1.Length, Node.Children[0].Size);

            var Bad = (byte[])Image.Clone();
            Bad[0] ^= 0xFF;
            Assert.Null(HikvisionFirmwareImage.TryParse(Bad));
            Assert.Null(HikvisionFirmwareImage.TryParse(new byte[0x80]));
            Assert.Null(HikvisionFirmwareImage.TryParse(new byte[0]));
        }

        [Fact]
        public void Hk20_Nested_Swkh_RoundTrip_And_Plugin()
        {
            var Kernel = Pattern(0x400, (byte)'U', (byte)'I');
            var Rootfs = Pattern(0x900, (byte)'S', (byte)'Q');
            var Config1 = Pattern(0x60, (byte)'C', (byte)'F');
            var Firmware = Pattern(0x500, (byte)'T', (byte)'A');
            var Config2 = Pattern(0x30, (byte)'C', (byte)'G');

            var Section1 = BuildSwkhSection(
                ("_cfgUpgSecPls", Config1, 0x1001u),
                ("uImage", Kernel, 0x1002u),
                ("rootfs.img", Rootfs, 0x1003u));
            var Section2 = BuildSwkhSection(
                ("_cfgUpgSecPls", Config2, 0x2001u),
                ("firmware.tar.gz", Firmware, 0x2002u));
            var Image = BuildHk20(Section1, Section2);

            var Parsed = HikvisionFirmwareImage.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Equal("HK20+HKWS", Parsed.Layout);
            Assert.False(Parsed.Encrypted);
            Assert.Equal(2, Parsed.Sections.Length);
            Assert.Equal(3, Parsed.Sections[0].FileCount);
            Assert.Equal(2, Parsed.Sections[1].FileCount);
            Assert.Equal(5, Parsed.Files.Length);
            Assert.Equal(new[] { "_cfgUpgSecPls", "uImage", "rootfs.img", "_cfgUpgSecPls", "firmware.tar.gz" },
                Parsed.Files.Select(F => F.Name).ToArray());

            var Plugin = new NyaFsHikvisionPlugin();
            var Children = Plugin.GetImages(new ImageData(Image));
            Assert.Equal(5, Children.Length);
            Assert.Equal(new[] { "_cfgUpgSecPls", "uImage", "rootfs.img", "_cfgUpgSecPls_2", "firmware.tar.gz" },
                Children.Select(C => C.Name).ToArray());
            Assert.Equal(Config1, Children[0].Open().Materialize());
            Assert.Equal(Kernel, Children[1].Open().Materialize());
            Assert.Equal(Rootfs, Children[2].Open().Materialize());
            Assert.Equal(Config2, Children[3].Open().Materialize());
            Assert.Equal(Firmware, Children[4].Open().Materialize());

            var Node = Inspect("hik-nc512.dav", Image, Plugin);
            Assert.Equal("hikvision", Node.Format);
            Assert.Equal(5, Node.Children.Count);
            Assert.Contains("HK20+HKWS", Node.Description ?? "");
        }

        [Fact]
        public void Hk30_Aes_PublicSeed_RoundTrip_And_Plugin()
        {
            var UImage = Pattern(300, (byte)'U', (byte)'I', (byte)'M');
            var Rootfs = Pattern(17, (byte)'R', (byte)'F');
            var Image = BuildHk20Hk30(R6HeaderSeed, R6FileSeed,
                ("uImage", UImage, 0xCAFEBABEu),
                ("rootfs.img", Rootfs, 0x12345678u));

            var Parsed = HikvisionFirmwareImage.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Equal("HK20+HK30", Parsed.Layout);
            Assert.True(Parsed.Encrypted);
            Assert.Equal("R6", Parsed.Platform);
            Assert.Single(Parsed.Sections);
            Assert.Equal("HK30", Parsed.Sections[0].Kind);
            Assert.Equal(2, Parsed.Files.Length);
            Assert.Equal("uImage", Parsed.Files[0].Name);
            Assert.Equal(UImage.Length, Parsed.Files[0].Size);
            Assert.True(Parsed.Files[0].Encrypted);

            var Plugin = new NyaFsHikvisionPlugin();
            var Children = Plugin.GetImages(new ImageData(Image));
            Assert.Equal(2, Children.Length);
            Assert.Equal(UImage, Children[0].Content);
            Assert.Equal(Rootfs, Children[1].Content);

            var Node = Inspect("hk30.dav", Image, Plugin);
            Assert.Equal("hikvision", Node.Format);
            Assert.Equal(2, Node.Children.Count);
            Assert.Equal(UImage.Length, Node.Children[0].Size);
            Assert.Equal(Rootfs.Length, Node.Children[1].Size);

            // Unknown platform seed -> metadata only, no files.
            var UnknownSeed = Enumerable.Repeat((byte)0x5A, 32).ToArray();
            var Locked = BuildHk20Hk30(UnknownSeed, UnknownSeed, ("uImage", UImage, 1u));
            var LockedParsed = HikvisionFirmwareImage.TryParse(Locked);
            Assert.NotNull(LockedParsed);
            Assert.Equal("HK20+HK30", LockedParsed.Layout);
            Assert.True(LockedParsed.Encrypted);
            Assert.Null(LockedParsed.Platform);
            Assert.Empty(LockedParsed.Files);
            Assert.Single(LockedParsed.Sections);
            Assert.Contains("unavailable", new NyaFsHikvisionPlugin().ReadDescription(new ImageData(Locked)) ?? "");
        }

        [Fact]
        public void Hkws_RealSamples_IfAvailable()
        {
            var Np302 = Sample("hik-np302-510.dav");
            if (Np302 != null)
            {
                var Parsed = HikvisionFirmwareImage.TryParse(File.ReadAllBytes(Np302));
                Assert.NotNull(Parsed);
                Assert.Equal("HKWS", Parsed.Layout);
                Assert.Equal(25, Parsed.Files.Length);
                var HImage = Parsed.Files.First(F => F.Name == "hImage");
                Assert.Equal(0x48c, HImage.Offset);
                Assert.Equal(5068452, HImage.Size);
                Assert.Equal(0x200aa6eau, HImage.Checksum);
                Assert.Contains(Parsed.Files, F => F.Name == "initrun.sh");
            }

            var K74 = Sample("hik-k74-3498.dav");
            if (K74 != null)
            {
                var Parsed = HikvisionFirmwareImage.TryParse(File.ReadAllBytes(K74));
                Assert.NotNull(Parsed);
                Assert.Equal("HKWS", Parsed.Layout);
                Assert.Equal(7, Parsed.Files.Length);
                var UImage = Parsed.Files.First(F => F.Name == "uImage");
                Assert.Equal(372, UImage.Offset);
                Assert.Equal(3528472, UImage.Size);
                Assert.Equal("custom_logo.tar.gz", Parsed.Files.Last().Name);
                Assert.Equal(136, Parsed.Files.Last().Size);
            }

            var V3496 = Sample("hik-v3496.dav");
            if (V3496 != null)
            {
                var Parsed = HikvisionFirmwareImage.TryParse(File.ReadAllBytes(V3496));
                Assert.NotNull(Parsed);
                Assert.Equal("HKWS", Parsed.Layout);
                Assert.Single(Parsed.Files);
                Assert.Equal("cramfs.img", Parsed.Files[0].Name);
                Assert.Equal(108, Parsed.Files[0].Offset);
                Assert.Equal(15015936, Parsed.Files[0].Size);
            }
        }

        [Fact]
        public void Hk20_RealSamples_IfAvailable()
        {
            var Nc512 = Sample("hik-nc512-545.dav");
            if (Nc512 != null)
            {
                var Parsed = HikvisionFirmwareImage.TryParse(File.ReadAllBytes(Nc512));
                Assert.NotNull(Parsed);
                Assert.Equal("HK20+HKWS", Parsed.Layout);
                Assert.False(Parsed.Encrypted);
                Assert.Equal(2, Parsed.Sections.Length);
                Assert.Equal(6, Parsed.Files.Length);
                var Rootfs = Parsed.Files.First(F => F.Name == "rootfs.img");
                Assert.Equal(0x20e578, Rootfs.Offset);
                Assert.Equal(1593079, Rootfs.Size);
                var Firmware = Parsed.Files.First(F => F.Name == "firmware.tar.gz");
                Assert.Equal(0x393663, Firmware.Offset);
                Assert.Equal(19384265, Firmware.Size);
                Assert.Equal(2, Parsed.Files.Count(F => F.Name == "_cfgUpgSecPls"));
            }

            foreach (var Name in new[] { "hik-nc214-5582.dav", "hik-nc212-5592.dav" })
            {
                var Path = Sample(Name);
                if (Path == null)
                    continue;
                var Parsed = HikvisionFirmwareImage.TryParse(File.ReadAllBytes(Path));
                Assert.NotNull(Parsed);
                Assert.Equal("HK20+HK30", Parsed.Layout);
                Assert.True(Parsed.Encrypted);
                Assert.Null(Parsed.Platform);
                Assert.Empty(Parsed.Files);
                Assert.Single(Parsed.Sections);
                Assert.Equal("HK30", Parsed.Sections[0].Kind);
            }
        }
    }
}
