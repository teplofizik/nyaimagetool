using System;
using System.Security.Cryptography;

namespace NyaFsDLink
{
    /// <summary>
    /// D-Link "encrpted_img" firmware, used by the DIR-X series (DIR-X1560,
    /// DIR-X1870, DIR-X4860, DIR-X5460, ...).
    ///
    /// The file starts with the 12-byte ASCII marker "encrpted_img" (vendor
    /// typo), the ciphertext follows at 0x10. The payload is split into
    /// 128 KiB blocks, each encrypted with AES-256-CBC and the same fixed
    /// key/IV; the decrypted image is a UBI volume.
    ///
    /// Key/IV are published in devttys0/delink (MIT).
    /// </summary>
    public sealed class DLinkEncryptedImg
    {
        public const int BlockSize = 131072;
        public const int HeaderSize = 0x10;
        public const int CipherOffset = 0x10;

        private static readonly byte[] Magic = System.Text.Encoding.ASCII.GetBytes("encrpted_img");
        private static readonly byte[] UbiMagic = { (byte)'U', (byte)'B', (byte)'I' };

        public static readonly byte[] Key =
        {
            0x68, 0x65, 0x39, 0x2D, 0x34, 0x2B, 0x4D, 0x21,
            0x29, 0x64, 0x36, 0x3D, 0x6D, 0x7E, 0x77, 0x65,
            0x31, 0x2C, 0x71, 0x32, 0x61, 0x33, 0x64, 0x31,
            0x6E, 0x26, 0x32, 0x2A, 0x5A, 0x5E, 0x25, 0x38
        };

        public static readonly byte[] Iv =
        {
            0x4A, 0x25, 0x31, 0x69, 0x51, 0x6C, 0x38, 0x24,
            0x3D, 0x6C, 0x6D, 0x2D, 0x3B, 0x38, 0x41, 0x45
        };

        public readonly bool Correct;
        public readonly int CipherLength;
        public readonly int BlockCount;
        public readonly byte[] Decrypted;

        private DLinkEncryptedImg(int CipherLength, int BlockCount, byte[] Decrypted)
        {
            this.CipherLength = CipherLength;
            this.BlockCount = BlockCount;
            this.Decrypted = Decrypted;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data, false) != null;

        public static DLinkEncryptedImg TryParse(byte[] Data, bool Decrypt = true)
        {
            if ((Data == null) || (Data.Length <= CipherOffset))
                return null;
            if (!MatchAt(Data, 0, Magic))
                return null;

            var CipherLength = Data.Length - CipherOffset;
            if ((CipherLength % 16) != 0)
                return null;

            // The first plaintext block must carry the UBI magic.
            var First = DecryptBlock(Data, CipherOffset, 16);
            if (!MatchAt(First, 0, UbiMagic))
                return null;

            if (!Decrypt)
                return new DLinkEncryptedImg(CipherLength, (CipherLength + BlockSize - 1) / BlockSize, null);

            var Result = new byte[CipherLength];
            var BlockCount = 0;
            for (var Offset = 0; Offset < CipherLength; Offset += BlockSize)
            {
                var Size = Math.Min(BlockSize, CipherLength - Offset);
                var Plain = DecryptBlock(Data, CipherOffset + Offset, Size);
                Buffer.BlockCopy(Plain, 0, Result, Offset, Size);
                BlockCount++;
            }

            return new DLinkEncryptedImg(CipherLength, BlockCount, Result);
        }

        private static byte[] DecryptBlock(byte[] Data, int Offset, int Length)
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

        private static bool MatchAt(byte[] Data, int Offset, byte[] Value)
        {
            if ((Data == null) || (Offset < 0) || ((long)Offset + Value.Length > Data.Length))
                return false;
            for (var I = 0; I < Value.Length; I++)
                if (Data[Offset + I] != Value[I])
                    return false;
            return true;
        }
    }
}
