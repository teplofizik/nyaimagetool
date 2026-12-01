using System;
using System.Security.Cryptography;
using System.Text;

namespace NyaFsAndroid
{
    /// <summary>
    /// Samsung DHTB boot container (Galaxy Tab A / SM-T280 class devices).
    ///
    /// 512-byte header, then an `ANDROID!` boot image:
    ///   0x000  "DHTB" + u32 LE version (1)
    ///   0x008  SHA-256 of the payload (32 bytes)
    ///   0x028  zeros
    ///   0x030  u32 LE payload size
    ///   0x200  payload (ANROID! v0 boot image, usually ending with
    ///          "SEANDROIDENFORCE" + FF FF FF FF)
    ///
    /// Some images append a vendor trailer after the payload (e.g. 660 bytes on
    /// the SM-T280 build) which repeats hashes and is preserved as-is.
    /// </summary>
    public sealed class DhtbImage
    {
        public const int HeaderSize = 0x200;
        public const int DigestOffset = 8;
        public const int DigestSize = 32;
        public const int PayloadSizeOffset = 0x30;

        private static readonly byte[] Magic = { (byte)'D', (byte)'H', (byte)'T', (byte)'B', 0x01, 0x00, 0x00, 0x00 };
        private static readonly byte[] AndroidMagic = Encoding.ASCII.GetBytes("ANDROID!");

        public readonly bool Correct;
        public readonly uint Version;
        public readonly int PayloadOffset;
        public readonly int PayloadSize;
        public readonly int TrailerSize;
        public readonly bool ShaValid;
        public readonly string Sha256;
        public readonly bool AndroidPayload;

        private DhtbImage(uint Version, int PayloadSize, int TrailerSize, bool ShaValid,
            string Sha256, bool AndroidPayload)
        {
            this.Version = Version;
            this.PayloadOffset = HeaderSize;
            this.PayloadSize = PayloadSize;
            this.TrailerSize = TrailerSize;
            this.ShaValid = ShaValid;
            this.Sha256 = Sha256;
            this.AndroidPayload = AndroidPayload;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data, false) != null;

        /// <summary>Cheap check that only needs the 512-byte header.</summary>
        public static bool HasSignature(byte[] Head) => MatchAt(Head, 0, Magic);

        /// <summary>Payload size from the header, or 0.</summary>
        public static int ReadPayloadSize(byte[] Head) =>
            ((Head == null) || (Head.Length < PayloadSizeOffset + 4))
                ? 0
                : (int)ReadU32(Head, PayloadSizeOffset);

        public static DhtbImage TryParse(byte[] Data, bool Verify = true) =>
            TryParse(Data, (Data == null) ? 0 : Data.Length, Verify);

        /// <summary>
        /// Parse from the header (and optionally the payload); <paramref name="TotalLength"/>
        /// is the real file size, so a header-only prefix is enough.
        /// </summary>
        public static DhtbImage TryParse(byte[] Data, long TotalLength, bool Verify)
        {
            if ((Data == null) || (Data.Length < HeaderSize) || (TotalLength < HeaderSize + 8))
                return null;
            if (!MatchAt(Data, 0, Magic))
                return null;

            var PayloadSize = ReadPayloadSize(Data);
            if ((PayloadSize <= 0) || ((long)HeaderSize + PayloadSize > TotalLength))
                return null;

            var Version = ReadU32(Data, 4);
            var TrailerSize = (int)Math.Max(0, TotalLength - HeaderSize - PayloadSize);
            var AndroidPayload = MatchAt(Data, HeaderSize, AndroidMagic);

            var Stored = new byte[DigestSize];
            Buffer.BlockCopy(Data, DigestOffset, Stored, 0, DigestSize);

            bool ShaValid = false;
            if (Verify && (Data.Length >= HeaderSize + PayloadSize))
            {
                using (var Sha = SHA256.Create())
                {
                    Sha.TransformBlock(Data, HeaderSize, PayloadSize, null, 0);
                    Sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    ShaValid = SameBytes(Sha.Hash, Stored);
                }
            }

            return new DhtbImage(Version, PayloadSize, TrailerSize, ShaValid,
                ToHex(Stored), AndroidPayload);
        }

        private static bool SameBytes(byte[] A, byte[] B)
        {
            if ((A == null) || (B == null) || (A.Length != B.Length))
                return false;
            for (var I = 0; I < A.Length; I++)
                if (A[I] != B[I])
                    return false;
            return true;
        }

        private static string ToHex(byte[] Data)
        {
            var Builder = new StringBuilder(Data.Length * 2);
            foreach (var Value in Data)
                Builder.Append(Value.ToString("x2"));
            return Builder.ToString();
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

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
