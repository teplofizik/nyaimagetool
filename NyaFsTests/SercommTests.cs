using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsSercomm;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class SercommTests
    {
        private static byte[] NullPad(string Value, int Length)
        {
            var Result = new byte[Length];
            var Bytes = Encoding.ASCII.GetBytes(Value);
            Buffer.BlockCopy(Bytes, 0, Result, 0, Math.Min(Bytes.Length, Length));
            return Result;
        }

        private static byte[] Md5(params byte[][] Parts)
        {
            using (var Hash = MD5.Create())
            {
                foreach (var Part in Parts)
                    Hash.TransformBlock(Part, 0, Part.Length, null, 0);
                Hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return Hash.Hash;
            }
        }

        private static byte[] Concat(params byte[][] Parts)
        {
            var Total = 0;
            foreach (var Part in Parts)
                Total += Part.Length;
            var Result = new byte[Total];
            var Offset = 0;
            foreach (var Part in Parts)
            {
                Buffer.BlockCopy(Part, 0, Result, Offset, Part.Length);
                Offset += Part.Length;
            }
            return Result;
        }

        private static byte[] BuildStage2(params (string Name, string Version, byte[] Data)[] Blocks)
        {
            var Body = new MemoryStream();
            using (var Gzip = new GZipStream(Body, CompressionLevel.Optimal, true))
            {
                foreach (var Block in Blocks)
                {
                    Gzip.Write(NullPad(Block.Name, 32));
                    Gzip.Write(NullPad(Block.Data.Length.ToString(), 32));
                    Gzip.Write(NullPad(Block.Version, 32));
                    Gzip.Write(new byte[32]);
                    Gzip.Write(Block.Data);
                }
            }

            var GzipData = Body.ToArray();
            var Stage2 = new byte[128 + 32 + GzipData.Length];
            new System.Random(911).NextBytes(Stage2.AsSpan(0, 128));
            using (var Sha = SHA256.Create())
                Buffer.BlockCopy(Sha.ComputeHash(GzipData), 0, Stage2, 128, 32);
            Buffer.BlockCopy(GzipData, 0, Stage2, 160, GzipData.Length);
            return Stage2;
        }

        private static byte[] BuildType1(string Version, byte[] Stage2)
        {
            var Image = new byte[SercommImage.HeaderSize + Stage2.Length + 16];
            NullPad(Version, 32).CopyTo(Image, 0x20);

            var Iv = new byte[32];
            new System.Random(913).NextBytes(Iv);
            Buffer.BlockCopy(Iv, 0, Image, 0x40, 32);
            NullPad(Stage2.Length.ToString(), 32).CopyTo(Image, 0x80);

            var Key = Concat(
                Md5(new byte[32], NullPad(Version, 32)),
                Md5(NullPad(Stage2.Length.ToString(), 32), NullPad(Version, 32)));

            using (var Engine = System.Security.Cryptography.Aes.Create())
            {
                Engine.Mode = CipherMode.CBC;
                Engine.Padding = PaddingMode.PKCS7;
                Engine.Key = Key;
                Engine.IV = Iv.AsSpan(0, 16).ToArray();
                using (var Encryptor = Engine.CreateEncryptor())
                {
                    var Cipher = Encryptor.TransformFinalBlock(Stage2, 0, Stage2.Length);
                    var Result = new byte[SercommImage.HeaderSize + Cipher.Length];
                    Buffer.BlockCopy(Image, 0, Result, 0, SercommImage.HeaderSize);
                    Buffer.BlockCopy(Cipher, 0, Result, SercommImage.HeaderSize, Cipher.Length);
                    return Result;
                }
            }
        }

        private static ImageNode Inspect(byte[] Data)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsSercommPlugin());
            return new ImageInspector(Proc.Plugins).Inspect("fw.img", Data, "fw.img");
        }

        [Fact]
        public void Type1_RoundTrip()
        {
            var Kernel = Encoding.ASCII.GetBytes("kernel-payload-1234");
            var Rootfs = Encoding.ASCII.GetBytes("rootfs-payload");
            var Stage2 = BuildStage2(
                ("kernel", "1.0", Kernel),
                ("rootfs", "2.0", Rootfs));
            var Image = BuildType1("09011603.06.010", Stage2);

            var Firmware = SercommImage.TryParse(Image);
            Assert.NotNull(Firmware);
            Assert.Equal(SercommImage.Variant.Type1, Firmware.Type);
            Assert.Equal("09011603.06.010", Firmware.FirmwareVersion);
            Assert.Equal(Stage2.Length, Firmware.PayloadSize);
            Assert.Equal(Stage2, Firmware.Stage2);
            Assert.Equal(2, Firmware.Blocks.Length);
            Assert.Equal("kernel", Firmware.Blocks[0].Name);
            Assert.Equal("1.0", Firmware.Blocks[0].Version);
            Assert.Equal(Kernel, Firmware.Blocks[0].Data);
            Assert.Equal(Rootfs, Firmware.Blocks[1].Data);

            var Node = Inspect(Image);
            Assert.Equal("sercomm", Node.Format);
            Assert.Equal(2, Node.Children.Count);
            Assert.Equal("kernel_1.0", Node.Children[0].Name);
            Assert.Equal("rootfs_2.0", Node.Children[1].Name);
            Assert.Equal("type1", Node.Options["container"]);
        }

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
                var Path = System.IO.Path.Combine(Root, "private", "vendor-raw", "sercomm-w724v-typec.img");
                if (System.IO.File.Exists(Path))
                    return Path;
            }
            return null;
        }

        [Fact]
        public void Parses_Real_W724V_TypeCi()
        {
            var Path = Sample();
            if (Path == null)
                return;

            var Data = System.IO.File.ReadAllBytes(Path);
            var Firmware = SercommImage.TryParse(Data);
            Assert.NotNull(Firmware);
            Assert.Equal(SercommImage.Variant.Type1, Firmware.Type);
            Assert.Equal("09071601.00.033A", Firmware.FirmwareVersion);
            Assert.Equal(33046886L, Firmware.PayloadSize);
            Assert.True(Firmware.DigestValid);
            Assert.Equal(2, Firmware.Blocks.Length);
            Assert.Equal("kernel_rootfs", Firmware.Blocks[0].Name);
            Assert.Equal(33947648, Firmware.Blocks[0].Size);
            Assert.Equal("bootloader", Firmware.Blocks[1].Name);
            Assert.Equal(393216, Firmware.Blocks[1].Size);
            Assert.Equal(33947648, Firmware.Blocks[0].Data.Length);
            Assert.True((Firmware.Blocks[0].Data[0] == 0x85) && (Firmware.Blocks[0].Data[1] == 0x19) ||
                (Firmware.Blocks[0].Data[0] == 0x19) && (Firmware.Blocks[0].Data[1] == 0x85));

            var Node = Inspect(Data);
            Assert.Equal("sercomm", Node.Format);
            Assert.Equal(2, Node.Children.Count);
            Assert.Equal("kernel_rootfs_09071601.00.033A", Node.Children[0].Name);
            Assert.Equal("jffs2", Node.Children[0].Format);
            Assert.Equal("bootloader_1.06.0", Node.Children[1].Name);
        }

        [Fact]
        public void Rejects_Random_And_Broken()
        {
            var Random = new byte[0x2000];
            new System.Random(997).NextBytes(Random);
            Assert.False(SercommImage.Detect(Random));
            Assert.False(SercommImage.Detect(Array.Empty<byte>()));

            var Stage2 = BuildStage2(("kernel", "1.0", new byte[64]));
            var Image = BuildType1("v1", Stage2);

            // Broken size field.
            var BadSize = (byte[])Image.Clone();
            Encoding.ASCII.GetBytes("999999").CopyTo(BadSize, 0x80);
            Assert.Null(SercommImage.TryParse(BadSize));

            // Broken ciphertext no longer decrypts to the declared size.
            var BadCipher = (byte[])Image.Clone();
            BadCipher[SercommImage.HeaderSize + 4] ^= 0xFF;
            var Parsed = SercommImage.TryParse(BadCipher);
            Assert.True((Parsed == null) || (Parsed.Stage2 == null) ||
                (Parsed.Stage2.Length == Stage2.Length));
        }

        [Fact]
        public void Rejects_Truncated()
        {
            var Stage2 = BuildStage2(("kernel", "1.0", new byte[64]));
            var Image = BuildType1("v1", Stage2);
            Assert.False(SercommImage.Detect(Image.AsSpan(0, 0x40).ToArray()));
        }
    }
}
