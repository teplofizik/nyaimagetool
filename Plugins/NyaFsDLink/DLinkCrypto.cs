using System;
using System.Security.Cryptography;
using System.Text;

namespace NyaFsDLink
{
    /// <summary>Shared AES / OpenSSL helpers for the D-Link encrypted containers.</summary>
    internal static class DLinkCrypto
    {
        /// <summary>AES-256-CBC decryption without padding.</summary>
        public static byte[] Aes256CbcDecrypt(byte[] Data, int Offset, int Length, byte[] Key, byte[] Iv)
        {
            using (var Cipher = Aes.Create())
            {
                Cipher.Mode = CipherMode.CBC;
                Cipher.Padding = PaddingMode.None;
                Cipher.Key = Key;
                Cipher.IV = Iv;
                using (var Decryptor = Cipher.CreateDecryptor())
                {
                    var Output = new byte[Length];
                    Decryptor.TransformBlock(Data, Offset, Length, Output, 0);
                    return Output;
                }
            }
        }

        /// <summary>AES-CBC decryption with PKCS7 padding (null on bad padding/size).</summary>
        public static byte[] AesCbcDecryptPadded(byte[] Data, int Offset, int Length, byte[] Key, byte[] Iv)
        {
            if ((Data == null) || (Offset < 0) || (Length <= 0) || ((Length % 16) != 0) ||
                ((long)Offset + Length > Data.Length) || (Key == null) || (Iv == null) || (Iv.Length != 16))
                return null;

            try
            {
                using (var Cipher = Aes.Create())
                {
                    Cipher.Mode = CipherMode.CBC;
                    Cipher.Padding = PaddingMode.PKCS7;
                    Cipher.Key = Key;
                    Cipher.IV = Iv;
                    using (var Decryptor = Cipher.CreateDecryptor())
                    {
                        var Input = new byte[Length];
                        Buffer.BlockCopy(Data, Offset, Input, 0, Length);
                        return Decryptor.TransformFinalBlock(Input, 0, Input.Length);
                    }
                }
            }
            catch (CryptographicException)
            {
                return null;
            }
        }

        /// <summary>
        /// Decrypt an OpenSSL "Salted__" stream (EVP_BytesToKey + AES-CBC PKCS7).
        /// The key material is derived from the ASCII password and the 8-byte salt;
        /// when ExplicitIv is null the IV is the bytes 32..47 of the derived key
        /// material (the OpenSSL EVP_BytesToKey convention used by delink).
        /// </summary>
        public static byte[] OpenSslDecrypt(byte[] Data, int Offset, int Length,
            string Password, bool UseSha256, bool Aes256, byte[] ExplicitIv = null)
        {
            if ((Data == null) || (Offset < 0) || (Length < 32) || ((long)Offset + Length > Data.Length))
                return null;
            if (!HasMagic(Data, Offset, "Salted__"))
                return null;
            if (ExplicitIv != null && ExplicitIv.Length != 16)
                return null;

            var Salt = new byte[8];
            Buffer.BlockCopy(Data, Offset + 8, Salt, 0, 8);

            var KeyMaterial = DeriveKeyIv(Encoding.ASCII.GetBytes(Password ?? ""), Salt, UseSha256);
            var Key = new byte[Aes256 ? 32 : 16];
            Buffer.BlockCopy(KeyMaterial, 0, Key, 0, Key.Length);
            var Iv = ExplicitIv ?? Slice(KeyMaterial, 32, 16);

            var CipherLength = Length - 16;
            if ((CipherLength <= 0) || ((CipherLength % 16) != 0))
                return null;

            try
            {
                using (var Cipher = Aes.Create())
                {
                    Cipher.Mode = CipherMode.CBC;
                    Cipher.Padding = PaddingMode.PKCS7;
                    Cipher.Key = Key;
                    Cipher.IV = Iv;
                    using (var Decryptor = Cipher.CreateDecryptor())
                    {
                        var Ciphertext = new byte[CipherLength];
                        Buffer.BlockCopy(Data, Offset + 16, Ciphertext, 0, CipherLength);
                        return Decryptor.TransformFinalBlock(Ciphertext, 0, Ciphertext.Length);
                    }
                }
            }
            catch (CryptographicException)
            {
                return null;
            }
        }

        private static byte[] DeriveKeyIv(byte[] Password, byte[] Salt, bool UseSha256)
        {
            var PassSalt = new byte[Password.Length + Salt.Length];
            Buffer.BlockCopy(Password, 0, PassSalt, 0, Password.Length);
            Buffer.BlockCopy(Salt, 0, PassSalt, Password.Length, Salt.Length);

            var Hash = Digest(PassSalt, UseSha256);
            var Material = new byte[Hash.Length];
            Buffer.BlockCopy(Hash, 0, Material, 0, Hash.Length);

            while (Material.Length < 48)
            {
                var Input = new byte[Hash.Length + PassSalt.Length];
                Buffer.BlockCopy(Hash, 0, Input, 0, Hash.Length);
                Buffer.BlockCopy(PassSalt, 0, Input, Hash.Length, PassSalt.Length);
                Hash = Digest(Input, UseSha256);

                var Next = new byte[Material.Length + Hash.Length];
                Buffer.BlockCopy(Material, 0, Next, 0, Material.Length);
                Buffer.BlockCopy(Hash, 0, Next, Material.Length, Hash.Length);
                Material = Next;
            }

            return Material;
        }

        private static byte[] Digest(byte[] Data, bool UseSha256)
        {
            using (var Hash = UseSha256 ? (HashAlgorithm)SHA256.Create() : MD5.Create())
                return Hash.ComputeHash(Data);
        }

        private static byte[] Slice(byte[] Data, int Offset, int Length)
        {
            var Result = new byte[Length];
            Buffer.BlockCopy(Data, Offset, Result, 0, Length);
            return Result;
        }

        public static bool HasMagic(byte[] Data, int Offset, string Magic)
        {
            if ((Data == null) || (Offset < 0) || ((long)Offset + Magic.Length > Data.Length))
                return false;
            for (var I = 0; I < Magic.Length; I++)
                if (Data[Offset + I] != (byte)Magic[I])
                    return false;
            return true;
        }

        public static bool TryHexDecode(string Text, out byte[] Bytes)
        {
            Bytes = null;
            if ((Text == null) || ((Text.Length % 2) != 0))
                return false;

            var Result = new byte[Text.Length / 2];
            for (var I = 0; I < Result.Length; I++)
            {
                var Hi = HexValue(Text[I * 2]);
                var Lo = HexValue(Text[I * 2 + 1]);
                if ((Hi < 0) || (Lo < 0))
                    return false;
                Result[I] = (byte)((Hi << 4) | Lo);
            }
            Bytes = Result;
            return true;
        }

        private static int HexValue(char Ch)
        {
            if ((Ch >= '0') && (Ch <= '9')) return Ch - '0';
            if ((Ch >= 'a') && (Ch <= 'f')) return Ch - 'a' + 10;
            if ((Ch >= 'A') && (Ch <= 'F')) return Ch - 'A' + 10;
            return -1;
        }

        public static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        public static bool StartsWith(byte[] Data, int Offset, byte[] Prefix)
        {
            if ((Data == null) || (Offset < 0) || ((long)Offset + Prefix.Length > Data.Length))
                return false;
            for (var I = 0; I < Prefix.Length; I++)
                if (Data[Offset + I] != Prefix[I])
                    return false;
            return true;
        }
    }
}
