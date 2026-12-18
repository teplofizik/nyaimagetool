using System;
using System.Collections.Generic;

namespace NyaFsDLink
{
    /// <summary>
    /// D-Link MH01 camera firmware (E15/E30/R12/R15/R18/M18/M30/M32/M60).
    ///
    /// Header: "MH01" at 0, encrypted size u32 LE at 0x18, ASCII hex IV at
    /// 0x20..0x3F, OpenSSL "Salted__" ciphertext at 0x41. The 16 known
    /// passwords are ASCII strings used with AES-128-CBC, SHA-256
    /// EVP_BytesToKey and the IV from the header; decrypted data starts with
    /// "MH01". Keys/algorithm: devttys0/delink (MIT).
    /// </summary>
    public sealed class DLinkMh01Image
    {
        public const int HeaderSize = 0x41;
        public const int EncryptedSizeOffset = 0x18;
        public const int IvOffset = 32;
        public const int IvLength = 32;
        public const int CipherOffset = HeaderSize;

        private static readonly byte[] Magic = { (byte)'M', (byte)'H', (byte)'0', (byte)'1' };

        private static readonly KeyEntry[] KnownKeys =
        {
            new KeyEntry("044b4e59846ecee953662ff2238fcc23", "E15 v1.00 - v1.20"),
            new KeyEntry("927fc5786df1a9557524a0289e1e3f3b", "E15 > v1.20"),
            new KeyEntry("4d5ee2c8b5d0fdd9a9a2d351ba897752", "E30 v1.00 - v1.10"),
            new KeyEntry("238a29b9432f688e30b701548c753146", "E30 > v1.10"),
            new KeyEntry("a4f7c17c3e0aa4532c2024ce6ac5f17c", "R12 v1.00 - v1.10"),
            new KeyEntry("6b5a65dbc1ebc492ac6d8efbbb59ae09", "R12 > v1.10"),
            new KeyEntry("70070e579f97548a96a7794d4d779376", "R15 v1.00 - v1.20"),
            new KeyEntry("7b4df82f7f042b9d0b40971be0ff53c4", "R15 > v1.20"),
            new KeyEntry("6276ccf4c1d8d6f54b481095e78ff97f", "R18"),
            new KeyEntry("1ae6c79be7d069ca74df7670bdfc4952", "M18"),
            new KeyEntry("b4517d9b98e04d9f075f5e78c743e097", "M30 v1.02 - v1.10"),
            new KeyEntry("05c79b73cf88619d7b9725505cfd718f", "M30 > v1.10"),
            new KeyEntry("6b29f1d663a21b35fb45b69a42649f5e", "M32 v1.00 - v1.10"),
            new KeyEntry("1bfb1004e29f9eb76dbe26eb0dd87cd1", "M32 > v1.10"),
            new KeyEntry("c5f8a1e22f808abc84f2e4a6fa5f10bb", "M60 v1.10"),
            new KeyEntry("6420da70a975455e4ddd6b8fa5b652e7", "M60 > v1.10")
        };

        private sealed class KeyEntry
        {
            public readonly string Password;
            public readonly string Description;

            public KeyEntry(string Password, string Description)
            {
                this.Password = Password;
                this.Description = Description;
            }
        }

        public readonly bool Correct;
        public readonly string Model;
        public readonly byte[] Iv;
        public readonly int CipherLength;
        public readonly byte[] Decrypted;

        private DLinkMh01Image(string Model, byte[] Iv, int CipherLength, byte[] Decrypted)
        {
            this.Model = Model;
            this.Iv = Iv;
            this.CipherLength = CipherLength;
            this.Decrypted = Decrypted;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static DLinkMh01Image TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize))
                return null;
            if (!DLinkCrypto.StartsWith(Data, 0, Magic))
                return null;

            var CipherLength = DLinkCrypto.ReadLe32(Data, EncryptedSizeOffset);
            if ((CipherLength < 32) || ((ulong)CipherOffset + CipherLength > (ulong)Data.Length))
                return null;

            var IvText = System.Text.Encoding.ASCII.GetString(Data, IvOffset, IvLength);
            if (!DLinkCrypto.TryHexDecode(IvText, out var Iv) || (Iv.Length != 16))
                return null;

            foreach (var Key in KnownKeys)
            {
                var Plain = DLinkCrypto.OpenSslDecrypt(Data, CipherOffset, (int)CipherLength,
                    Key.Password, true, false, Iv);
                if ((Plain == null) || (Plain.Length < Magic.Length) || !DLinkCrypto.StartsWith(Plain, 0, Magic))
                    continue;

                return new DLinkMh01Image(Key.Description, Iv, (int)CipherLength, Plain);
            }

            return null;
        }
    }
}
