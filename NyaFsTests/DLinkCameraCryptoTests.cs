using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsDLink;
using System;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class DLinkCameraCryptoTests
    {
        private static byte[] Pattern(int Length, params byte[] Prefix)
        {
            var Data = new byte[Length];
            for (var I = 0; I < Length; I++)
                Data[I] = (byte)((I * 29 + 11) & 0xFF);
            Buffer.BlockCopy(Prefix, 0, Data, 0, Prefix.Length);
            return Data;
        }

        private static byte[] Digest(byte[] Data, bool Sha256)
        {
            using (var Hash = Sha256 ? (HashAlgorithm)SHA256.Create() : MD5.Create())
                return Hash.ComputeHash(Data);
        }

        private static byte[] DeriveKeyMaterial(byte[] Password, byte[] Salt, bool Sha256)
        {
            var PassSalt = new byte[Password.Length + Salt.Length];
            Buffer.BlockCopy(Password, 0, PassSalt, 0, Password.Length);
            Buffer.BlockCopy(Salt, 0, PassSalt, Password.Length, Salt.Length);

            var Hash = Digest(PassSalt, Sha256);
            var Material = new byte[Hash.Length];
            Buffer.BlockCopy(Hash, 0, Material, 0, Hash.Length);
            while (Material.Length < 48)
            {
                var Input = new byte[Hash.Length + PassSalt.Length];
                Buffer.BlockCopy(Hash, 0, Input, 0, Hash.Length);
                Buffer.BlockCopy(PassSalt, 0, Input, Hash.Length, PassSalt.Length);
                Hash = Digest(Input, Sha256);
                var Next = new byte[Material.Length + Hash.Length];
                Buffer.BlockCopy(Material, 0, Next, 0, Material.Length);
                Buffer.BlockCopy(Hash, 0, Next, Material.Length, Hash.Length);
                Material = Next;
            }
            return Material;
        }

        private static byte[] OpenSslEncrypt(byte[] Plain, string Password, bool Sha256, bool Aes256,
            byte[] Salt, byte[] ExplicitIv = null)
        {
            var Material = DeriveKeyMaterial(Encoding.ASCII.GetBytes(Password), Salt, Sha256);
            var Key = new byte[Aes256 ? 32 : 16];
            Buffer.BlockCopy(Material, 0, Key, 0, Key.Length);
            var Iv = new byte[16];
            if (ExplicitIv != null)
                Buffer.BlockCopy(ExplicitIv, 0, Iv, 0, 16);
            else
                Buffer.BlockCopy(Material, 32, Iv, 0, 16);

            byte[] Ciphertext;
            using (var Cipher = Aes.Create())
            {
                Cipher.Mode = CipherMode.CBC;
                Cipher.Padding = PaddingMode.PKCS7;
                Cipher.Key = Key;
                Cipher.IV = Iv;
                using (var Encryptor = Cipher.CreateEncryptor())
                    Ciphertext = Encryptor.TransformFinalBlock(Plain, 0, Plain.Length);
            }

            var Result = new byte[16 + Ciphertext.Length];
            Encoding.ASCII.GetBytes("Salted__").CopyTo(Result, 0);
            Buffer.BlockCopy(Salt, 0, Result, 8, 8);
            Buffer.BlockCopy(Ciphertext, 0, Result, 16, Ciphertext.Length);
            return Result;
        }

        private static byte[] AesEncryptPkcs7(byte[] Plain, byte[] Key, byte[] Iv)
        {
            using (var Cipher = Aes.Create())
            {
                Cipher.Mode = CipherMode.CBC;
                Cipher.Padding = PaddingMode.PKCS7;
                Cipher.Key = Key;
                Cipher.IV = Iv;
                using (var Encryptor = Cipher.CreateEncryptor())
                    return Encryptor.TransformFinalBlock(Plain, 0, Plain.Length);
            }
        }

        private static byte[] BuildDlkOld(byte[] Plain, string Password, int PlainBlockSize = 0xE0)
        {
            var Key = Encoding.ASCII.GetBytes(Password);
            var Cipher = new System.Collections.Generic.List<byte>();
            var IvCounter = 1;
            for (var Offset = 0; Offset < Plain.Length; Offset += PlainBlockSize)
            {
                var Length = Math.Min(PlainBlockSize, Plain.Length - Offset);
                var Block = new byte[Length];
                Buffer.BlockCopy(Plain, Offset, Block, 0, Length);
                var Iv = new byte[16];
                for (var I = 0; I < 16; I++)
                    Iv[I] = (byte)(IvCounter * 17 + I);
                IvCounter++;
                var Encrypted = AesEncryptPkcs7(Block, Key, Iv);
                Cipher.AddRange(Iv);
                Cipher.AddRange(Encrypted);
            }

            const int SignatureSize = 0x20;
            const int SecondHeader = DLinkDlkEncryptedImage.HeaderSize + SignatureSize;
            var Image = new byte[SecondHeader + DLinkDlkEncryptedImage.HeaderSize + Cipher.Count];
            Encoding.ASCII.GetBytes("DLK").CopyTo(Image, 0);
            Encoding.ASCII.GetBytes("DLK").CopyTo(Image, SecondHeader);
            WriteLe32(Image, DLinkDlkEncryptedImage.PayloadSizeOffset, SignatureSize);
            WriteLe32(Image, SecondHeader + DLinkDlkEncryptedImage.BlockSizeOffset, (uint)PlainBlockSize);
            WriteLe32(Image, SecondHeader + DLinkDlkEncryptedImage.PayloadSizeOffset, (uint)Cipher.Count);
            Cipher.CopyTo(Image, SecondHeader + DLinkDlkEncryptedImage.HeaderSize);
            return Image;
        }

        private static void WriteLe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static ImageNode Inspect(string Name, byte[] Data, params CompositeImagePlugin[] Plugins)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            foreach (var Plugin in Plugins)
                Proc.Plugins.Load(Plugin);
            return new ImageInspector(Proc.Plugins).Inspect(Name, Data, Name);
        }

        private static byte[] BuildMh01(byte[] Plain, string Password, byte[] Salt, byte[] Iv)
        {
            var Cipher = OpenSslEncrypt(Plain, Password, true, false, Salt, Iv);
            var Image = new byte[DLinkMh01Image.HeaderSize + Cipher.Length];
            Encoding.ASCII.GetBytes("MH01").CopyTo(Image, 0);
            WriteLe32(Image, DLinkMh01Image.EncryptedSizeOffset, (uint)Cipher.Length);
            Encoding.ASCII.GetBytes(Convert.ToHexString(Iv).ToLowerInvariant()).CopyTo(Image, DLinkMh01Image.IvOffset);
            Buffer.BlockCopy(Cipher, 0, Image, DLinkMh01Image.CipherOffset, Cipher.Length);
            return Image;
        }

        [Fact]
        public void Mh01_RoundTrip()
        {
            var Plain = Pattern(0x180, (byte)'M', (byte)'H', (byte)'0', (byte)'1');
            var Salt = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
            var Iv = new byte[] { 0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17,
                0x18, 0x19, 0x1A, 0x1B, 0x1C, 0x1D, 0x1E, 0x1F };
            var Image = BuildMh01(Plain, "044b4e59846ecee953662ff2238fcc23", Salt, Iv);

            Assert.True(DLinkMh01Image.Detect(Image));
            var Parsed = DLinkMh01Image.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Equal("E15 v1.00 - v1.20", Parsed.Model);
            Assert.Equal(Iv, Parsed.Iv);
            Assert.Equal(Plain, Parsed.Decrypted);

            var Node = Inspect("mh01.bin", Image, new NyaFsMh01Plugin());
            Assert.Equal("dlink-mh01", Node.Format);
            Assert.Single(Node.Children);
            Assert.Equal("firmware", Node.Children[0].Name);
            Assert.Equal(Plain.Length, Node.Children[0].Size);

            var Bad = (byte[])Image.Clone();
            Bad[DLinkMh01Image.CipherOffset + 16] ^= 0xFF;
            Assert.Null(DLinkMh01Image.TryParse(Bad));
            Assert.Null(DLinkMh01Image.TryParse(new byte[0x100]));
        }

        [Fact]
        public void R95_RoundTrip_All_Models_And_Offset_512()
        {
            var Plain = Pattern(0x200, 0xD0, 0x0D, 0xFE, 0xED);
            var Salt = new byte[] { 9, 8, 7, 6, 5, 4, 3, 2 };

            foreach (var Pair in new[]
            {
                ("CAD1C42B11F1982FFA94B6A24C260A43", "R36"),
                ("A11E331C15CE73ABA8E06171A11D2FB6", "M36"),
                ("BE81AE1B6F523AC7164C4FD67B6BD8FD", "R95"),
                ("91A9A3AF2218F4EA60AC37D5835EB318", "M95")
            })
            {
                var Image = OpenSslEncrypt(Plain, Pair.Item1, true, true, Salt);
                var Parsed = DLinkR95Image.TryParse(Image);
                Assert.NotNull(Parsed);
                Assert.Equal(Pair.Item2, Parsed.Model);
                Assert.Equal(0, Parsed.CipherOffset);
                Assert.Equal(Plain, Parsed.Decrypted);
            }

            var R95 = OpenSslEncrypt(Plain, "BE81AE1B6F523AC7164C4FD67B6BD8FD", true, true, Salt);
            var At512 = new byte[512 + R95.Length];
            Buffer.BlockCopy(R95, 0, At512, 512, R95.Length);
            var Parsed512 = DLinkR95Image.TryParse(At512);
            Assert.NotNull(Parsed512);
            Assert.Equal(512, Parsed512.CipherOffset);
            Assert.Equal("R95", Parsed512.Model);

            var Node = Inspect("r95.bin", R95, new NyaFsR95Plugin());
            Assert.Equal("dlink-r95", Node.Format);
            Assert.Single(Node.Children);
            Assert.Equal("dtb", Node.Children[0].Name);
            Assert.Equal(Plain.Length, Node.Children[0].Size);

            var Bad = (byte[])R95.Clone();
            Bad[16] ^= 0xFF;
            Assert.Null(DLinkR95Image.TryParse(Bad));
        }

        [Fact]
        public void Tlv_RoundTrip()
        {
            const string Model = "DIR-878";
            const string Board = "BOARD-123";
            string Key;
            using (var Hmac = new HMACSHA1(Encoding.ASCII.GetBytes(Board)))
                Key = Convert.ToHexString(Hmac.ComputeHash(Encoding.ASCII.GetBytes(Model))).ToLowerInvariant();

            var Plain = Pattern(0x240, 0x12, 0x34, 0x56, 0x78);
            var Cipher = OpenSslEncrypt(Plain, Key, false, true, new byte[] { 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28 });
            var Image = new byte[DLinkTlvImage.HeaderSize + Cipher.Length];
            Image[0] = 0x64;
            Image[1] = 0x80;
            Image[2] = 0x19;
            Image[3] = 0x40;
            Encoding.ASCII.GetBytes(Model).CopyTo(Image, DLinkTlvImage.ModelOffset);
            Encoding.ASCII.GetBytes(Board).CopyTo(Image, DLinkTlvImage.BoardIdOffset);
            Buffer.BlockCopy(Cipher, 0, Image, DLinkTlvImage.HeaderSize, Cipher.Length);

            var Parsed = DLinkTlvImage.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Equal(Model, Parsed.Model);
            Assert.Equal(Board, Parsed.BoardId);
            Assert.Equal(Key, Parsed.Key);
            Assert.Equal(Plain, Parsed.Decrypted);

            var Node = Inspect("tlv.bin", Image, new NyaFsTlvPlugin());
            Assert.Equal("dlink-tlv", Node.Format);
            Assert.Single(Node.Children);
            Assert.Equal("firmware", Node.Children[0].Name);
            Assert.Equal(Plain.Length, Node.Children[0].Size);

            var Bad = (byte[])Image.Clone();
            Bad[Bad.Length - 1] ^= 0xFF;
            Assert.Null(DLinkTlvImage.TryParse(Bad));
        }

        [Fact]
        public void DlkEncrypted_RoundTrip()
        {
            var Plain = Pattern(0x2D0, (byte)'F', (byte)'W');
            var Image = BuildDlkOld(Plain, "044b4e59846ecee953662ff2238fcc23");

            Assert.True(DLinkDlkEncryptedImage.Detect(Image));
            var Parsed = DLinkDlkEncryptedImage.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Equal("E15 v1.00 - v1.20", Parsed.Model);
            Assert.Equal(0x100, Parsed.BlockSize);
            Assert.Equal(Plain, Parsed.Decrypted);

            var Node = Inspect("dlk-old.bin", Image, new NyaFsDlkEncryptedPlugin(), new NyaFsDlkPlugin());
            Assert.Equal("dlink-dlk-aes", Node.Format);
            Assert.Single(Node.Children);
            Assert.Equal("firmware", Node.Children[0].Name);
            Assert.Equal(Plain.Length, Node.Children[0].Size);

            var Bad = (byte[])Image.Clone();
            Bad[Bad.Length - 1] ^= 0xFF;
            Assert.Null(DLinkDlkEncryptedImage.TryParse(Bad));
            Assert.Null(DLinkDlkEncryptedImage.TryParse(new byte[0x100]));
        }

        [Fact]
        public void Dap1610_RoundTrip_And_Plugin_Disambiguation()
        {
            var Plain = Pattern(0x300);
            Encoding.ASCII.GetBytes("ustar").CopyTo(Plain, 0x101);
            var Image = OpenSslEncrypt(Plain, "2c3b6fa78bd60b41bb0796fef4b058b0", true, true,
                new byte[] { 0x31, 0x32, 0x33, 0x34, 0x35, 0x36, 0x37, 0x38 });

            var Parsed = DLinkDap1610Image.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Equal(Plain, Parsed.Decrypted);

            var R95Plain = Pattern(0x200, 0xD0, 0x0D, 0xFE, 0xED);
            var R95Image = OpenSslEncrypt(R95Plain, "BE81AE1B6F523AC7164C4FD67B6BD8FD", true, true,
                new byte[] { 9, 8, 7, 6, 5, 4, 3, 2 });

            Assert.Null(DLinkR95Image.TryParse(Image));
            Assert.Null(DLinkDap1610Image.TryParse(R95Image));

            var DapNode = Inspect("dap1610.bin", Image, new NyaFsR95Plugin(), new NyaFsDap1610Plugin());
            Assert.Equal("dlink-dap1610", DapNode.Format);
            Assert.Single(DapNode.Children);
            Assert.Equal("firmware", DapNode.Children[0].Name);
            Assert.Equal(Plain.Length, DapNode.Children[0].Size);

            var R95Node = Inspect("r95.bin", R95Image, new NyaFsR95Plugin(), new NyaFsDap1610Plugin());
            Assert.Equal("dlink-r95", R95Node.Format);
            Assert.Single(R95Node.Children);
            Assert.Equal("dtb", R95Node.Children[0].Name);

            var Bad = (byte[])Image.Clone();
            Bad[Bad.Length - 1] ^= 0xFF;
            Assert.Null(DLinkDap1610Image.TryParse(Bad));
            Assert.Null(DLinkDap1610Image.TryParse(new byte[0x100]));
        }
    }
}
