using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAndroid;
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Xunit;

namespace NyaFsTests
{
    public class DhtbTests
    {
        private static string Sample()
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
                var Path = System.IO.Path.Combine(Root, "private", "vendor-raw", "dhtb-sm-t280-boot.img");
                if (File.Exists(Path))
                    return Path;
            }
            return null;
        }

        private static ImageNode Inspect(byte[] Data)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsDhtbPlugin());
            return new ImageInspector(Proc.Plugins).Inspect("boot.img", Data, "boot.img");
        }

        private static byte[] Build(byte[] Payload, int Trailer = 0)
        {
            var Image = new byte[DhtbImage.HeaderSize + Payload.Length + Trailer];
            var Magic = new byte[] { (byte)'D', (byte)'H', (byte)'T', (byte)'B', 1, 0, 0, 0 };
            Buffer.BlockCopy(Magic, 0, Image, 0, Magic.Length);

            using (var Sha = SHA256.Create())
            {
                var Digest = Sha.ComputeHash(Payload);
                Buffer.BlockCopy(Digest, 0, Image, DhtbImage.DigestOffset, Digest.Length);
            }

            var Size = (uint)Payload.Length;
            Image[0x30] = (byte)Size;
            Image[0x31] = (byte)(Size >> 8);
            Image[0x32] = (byte)(Size >> 16);
            Image[0x33] = (byte)(Size >> 24);

            Buffer.BlockCopy(Payload, 0, Image, DhtbImage.HeaderSize, Payload.Length);
            return Image;
        }

        [Fact]
        public void Parses_Real_SmT280()
        {
            var Path = Sample();
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Dhtb = DhtbImage.TryParse(Data);
            Assert.NotNull(Dhtb);
            Assert.Equal(1u, Dhtb.Version);
            Assert.Equal(14065684, Dhtb.PayloadSize);
            Assert.Equal(660, Dhtb.TrailerSize);
            Assert.True(Dhtb.AndroidPayload);
            Assert.True(Dhtb.ShaValid);
            Assert.StartsWith("92e3ce4d", Dhtb.Sha256);

            var Node = Inspect(Data);
            Assert.Equal("dhtb", Node.Format);
            Assert.Single(Node.Children);
            Assert.Equal("boot", Node.Children[0].Name);
            Assert.Equal("android", Node.Children[0].Format);
            Assert.Equal(14065684, Node.Children[0].Size);
        }

        [Fact]
        public void Parses_Synthetic()
        {
            var Payload = new byte[0x1000];
            Payload[0] = (byte)'A';
            Payload[1] = (byte)'N';
            Payload[2] = (byte)'D';
            Payload[3] = (byte)'R';
            Payload[4] = (byte)'O';
            Payload[5] = (byte)'I';
            Payload[6] = (byte)'D';
            Payload[7] = (byte)'!';

            var Image = Build(Payload, 12);
            var Dhtb = DhtbImage.TryParse(Image);
            Assert.NotNull(Dhtb);
            Assert.Equal(Payload.Length, Dhtb.PayloadSize);
            Assert.Equal(12, Dhtb.TrailerSize);
            Assert.True(Dhtb.ShaValid);
            Assert.True(Dhtb.AndroidPayload);

            var Node = Inspect(Image);
            Assert.Equal("dhtb", Node.Format);
            Assert.Single(Node.Children);
            Assert.Equal(Payload.Length, Node.Children[0].Size);
        }

        [Fact]
        public void Rejects_Random_And_Broken()
        {
            var Random = new byte[0x1000];
            new System.Random(691).NextBytes(Random);
            Assert.False(DhtbImage.Detect(Random));
            Assert.False(DhtbImage.Detect(Array.Empty<byte>()));

            var Payload = new byte[0x400];
            var Image = Build(Payload);

            var BadMagic = (byte[])Image.Clone();
            BadMagic[0] = (byte)'X';
            Assert.False(DhtbImage.Detect(BadMagic));

            var BadSize = (byte[])Image.Clone();
            BadSize[0x30] ^= 0xFF;
            Assert.Null(DhtbImage.TryParse(BadSize));

            var BadDigest = (byte[])Image.Clone();
            BadDigest[DhtbImage.DigestOffset] ^= 0xFF;
            var Parsed = DhtbImage.TryParse(BadDigest);
            Assert.NotNull(Parsed);
            Assert.False(Parsed.ShaValid);
        }
    }
}
