using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsDLink;
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Xunit;

namespace NyaFsTests
{
    public class DLinkEncryptedTests
    {
        private static byte[] Encrypt(byte[] Plain, byte[] Key, byte[] Iv)
        {
            using (var Cipher = Aes.Create())
            {
                Cipher.Mode = CipherMode.CBC;
                Cipher.Padding = PaddingMode.None;
                Cipher.Key = Key;
                Cipher.IV = Iv;
                using (var Encryptor = Cipher.CreateEncryptor())
                {
                    var Output = new byte[Plain.Length];
                    Encryptor.TransformBlock(Plain, 0, Plain.Length, Output, 0);
                    return Output;
                }
            }
        }

        private static byte[] Pattern(int Length, params byte[] Prefix)
        {
            var Data = new byte[Length];
            for (var I = 0; I < Length; I++)
                Data[I] = (byte)((I * 31 + 7) & 0xFF);
            Buffer.BlockCopy(Prefix, 0, Data, 0, Prefix.Length);
            return Data;
        }

        private static ImageNode Inspect(CompositeImagePlugin Plugin, string Name, byte[] Data)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(Plugin);
            return new ImageInspector(Proc.Plugins).Inspect(Name, Data, Name);
        }

        private static byte[] BuildEncryptedImg(byte[] Plain)
        {
            var Result = new byte[DLinkEncryptedImg.CipherOffset + Plain.Length];
            var Magic = System.Text.Encoding.ASCII.GetBytes("encrpted_img");
            Buffer.BlockCopy(Magic, 0, Result, 0, Magic.Length);

            for (var Offset = 0; Offset < Plain.Length; Offset += DLinkEncryptedImg.BlockSize)
            {
                var Size = Math.Min(DLinkEncryptedImg.BlockSize, Plain.Length - Offset);
                var Block = new byte[Size];
                Buffer.BlockCopy(Plain, Offset, Block, 0, Size);
                var Cipher = Encrypt(Block, DLinkEncryptedImg.Key, DLinkEncryptedImg.Iv);
                Buffer.BlockCopy(Cipher, 0, Result, DLinkEncryptedImg.CipherOffset + Offset, Size);
            }

            return Result;
        }

        [Fact]
        public void EncrptedImg_RoundTrip()
        {
            var Plain = Pattern(0x40000, (byte)'U', (byte)'B', (byte)'I', (byte)'#');
            var Image = BuildEncryptedImg(Plain);

            Assert.True(DLinkEncryptedImg.Detect(Image));

            var Parsed = DLinkEncryptedImg.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Equal(Plain.Length, Parsed.CipherLength);
            Assert.Equal(2, Parsed.BlockCount);
            Assert.Equal(Plain, Parsed.Decrypted);

            var Node = Inspect(new NyaFsEncryptedImgPlugin(), "dirx.bin", Image);
            Assert.Equal("dlink-encrpted", Node.Format);
            Assert.Single(Node.Children);
            Assert.Equal("ubi", Node.Children[0].Name);
            Assert.Equal(Plain.Length, Node.Children[0].Size);
        }

        [Fact]
        public void EncrptedImg_Rejects_Broken()
        {
            Assert.False(DLinkEncryptedImg.Detect(Array.Empty<byte>()));
            Assert.False(DLinkEncryptedImg.Detect(new byte[0x100]));

            var Plain = Pattern(0x1000, (byte)'U', (byte)'B', (byte)'I');
            var Image = BuildEncryptedImg(Plain);

            // Wrong marker.
            var Bad = (byte[])Image.Clone();
            Bad[0] = (byte)'E';
            Assert.False(DLinkEncryptedImg.Detect(Bad));

            // Ciphertext length not a multiple of the AES block size.
            Assert.False(DLinkEncryptedImg.Detect(Image.Take(Image.Length - 8).ToArray()));

            // A corrupted first block no longer decrypts to "UBI".
            var Corrupt = (byte[])Image.Clone();
            Corrupt[DLinkEncryptedImg.CipherOffset] ^= 0xFF;
            Assert.False(DLinkEncryptedImg.Detect(Corrupt));
        }

        [Fact]
        public void EncImg_RoundTrip_Dir842()
        {
            const string Sign = "wrgac65_dlink.2015_dir842";
            var Key = DLinkEncImg.Keygen(Sign).First();
            var Plain = Pattern(0x800, 0xD0, 0x0D, 0xFE, 0xED);
            var Image = Encrypt(Plain, Key.Key, Key.Iv);

            Assert.True(DLinkEncImg.Detect(Image));

            var Parsed = DLinkEncImg.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Equal("DIR-842", Parsed.Model);
            Assert.Equal(Sign, Parsed.Sign);
            Assert.Equal(0, Parsed.CipherOffset);
            Assert.Equal(Plain, Parsed.Decrypted);

            var Node = Inspect(new NyaFsEncImgPlugin(), "dir842.bin", Image);
            Assert.Equal("dlink-encimg", Node.Format);
            Assert.Single(Node.Children);
            Assert.Equal("firmware", Node.Children[0].Name);
        }

        [Fact]
        public void EncImg_RoundTrip_Dir2610()
        {
            const string Sign = "dir2610_test_sign";
            var Key = DLinkEncImg.Keygen(Sign).First();
            var Plain = Pattern(0x400, 0x5E, 0xA3, 0xA4, 0x17);
            var Cipher = Encrypt(Plain, Key.Key, Key.Iv);

            var Image = new byte[0xA0 + Cipher.Length];
            var SignBytes = System.Text.Encoding.ASCII.GetBytes(Sign);
            Buffer.BlockCopy(SignBytes, 0, Image, 0, SignBytes.Length);
            Buffer.BlockCopy(Cipher, 0, Image, 0xA0, Cipher.Length);

            var Parsed = DLinkEncImg.TryParse(Image);
            Assert.NotNull(Parsed);
            Assert.Equal("DIR-2610", Parsed.Model);
            Assert.Equal(0xA0, Parsed.CipherOffset);
            Assert.Equal(Plain, Parsed.Decrypted);
        }

        [Fact]
        public void EncImg_Rejects_Random()
        {
            var Random = new byte[0x1000];
            new System.Random(313).NextBytes(Random);
            Assert.False(DLinkEncImg.Detect(Random));
            Assert.False(DLinkEncImg.Detect(Array.Empty<byte>()));
        }
    }
}
