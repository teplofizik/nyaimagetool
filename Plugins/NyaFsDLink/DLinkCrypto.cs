using System.Security.Cryptography;

namespace NyaFsDLink
{
    /// <summary>Shared AES helpers for the D-Link encrypted containers.</summary>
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
    }
}
