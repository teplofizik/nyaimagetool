using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsLuxul;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class LxlTests
    {
        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static void WriteU16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        private static byte[] Build(byte[] Payload, List<(int Type, byte[] Data)> Blobs, uint Version = 3)
        {
            var Header = Version == 3 ? 44 : Version == 2 ? 36 : Version == 1 ? 32 : 12;
            var BlobSize = Blobs.Sum(B => 8 + B.Data.Length);
            var BlobsOffset = Header + Payload.Length;
            var Image = new byte[Header + Payload.Length + BlobSize];

            Buffer.BlockCopy(Encoding.ASCII.GetBytes("LXL#"), 0, Image, 0, 4);
            WriteU32(Image, 4, Version);
            WriteU32(Image, 8, (uint)Header);
            if (Version >= 1)
            {
                WriteU32(Image, 0x0C, 1);
                Buffer.BlockCopy(Encoding.ASCII.GetBytes("LX-TEST"), 0, Image, 0x10, 7);
            }
            if (Version >= 2)
            {
                Image[0x20] = 1;
                Image[0x21] = 2;
                Image[0x22] = 3;
                Image[0x23] = 4;
            }
            if (Version >= 3)
            {
                WriteU32(Image, 0x24, (uint)BlobsOffset);
                WriteU32(Image, 0x28, (uint)BlobSize);
            }

            Buffer.BlockCopy(Payload, 0, Image, Header, Payload.Length);

            var Position = BlobsOffset;
            foreach (var Blob in Blobs)
            {
                Image[Position] = (byte)'D';
                Image[Position + 1] = (byte)'#';
                WriteU16(Image, Position + 2, (ushort)Blob.Type);
                WriteU32(Image, Position + 4, (uint)Blob.Data.Length);
                Buffer.BlockCopy(Blob.Data, 0, Image, Position + 8, Blob.Data.Length);
                Position += 8 + Blob.Data.Length;
            }

            return Image;
        }

        private static ImageNode Inspect(byte[] Data)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsLxlPlugin());
            return new ImageInspector(Proc.Plugins).Inspect("fw.lxl", Data, "fw.lxl");
        }

        [Fact]
        public void Parses_Synthetic_V3()
        {
            var Payload = Enumerable.Range(0, 4096).Select(I => (byte)(I * 13)).ToArray();
            var Certificate = Encoding.ASCII.GetBytes("CERTIFICATE-DATA");
            var Signature = Encoding.ASCII.GetBytes("SIGNATURE");

            var Image = Build(Payload, new List<(int, byte[])>
            {
                (1, Certificate),
                (2, Signature)
            });

            var Firmware = LxlImage.TryParse(Image);
            Assert.NotNull(Firmware);
            Assert.Equal(3u, Firmware.Version);
            Assert.Equal(44, Firmware.HeaderLength);
            Assert.True(Firmware.IsLuxul);
            Assert.Equal("LX-TEST", Firmware.Board);
            Assert.Equal("1.2.3.4", $"{Firmware.Release[0]}.{Firmware.Release[1]}.{Firmware.Release[2]}.{Firmware.Release[3]}");
            Assert.Equal(Payload.Length, Firmware.PayloadSize);
            Assert.Equal(2, Firmware.Blobs.Length);
            Assert.Equal(1, Firmware.Blobs[0].Type);
            Assert.Equal(Certificate.Length, Firmware.Blobs[0].Length);

            var Node = Inspect(Image);
            Assert.Equal("lxl", Node.Format);
            Assert.Equal(3, Node.Children.Count);
            Assert.Equal("image", Node.Children[0].Name);
            Assert.Equal("certificate", Node.Children[1].Name);
            Assert.Equal("signature", Node.Children[2].Name);
            Assert.Equal(Payload.Length, Node.Children[0].Size);
        }

        [Fact]
        public void Parses_Synthetic_V1()
        {
            var Payload = Enumerable.Range(0, 512).Select(I => (byte)I).ToArray();
            var Image = Build(Payload, new List<(int, byte[])>(), 1);

            var Firmware = LxlImage.TryParse(Image);
            Assert.NotNull(Firmware);
            Assert.Equal(1u, Firmware.Version);
            Assert.Equal(32, Firmware.HeaderLength);
            Assert.Equal("LX-TEST", Firmware.Board);
            Assert.Equal(0, Firmware.Blobs.Length);
            Assert.Equal(Payload.Length, Firmware.PayloadSize);
        }

        [Fact]
        public void Parses_Real_Luxul_Xbr4500_If_Available()
        {
            var Path = TestCorpus.Resolve("private/router-quirks/luxul-xbr-4500-openwrt/firmware.lxl");
            if (!File.Exists(Path))
                return;

            var Data = File.ReadAllBytes(Path);
            var Firmware = LxlImage.TryParse(Data);
            Assert.NotNull(Firmware);
            Assert.Equal(1u, Firmware.Version);
            Assert.Equal(0x20, Firmware.HeaderLength);
            Assert.Equal("XBR-4500", Firmware.Board);
            Assert.Equal(0x20, Firmware.PayloadOffset);
            Assert.Equal(0x700000, Firmware.PayloadSize);
            Assert.Equal("HDR0", Encoding.ASCII.GetString(Data, 0x20, 4));

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsLxlPlugin());
            Proc.Plugins.Load(new NyaFsTrx.NyaFsTrxPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("firmware.lxl", Data, "firmware.lxl");
            Assert.Equal("lxl", Root.Format);
            var Image = Root.Children.Single(C => C.Name == "image");
            Assert.Equal("trx", Image.Format);
            Assert.Contains(Image.Children, C => C.Name == "kernel");
            Assert.Contains(Image.Children, C => C.Name == "part2" && C.Format == "ubi");
        }

        [Fact]
        public void Rejects_Random_And_Broken()
        {
            var Random = new byte[0x400];
            new System.Random(1499).NextBytes(Random);
            Assert.False(LxlImage.Detect(Random));
            Assert.False(LxlImage.Detect(Array.Empty<byte>()));

            var Payload = new byte[128];
            var Image = Build(Payload, new List<(int, byte[])>());

            var BadVersion = (byte[])Image.Clone();
            WriteU32(BadVersion, 4, 9);
            Assert.Null(LxlImage.TryParse(BadVersion));

            var BadHeader = (byte[])Image.Clone();
            WriteU32(BadHeader, 8, 4);
            Assert.Null(LxlImage.TryParse(BadHeader));

            var BadMagic = (byte[])Image.Clone();
            BadMagic[0] = (byte)'X';
            Assert.False(LxlImage.Detect(BadMagic));
        }
    }
}
