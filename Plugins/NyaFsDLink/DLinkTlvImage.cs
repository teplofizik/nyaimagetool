using System;
using System.Security.Cryptography;
using System.Text;

namespace NyaFsDLink
{
    /// <summary>
    /// D-Link TLV camera/AP firmware (magic 64 80 19 40): 0x74-byte header with
    /// model (offset 4, 32-byte C string) and board id (offset 36, 32-byte
    /// C string), then OpenSSL "Salted__" ciphertext. Password =
    /// lowercase hex HMAC-SHA1(key=board_id, message=model); AES-256-CBC with
    /// MD5 EVP_BytesToKey. Algorithm: devttys0/delink (MIT).
    /// </summary>
    public sealed class DLinkTlvImage
    {
        public const int HeaderSize = 0x74;
        public const int ModelOffset = 4;
        public const int BoardIdOffset = 36;
        public const int StringSize = 0x20;

        private static readonly byte[] Magic = { 0x64, 0x80, 0x19, 0x40 };

        public readonly bool Correct;
        public readonly string Model;
        public readonly string BoardId;
        public readonly string Key;
        public readonly byte[] Decrypted;

        private DLinkTlvImage(string Model, string BoardId, string Key, byte[] Decrypted)
        {
            this.Model = Model;
            this.BoardId = BoardId;
            this.Key = Key;
            this.Decrypted = Decrypted;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static DLinkTlvImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length <= HeaderSize))
                return null;
            if (!DLinkCrypto.StartsWith(Data, 0, Magic))
                return null;

            var ModelBytes = ReadCString(Data, ModelOffset, StringSize);
            var BoardBytes = ReadCString(Data, BoardIdOffset, StringSize);
            if ((ModelBytes.Length == 0) || (BoardBytes.Length == 0))
                return null;

            var Key = HmacSha1Hex(BoardBytes, ModelBytes);
            var Plain = DLinkCrypto.OpenSslDecrypt(Data, HeaderSize, Data.Length - HeaderSize,
                Key, false, true);
            if ((Plain == null) || (Plain.Length == 0))
                return null;

            return new DLinkTlvImage(Encoding.ASCII.GetString(ModelBytes),
                Encoding.ASCII.GetString(BoardBytes), Key, Plain);
        }

        private static byte[] ReadCString(byte[] Data, int Offset, int MaxLength)
        {
            var End = Offset;
            var Limit = Math.Min(Offset + MaxLength, Data.Length);
            while ((End < Limit) && (Data[End] != 0))
                End++;
            var Result = new byte[End - Offset];
            if (Result.Length > 0)
                Buffer.BlockCopy(Data, Offset, Result, 0, Result.Length);
            return Result;
        }

        private static string HmacSha1Hex(byte[] Key, byte[] Message)
        {
            using (var Hmac = new HMACSHA1(Key))
            {
                var Hash = Hmac.ComputeHash(Message);
                return Convert.ToHexString(Hash).ToLowerInvariant();
            }
        }
    }
}
