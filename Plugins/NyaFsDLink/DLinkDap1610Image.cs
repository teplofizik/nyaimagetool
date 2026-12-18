using System;

namespace NyaFsDLink
{
    /// <summary>
    /// D-Link DAP-1610 B1 firmware: OpenSSL "Salted__" blob at offset 0,
    /// AES-256-CBC with SHA-256 EVP_BytesToKey and the public delink password;
    /// the plaintext is a TAR archive ("ustar" at offset 0x101).
    /// Algorithm/key: devttys0/delink (MIT).
    /// </summary>
    public sealed class DLinkDap1610Image
    {
        private const string Password = "2c3b6fa78bd60b41bb0796fef4b058b0";
        private const int TarMagicOffset = 0x101;

        public readonly bool Correct;
        public readonly byte[] Decrypted;

        private DLinkDap1610Image(byte[] Decrypted)
        {
            this.Decrypted = Decrypted;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static DLinkDap1610Image TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 32) || !DLinkCrypto.HasMagic(Data, 0, "Salted__"))
                return null;

            var Plain = DLinkCrypto.OpenSslDecrypt(Data, 0, Data.Length, Password, true, true);
            if ((Plain == null) || (Plain.Length < TarMagicOffset + 5))
                return null;
            if (!DLinkCrypto.HasMagic(Plain, TarMagicOffset, "ustar"))
                return null;

            return new DLinkDap1610Image(Plain);
        }
    }
}
