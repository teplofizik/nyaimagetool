using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsDLink
{
    /// <summary>
    /// D-Link R95/M95/R36/M36 camera firmware: OpenSSL "Salted__" blob at
    /// offset 0 or 512, AES-256-CBC with SHA-256 EVP_BytesToKey and one of four
    /// known passwords; the plaintext is a flattened device tree (FDT magic).
    /// Keys/algorithm: devttys0/delink (MIT).
    /// </summary>
    public sealed class DLinkR95Image
    {
        private static readonly byte[] DtbMagic = { 0xD0, 0x0D, 0xFE, 0xED };

        private static readonly KeyEntry[] KnownKeys =
        {
            new KeyEntry("CAD1C42B11F1982FFA94B6A24C260A43", "R36"),
            new KeyEntry("A11E331C15CE73ABA8E06171A11D2FB6", "M36"),
            new KeyEntry("BE81AE1B6F523AC7164C4FD67B6BD8FD", "R95"),
            new KeyEntry("91A9A3AF2218F4EA60AC37D5835EB318", "M95")
        };

        private sealed class KeyEntry
        {
            public readonly string Password;
            public readonly string Model;

            public KeyEntry(string Password, string Model)
            {
                this.Password = Password;
                this.Model = Model;
            }
        }

        public readonly bool Correct;
        public readonly string Model;
        public readonly int CipherOffset;
        public readonly byte[] Decrypted;

        private DLinkR95Image(string Model, int CipherOffset, byte[] Decrypted)
        {
            this.Model = Model;
            this.CipherOffset = CipherOffset;
            this.Decrypted = Decrypted;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static DLinkR95Image TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 32))
                return null;

            var Offset = 0;
            if ((Data.Length >= 520) && DLinkCrypto.HasMagic(Data, 512, "Salted__"))
                Offset = 512;
            else if (!DLinkCrypto.HasMagic(Data, 0, "Salted__"))
                return null;

            foreach (var Key in KnownKeys)
            {
                var Plain = DLinkCrypto.OpenSslDecrypt(Data, Offset, Data.Length - Offset,
                    Key.Password, true, true);
                if ((Plain == null) || (Plain.Length < DtbMagic.Length) ||
                    !DLinkCrypto.StartsWith(Plain, 0, DtbMagic))
                    continue;

                return new DLinkR95Image(Key.Model, Offset, Plain);
            }

            return null;
        }
    }
}
