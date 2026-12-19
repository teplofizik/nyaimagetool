using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsGoldshell;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class GoldshellTests
    {
        private static byte[] Pattern(int Length, params byte[] Prefix)
        {
            var Data = new byte[Length];
            for (var I = 0; I < Length; I++)
                Data[I] = (byte)((I * 31 + 13) & 0xFF);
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

        private static byte[] Pad512(byte[] Data)
        {
            var Size = ((Data.Length + 511) / 512) * 512;
            if (Size == Data.Length)
                return Data;
            var Result = new byte[Size];
            Buffer.BlockCopy(Data, 0, Result, 0, Data.Length);
            return Result;
        }

        private static byte[] BuildIus(out byte[] UbootPayload, out byte[] Kernel, out byte[] Rootfs)
        {
            var Uboot = new byte[0x200 + 0x120];
            Encoding.ASCII.GetBytes("+isi").CopyTo(Uboot, 0);
            WriteLe32(Uboot, 4, 3);
            WriteLe32(Uboot, 0x0C, 0x120);
            Encoding.ASCII.GetBytes("uboot0").CopyTo(Uboot, 0x40);
            UbootPayload = Pattern(0x120, (byte)0x12, 0, 0, 0xEA);
            Buffer.BlockCopy(UbootPayload, 0, Uboot, 0x200, UbootPayload.Length);

            Kernel = new byte[0x100];
            Kernel[0] = 0x27; Kernel[1] = 0x05; Kernel[2] = 0x19; Kernel[3] = 0x56;
            Kernel[30] = 2;
            Encoding.ASCII.GetBytes("Linux-test").CopyTo(Kernel, 32);
            for (var I = 64; I < Kernel.Length; I++)
                Kernel[I] = (byte)(I * 7);

            Rootfs = Pattern(0x140, (byte)'h', (byte)'s', (byte)'q', (byte)'s');
            var Script = Encoding.ASCII.GetBytes("items.start\nboard.hwid TEST\n");

            var RawSizes = new[] { Uboot.Length, Kernel.Length, Rootfs.Length, Script.Length };
            var S0 = Pad512(Uboot);
            var S1 = Pad512(Kernel);
            var S2 = Pad512(Rootfs);
            var S3 = Pad512(Script);
            var Sections = new[] { S0, S1, S2, S3 };
            const int FirstOffset = 0x200;
            var DataStart = FirstOffset;
            var Offsets = new int[Sections.Length];
            for (var I = 0; I < Sections.Length; I++)
            {
                Offsets[I] = DataStart;
                DataStart += Sections[I].Length;
            }

            var Image = new byte[DataStart];
            Encoding.ASCII.GetBytes("+ius").CopyTo(Image, 0);
            WriteLe32(Image, 4, 2);
            Encoding.ASCII.GetBytes("9.9.9\0").CopyTo(Image, 0x10);
            WriteLe32(Image, 0x1C, (uint)Sections.Length);
            for (var I = 0; I < Sections.Length; I++)
            {
                var Pos = 0x20 + I * 16;
                WriteLe32(Image, Pos, 0x82000000u | (uint)(Offsets[I] / 0x200));
                WriteLe32(Image, Pos + 4, (uint)I);
                WriteLe32(Image, Pos + 8, 0x40000);
                WriteLe32(Image, Pos + 12, (uint)RawSizes[I]);
                Buffer.BlockCopy(Sections[I], 0, Image, Offsets[I], Sections[I].Length);
            }
            return Image;
        }

        private static byte[] BuildTarEntry(string Name, byte[] Data)
        {
            var Header = new byte[512];
            Encoding.ASCII.GetBytes(Name).CopyTo(Header, 0);
            Encoding.ASCII.GetBytes("0000644\0").CopyTo(Header, 100);
            Encoding.ASCII.GetBytes("0000000\0").CopyTo(Header, 108);
            Encoding.ASCII.GetBytes("0000000\0").CopyTo(Header, 116);
            Encoding.ASCII.GetBytes(Convert.ToString(Data.Length, 8).PadLeft(11, '0') + "\0").CopyTo(Header, 124);
            Header[156] = (byte)'0';
            Encoding.ASCII.GetBytes("ustar\0").CopyTo(Header, 257);
            Encoding.ASCII.GetBytes("00").CopyTo(Header, 263);
            var Padded = Pad512(Data);
            var Result = new byte[512 + Padded.Length];
            Buffer.BlockCopy(Header, 0, Result, 0, 512);
            Buffer.BlockCopy(Data, 0, Result, 512, Data.Length);
            return Result;
        }

        private static byte[] BuildCpb(byte[] Ius, byte[] Sig, out byte[] Trailer)
        {
            using (var TarStream = new MemoryStream())
            {
                var A = BuildTarEntry("firmware.ius", Ius);
                var B = BuildTarEntry("firmware.ius.sig", Sig);
                TarStream.Write(A, 0, A.Length);
                TarStream.Write(B, 0, B.Length);
                TarStream.Write(new byte[1024], 0, 1024);
                var Tar = TarStream.ToArray();

                byte[] GzipBytes;
                using (var Output = new MemoryStream())
                {
                    using (var Gz = new GZipStream(Output, CompressionLevel.Optimal, true))
                        Gz.Write(Tar, 0, Tar.Length);
                    GzipBytes = Output.ToArray();
                }

                Trailer = Pattern(0x11F, (byte)0xAA);
                var Image = new byte[0x200 + GzipBytes.Length + Trailer.Length];
                Encoding.ASCII.GetBytes("firmware-MCB_TEST.tgz").CopyTo(Image, 0);
                WriteLe32(Image, 0x80, (uint)GzipBytes.Length);
                Buffer.BlockCopy(GzipBytes, 0, Image, 0x200, GzipBytes.Length);
                Buffer.BlockCopy(Trailer, 0, Image, 0x200 + GzipBytes.Length, Trailer.Length);
                return Image;
            }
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
        public void Ius_Synthetic_RoundTrip_And_Plugin()
        {
            var Image = BuildIus(out var UbootPayload, out var Kernel, out var Rootfs);
            var Parsed = GoldshellFirmwareImage.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Equal(GoldshellFirmwareImage.FormatKind.Ius, Parsed.Kind);
            Assert.Equal("9.9.9", Parsed.Version);
            Assert.Equal(4, Parsed.Sections.Length);
            Assert.Equal(new[] { "uboot0", "kernel", "rootfs.squashfs", "boot.script" },
                Parsed.Sections.Select(S => S.Name).ToArray());
            Assert.Equal(UbootPayload.Length, Parsed.Sections[0].Size);
            Assert.Equal(Kernel.Length, Parsed.Sections[1].Size);
            Assert.Equal(Rootfs.Length, Parsed.Sections[2].Size);

            var Plugin = new NyaFsGoldshellPlugin();
            var Children = Plugin.GetImages(new ImageData(Image));
            Assert.Equal(4, Children.Length);
            Assert.Equal(UbootPayload, Children[0].Open().Materialize());
            Assert.Equal(Kernel, Children[1].Open().Materialize());
            Assert.Equal(Rootfs, Children[2].Open().Materialize());
            Assert.StartsWith("items.start", Encoding.ASCII.GetString(Children[3].Open().Materialize()));

            var Node = Inspect("firmware.ius", Image, Plugin);
            Assert.Equal("goldshell", Node.Format);
            Assert.Equal(4, Node.Children.Count);
        }

        [Fact]
        public void Cpb_Synthetic_RoundTrip_And_Plugin()
        {
            var Ius = BuildIus(out _, out _, out _);
            var Sig = Pattern(512, (byte)'S');
            var Image = BuildCpb(Ius, Sig, out var Trailer);
            var Parsed = GoldshellFirmwareImage.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Equal(GoldshellFirmwareImage.FormatKind.Cpb, Parsed.Kind);
            Assert.Equal("firmware-MCB_TEST.tgz", Parsed.FileName);
            Assert.Equal(0x11F, Parsed.TrailerSize);

            var Plugin = new NyaFsGoldshellPlugin();
            var Children = Plugin.GetImages(new ImageData(Image));
            Assert.Equal(2, Children.Length);
            Assert.Equal("firmware.ius", Children[0].Name);
            Assert.Equal(Ius, Children[0].Content);
            Assert.Equal("firmware.ius.sig", Children[1].Name);
            Assert.Equal(Sig, Children[1].Content);

            var Node = Inspect("firmware.cpb", Image, Plugin);
            Assert.Equal("goldshell", Node.Format);
            Assert.Equal(2, Node.Children.Count);
            Assert.Equal("firmware.ius", Node.Children[0].Name);
            Assert.Equal(512, Node.Children[1].Size);
            Assert.Null(GoldshellFirmwareImage.TryParse(new byte[0x100]));
        }

        [Fact]
        public void Goldshell_Real_Samples_IfAvailable()
        {
            var MiniDogePath = Sample("goldshell-minidoge.cpb");
            if (MiniDogePath != null)
            {
                var Raw = File.ReadAllBytes(MiniDogePath);
                var Parsed = GoldshellFirmwareImage.TryParse(Raw);
                Assert.NotNull(Parsed);
                Assert.Equal(GoldshellFirmwareImage.FormatKind.Cpb, Parsed.Kind);
                Assert.Equal("firmware-MCB_V5_4.tgz", Parsed.FileName);
                Assert.Equal(22892257, Parsed.GzipSize);
                Assert.Equal(287, Parsed.TrailerSize);
                var Children = new NyaFsGoldshellPlugin().GetImages(new ImageData(Raw));
                Assert.Equal(2, Children.Length);
                Assert.Equal("firmware.ius", Children[0].Name);
                Assert.Equal(44574208, Children[0].Content.Length);
                var Ius = GoldshellFirmwareImage.TryParse(Children[0].Content);
                Assert.NotNull(Ius);
                Assert.Equal(GoldshellFirmwareImage.FormatKind.Ius, Ius.Kind);
                Assert.Equal("2.2.7", Ius.Version);
                Assert.Equal(8, Ius.Sections.Length);
                Assert.Contains(Ius.Sections, S => S.Kind == "uImage" && S.Size > 1000000);
                Assert.Contains(Ius.Sections, S => S.Kind == "isi");
            }

            var KaBoxPath = Sample("goldshell-kabox.cpb");
            if (KaBoxPath != null)
            {
                var Raw = File.ReadAllBytes(KaBoxPath);
                var Parsed = GoldshellFirmwareImage.TryParse(Raw);
                Assert.NotNull(Parsed);
                Assert.Equal(GoldshellFirmwareImage.FormatKind.Cpb, Parsed.Kind);
                Assert.Equal("firmware-MCB_V6_3_5.tgz", Parsed.FileName);
                Assert.Equal(0xEB9926, Parsed.GzipSize);
                Assert.Equal(1754, Parsed.TrailerSize);
                var Children = new NyaFsGoldshellPlugin().GetImages(new ImageData(Raw));
                Assert.Equal(2, Children.Length);
                var Ius = GoldshellFirmwareImage.TryParse(Children[0].Content);
                Assert.NotNull(Ius);
                Assert.Equal("2.2.9", Ius.Version);
                Assert.Equal(6, Ius.Sections.Length);
                Assert.Contains(Ius.Sections, S => S.Name == "rootfs.squashfs" && S.Kind == "squashfs");
            }
        }
    }
}
