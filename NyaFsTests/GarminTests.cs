using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsGarmin;
using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class GarminTests
    {
        private static byte[] Pattern(int Length, params byte[] Prefix)
        {
            var Data = new byte[Length];
            for (var I = 0; I < Length; I++)
                Data[I] = (byte)((I * 41 + 17) & 0xFF);
            Buffer.BlockCopy(Prefix, 0, Data, 0, Math.Min(Prefix.Length, Length));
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

        private static void WriteRecord(MemoryStream Stream, ushort Id, byte[] Data)
        {
            var Header = new byte[4];
            WriteLe16(Header, 0, Id);
            WriteLe16(Header, 2, (ushort)Data.Length);
            Stream.Write(Header, 0, 4);
            Stream.Write(Data, 0, Data.Length);
        }

        private static void WriteRgnRecord(MemoryStream Stream, byte Type, byte[] Data)
        {
            var Header = new byte[5];
            WriteLe32(Header, 0, (uint)Data.Length);
            Header[4] = Type;
            Stream.Write(Header, 0, 5);
            Stream.Write(Data, 0, Data.Length);
        }

        private static byte[] BuildGcd(byte[] Payload, byte XorKey = 0x5A)
        {
            using (var Stream = new MemoryStream())
            {
                Stream.Write(Encoding.ASCII.GetBytes("GARMIN"), 0, 6);
                Stream.Write(new byte[] { 0x64, 0x00 }, 0, 2);
                WriteRecord(Stream, 1, new byte[] { 0 });
                WriteRecord(Stream, 2, new byte[4]);
                WriteRecord(Stream, 3, Convert.FromHexString("10d45c1304450d1441"));
                WriteRecord(Stream, 5, Encoding.UTF8.GetBytes("Copyright test"));

                var Types = new byte[8];
                WriteLe16(Types, 0, 0x000A); // u8 id 10: xor key
                WriteLe16(Types, 2, 0x100A); // u16 id 10: firmware id
                WriteLe16(Types, 4, 0x2015); // u32 id 21: firmware length
                WriteLe16(Types, 6, 0x5003); // end
                WriteRecord(Stream, 6, Types);

                var Desc = new byte[7];
                Desc[0] = XorKey;
                WriteLe16(Desc, 1, 0x1234);
                WriteLe32(Desc, 3, (uint)Payload.Length);
                WriteRecord(Stream, 7, Desc);

                var Mid = Payload.Length / 2;
                var Cipher1 = Payload.Take(Mid).Select(B => (byte)(B ^ XorKey)).ToArray();
                var Cipher2 = Payload.Skip(Mid).Select(B => (byte)(B ^ XorKey)).ToArray();
                WriteRecord(Stream, 0x1234, Cipher1);
                WriteRecord(Stream, 0x1234, Cipher2);
                WriteRecord(Stream, 0xFFFF, Array.Empty<byte>());
                return Stream.ToArray();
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
        public void Gcd_Synthetic_RoundTrip_And_Plugin()
        {
            var Payload = Pattern(0x321, (byte)'G', (byte)'C', (byte)'D');
            var Image = BuildGcd(Payload);

            var Parsed = GarminFirmwareImage.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Equal(100, Parsed.FormatVersion);
            Assert.Single(Parsed.Blocks);
            Assert.Equal(0x1234, Parsed.Blocks[0].Id);
            Assert.Equal(Payload.Length, Parsed.Blocks[0].Size);
            Assert.Equal(0x5A, Parsed.Blocks[0].XorKey);
            Assert.Equal("Copyright test", Parsed.Texts[0]);
            Assert.Equal(Payload, Parsed.ReadBlock(new ImageData(Image), Parsed.Blocks[0]));

            var Plugin = new NyaFsGarminPlugin();
            var Children = Plugin.GetImages(new ImageData(Image));
            Assert.Single(Children);
            Assert.Equal("fw_0x1234.bin", Children[0].Name);
            Assert.Equal(Payload, Children[0].Content);

            var Node = Inspect("firmware.gcd", Image, Plugin);
            Assert.Equal("garmin-gcd", Node.Format);
            Assert.Single(Node.Children);
            Assert.Null(GarminFirmwareImage.TryParse(new byte[0x20]));
        }

        [Fact]
        public void Rgn_Synthetic_RoundTrip_And_Plugin()
        {
            using (var Stream = new MemoryStream())
            {
                var Head = new byte[6];
                Encoding.ASCII.GetBytes("KpGr").CopyTo(Head, 0);
                WriteLe16(Head, 4, 100);
                Stream.Write(Head, 0, 6);
                WriteRgnRecord(Stream, (byte)'D', new byte[] { 100, 0 });
                var App = new byte[2 + 4 + 1 + 11 + 1 + 9];
                WriteLe16(App, 0, 200);
                Encoding.ASCII.GetBytes("SQA\0Oct 25 1999\012:00:00\0").CopyTo(App, 2);
                WriteRgnRecord(Stream, (byte)'A', App);
                var Payload = Pattern(0x180, (byte)'R', (byte)'G', (byte)'N');
                var Region = new byte[10 + Payload.Length];
                WriteLe16(Region, 0, 14);
                WriteLe32(Region, 2, 0);
                WriteLe32(Region, 6, (uint)Payload.Length);
                Buffer.BlockCopy(Payload, 0, Region, 10, Payload.Length);
                WriteRgnRecord(Stream, (byte)'R', Region);
                var Image = Stream.ToArray();

                var Parsed = GarminRgnImage.TryParse(Image);
                Assert.NotNull(Parsed);
                Assert.Equal(100, Parsed.FormatVersion);
                Assert.Equal(200, Parsed.AppVersion);
                Assert.Equal("SQA", Parsed.Builder);
                Assert.Single(Parsed.Regions);
                Assert.Equal(14, Parsed.Regions[0].Id);
                Assert.Equal(Payload.Length, Parsed.Regions[0].Size);

                var Plugin = new NyaFsGarminRgnPlugin();
                var Children = Plugin.GetImages(new ImageData(Image));
                Assert.Single(Children);
                Assert.Equal("region14_fw_all.bin", Children[0].Name);
                Assert.Equal(Payload, Children[0].Open().Materialize());
                var Node = Inspect("firmware.rgn", Image, Plugin);
                Assert.Equal("garmin-rgn", Node.Format);
                Assert.Single(Node.Children);
                Assert.Null(GarminRgnImage.TryParse(new byte[0x20]));
            }
        }

        [Fact]
        public void Rgn_Real_Sample_IfAvailable()
        {
            var PathName = Sample("garmin-d2rgn.rgn");
            if (PathName == null)
                return;
            var Raw = File.ReadAllBytes(PathName);
            var Parsed = GarminRgnImage.TryParse(Raw);
            Assert.NotNull(Parsed);
            Assert.Equal(200, Parsed.AppVersion);
            Assert.Equal("SQA", Parsed.Builder);
            Assert.Single(Parsed.Regions);
            Assert.Equal(14, Parsed.Regions[0].Id);
            Assert.Equal(2093116, Parsed.Regions[0].Size);
            var Plugin = new NyaFsGarminRgnPlugin();
            var Children = Plugin.GetImages(new ImageData(Raw));
            Assert.Single(Children);
            var NestedBytes = Children[0].Open().Materialize();
            var Nested = GarminRgnImage.TryParse(NestedBytes);
            Assert.NotNull(Nested);
            Assert.Single(Nested.Regions);
            Assert.Equal(14, Nested.Regions[0].Id);
            Assert.Equal(2093056, Nested.Regions[0].Size);
            var Inner = Nested.Regions[0];
            Assert.Equal(new byte[] { 0x4F, 0xF0, 0x00, 0x00, 0x4F, 0xF0, 0x00, 0x01 },
                NestedBytes.Skip((int)Inner.Offset).Take(8).ToArray());
        }

        [Fact]
        public void Gcd_Real_Samples_IfAvailable()
        {
            var SensorPath = Sample("garmin-sensorhub.gcd");
            if (SensorPath != null)
            {
                var Raw = File.ReadAllBytes(SensorPath);
                var Parsed = GarminFirmwareImage.TryParse(Raw);
                Assert.NotNull(Parsed);
                Assert.Equal(2, Parsed.Blocks.Length);
                Assert.Equal(0x0401, Parsed.Blocks[0].Id);
                Assert.Equal(3792, Parsed.Blocks[0].Size);
                Assert.Equal(0x0401, Parsed.Blocks[1].Id);
                Assert.Equal(134128, Parsed.Blocks[1].Size);
                var Data = Parsed.ReadBlock(new ImageData(Raw), Parsed.Blocks[0]);
                Assert.Equal(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xF0, 0x00, 0x01, 0x0C }, Data.Take(8).ToArray());
            }

            var F5Path = Sample("garmin-f5x.gcd");
            if (F5Path != null)
            {
                var Raw = File.ReadAllBytes(F5Path);
                var Parsed = GarminFirmwareImage.TryParse(Raw);
                Assert.NotNull(Parsed);
                Assert.Equal(3, Parsed.Blocks.Length);
                Assert.Equal(new ushort[] { 0x052B, 0x0505, 0x02BD },
                    Parsed.Blocks.Select(B => B.Id).ToArray());
                Assert.Equal(new long[] { 24576, 93952, 8302848 },
                    Parsed.Blocks.Select(B => B.Size).ToArray());
                var Main = Parsed.ReadBlock(new ImageData(Raw), Parsed.Blocks[2]);
                Assert.Equal(new byte[] { 0x72, 0xB6, 0x4F, 0xF0, 0x00, 0x00, 0x80, 0xF3 },
                    Main.Take(8).ToArray());
                var Children = new NyaFsGarminPlugin().GetImages(new ImageData(Raw));
                Assert.Equal(3, Children.Length);
                Assert.Equal("fw2_0x02bd.bin", Children[2].Name);
                Assert.Equal(8302848, Children[2].Size);
            }

            var GupPath = Sample("garmin-gup2820.gcd");
            if (GupPath != null)
            {
                var Parsed = GarminFirmwareImage.TryParse(File.ReadAllBytes(GupPath));
                Assert.NotNull(Parsed);
                Assert.NotEmpty(Parsed.Blocks);
                var Plugin = new NyaFsGarminPlugin();
                var Children = Plugin.GetImages(new ImageData(File.ReadAllBytes(GupPath)));
                Assert.Equal(Parsed.Blocks.Length, Children.Length);
            }
        }
    }
}
