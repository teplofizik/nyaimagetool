using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace NyaFsSercomm
{
    /// <summary>
    /// Sercomm firmware image (Speedport W724V Type C, Entry 2, Neo, RV6699 and
    /// other Sercomm-made routers).
    ///
    /// 0xA0-byte header, then an AES-256-CBC encrypted "stage 2" image. Two
    /// header layouts exist; keys are derived (no vendor secret):
    ///
    /// Type 1:
    ///   0x00  32 zero bytes
    ///   0x20  firmware version (ASCII, NUL padded to 32)
    ///   0x40  IV (32 bytes, first 16 used)
    ///   0x60  32 zero bytes
    ///   0x80  payload size (ASCII decimal, NUL padded to 32)
    ///   key = MD5(zeros32 + version) || MD5(size + version)
    ///
    /// Type 2:
    ///   0x00  SHA-256 of (zeros32 + header[0x20..0xA0] + body)
    ///   0x20  firmware version
    ///   0x40  key factor (32 bytes)
    ///   0x60  IV (32 bytes)
    ///   0x80  payload size
    ///   key = permute(hexdigest(MD5(MD5(key factor + version) ||
    ///                MD5(fixed1 + version) || MD5(fixed2 + version))))
    ///
    /// Stage 2 (decrypted) = 128-byte device header, SHA-256 of body, then a gzip
    /// stream of records: name[32], size[32 ASCII], version[32], pad[32], data.
    ///
    /// Algorithm reverse engineered by Psychotropos/sercomm_fwutils (MIT).
    /// </summary>
    public sealed class SercommImage
    {
        public const int HeaderSize = 0xA0;
        public const int MaxImageSize = 512 * 1024 * 1024;

        private const string Fixed1 = "b7293e8150d1330c6c3d93f2fa81331b";
        private const string Fixed2 = "83f323b7132703029da5f4a9daa72a60";
        private const string Permutation = "26aejsw37bfktx48chmuy59dipvz";

        public enum Variant
        {
            Unknown,
            Type1,
            Type2
        }

        public sealed class Block
        {
            public string Name;
            public string Version;
            public int Size;
            public byte[] Data;
        }

        public readonly bool Correct;
        public readonly Variant Type;
        public readonly string FirmwareVersion;
        public readonly long PayloadSize;
        public readonly bool DigestValid;
        public readonly byte[] DeviceHeader;
        public readonly byte[] Stage2;
        public readonly Block[] Blocks;

        private SercommImage(Variant Type, string FirmwareVersion, long PayloadSize, bool DigestValid,
            byte[] DeviceHeader, byte[] Stage2, Block[] Blocks)
        {
            this.Type = Type;
            this.FirmwareVersion = FirmwareVersion;
            this.PayloadSize = PayloadSize;
            this.DigestValid = DigestValid;
            this.DeviceHeader = DeviceHeader;
            this.Stage2 = Stage2;
            this.Blocks = Blocks;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data, false) != null;

        public static SercommImage TryParse(byte[] Data, bool Decode = true)
        {
            if ((Data == null) || (Data.Length <= HeaderSize) || (Data.Length > MaxImageSize))
                return null;

            var Type = DetectType(Data);
            if (Type == Variant.Unknown)
                return null;

            var Version = ReadAscii(Data, 0x20, 32);
            var SizeField = ReadAscii(Data, 0x80, 32);
            if (!Int64.TryParse(SizeField, out var PayloadSize))
                return null;
            if ((PayloadSize <= 0) || (PayloadSize > Data.Length))
                return null;

            var DigestValid = Type == Variant.Type2 ? VerifyType2Digest(Data) : true;

            byte[] Stage2 = null;
            byte[] DeviceHeader = null;
            var Blocks = Array.Empty<Block>();

            if (Decode)
            {
                var Key = Type == Variant.Type1
                    ? Type1Key(Version, PayloadSize)
                    : Type2Key(Version, Data, 0x40);

                var Iv = new byte[16];
                Buffer.BlockCopy(Data, (int)(Type == Variant.Type1 ? 0x40 : 0x60), Iv, 0, 16);

                var Cipher = new byte[Data.Length - HeaderSize];
                Buffer.BlockCopy(Data, HeaderSize, Cipher, 0, Cipher.Length);

                var Plain = Decrypt(Cipher, Key, Iv);
                if ((Plain == null) || (Plain.Length < PayloadSize))
                    return null;

                Stage2 = new byte[PayloadSize];
                Buffer.BlockCopy(Plain, 0, Stage2, 0, (int)PayloadSize);

                if (Stage2.Length > HeaderSize)
                {
                    DeviceHeader = new byte[128];
                    Buffer.BlockCopy(Stage2, 0, DeviceHeader, 0, 128);
                    Blocks = ExtractBlocks(Stage2);
                }
            }

            return new SercommImage(Type, Version, PayloadSize, DigestValid,
                DeviceHeader, Stage2, Blocks);
        }

        private static Variant DetectType(byte[] Data)
        {
            // Type 1: first and third 32-byte fields are zero, version printable.
            var ZeroStart = IsZero(Data, 0, 32);
            var ZeroMiddle = IsZero(Data, 0x60, 32);
            var Version = ReadAscii(Data, 0x20, 32);
            if (ZeroStart && ZeroMiddle && IsPrintable(Version))
                return Variant.Type1;

            // Type 2: digest over (zeros32 + header[0x20..] + body).
            if (!IsZero(Data, 0, 32) && IsPrintable(Version) && VerifyType2Digest(Data))
                return Variant.Type2;

            return Variant.Unknown;
        }

        private static bool VerifyType2Digest(byte[] Data)
        {
            using (var Sha = SHA256.Create())
            {
                var Zero = new byte[32];
                Sha.TransformBlock(Zero, 0, Zero.Length, null, 0);
                Sha.TransformBlock(Data, 32, Data.Length - 32, null, 0);
                Sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                for (var I = 0; I < 32; I++)
                    if (Sha.Hash[I] != Data[I])
                        return false;
            }
            return true;
        }

        private static byte[] Type1Key(string Version, long PayloadSize)
        {
            var Zero = new byte[32];
            var VersionField = NullPad(Version, 32);

            var First = Md5(Concat(Zero, VersionField));
            var Second = Md5(Concat(NullPad(PayloadSize.ToString(), 32), VersionField));

            var Key = new byte[32];
            Buffer.BlockCopy(First, 0, Key, 0, 16);
            Buffer.BlockCopy(Second, 0, Key, 16, 16);
            return Key;
        }

        private static byte[] Type2Key(string Version, byte[] Data, int KeyFactorOffset)
        {
            var VersionField = NullPad(Version, 32);
            var Factor = new byte[32];
            Buffer.BlockCopy(Data, KeyFactorOffset, Factor, 0, 32);

            var First = Md5(Concat(Factor, VersionField));
            var Second = Md5(Concat(NullPad(Fixed1, 32), VersionField));
            var Third = Md5(Concat(NullPad(Fixed2, 32), VersionField));
            var Final = Md5(Concat(Concat(First, Second), Third));

            var Hex = SercommHexDigest(Final);
            var Key = new byte[Hex.Length];
            for (var I = 0; I < Hex.Length; I++)
                Key[I] = (byte)Permutation[Hex[I] % Permutation.Length];

            // The scheme yields 32 bytes for 16-byte MD5 output; guard either way.
            if (Key.Length != 32)
            {
                var FixedKey = new byte[32];
                Buffer.BlockCopy(Key, 0, FixedKey, 0, Math.Min(32, Key.Length));
                return FixedKey;
            }
            return Key;
        }

        /// <summary>Sercomm's odd hex digest: leading zero of a byte is replaced by a NUL byte.</summary>
        private static byte[] SercommHexDigest(byte[] Data)
        {
            var Result = new List<byte>(Data.Length * 2);
            foreach (var Value in Data)
            {
                var Hex = Value.ToString("x2");
                if (Hex[0] == '0')
                {
                    Result.Add((byte)Hex[1]);
                    Result.Add(0);
                }
                else
                {
                    Result.Add((byte)Hex[0]);
                    Result.Add((byte)Hex[1]);
                }
            }
            return Result.ToArray();
        }

        private static Block[] ExtractBlocks(byte[] Stage2)
        {
            var Result = new List<Block>();
            if (Stage2.Length <= HeaderSize)
                return Result.ToArray();

            try
            {
                using (var Input = new MemoryStream(Stage2, HeaderSize, Stage2.Length - HeaderSize))
                using (var Gzip = new GZipStream(Input, CompressionMode.Decompress))
                {
                    while (true)
                    {
                        var NameBytes = ReadExactly(Gzip, 32);
                        if (NameBytes == null)
                            break;

                        var Name = TrimZero(NameBytes);
                        if (String.IsNullOrEmpty(Name))
                            break;

                        var SizeBytes = ReadExactly(Gzip, 32);
                        var VersionBytes = ReadExactly(Gzip, 32);
                        var Pad = ReadExactly(Gzip, 32);
                        if ((SizeBytes == null) || (VersionBytes == null) || (Pad == null))
                            break;

                        if (!Int32.TryParse(TrimZero(SizeBytes), out var Size) || (Size < 0))
                            break;

                        var Data = ReadExactly(Gzip, Size);
                        if (Data == null)
                            break;

                        Result.Add(new Block
                        {
                            Name = Name,
                            Version = TrimZero(VersionBytes),
                            Size = Size,
                            Data = Data
                        });
                    }
                }
            }
            catch
            {
                // Keep the blocks decoded so far.
            }

            return Result.ToArray();
        }

        private static byte[] Decrypt(byte[] Cipher, byte[] Key, byte[] Iv)
        {
            try
            {
                using (var Engine = System.Security.Cryptography.Aes.Create())
                {
                    Engine.Mode = CipherMode.CBC;
                    // Vendor images append a trailer after the padded stage 2, so
                    // PKCS7 validation would reject valid images; the declared
                    // payload size is authoritative.
                    Engine.Padding = PaddingMode.None;
                    Engine.Key = Key;
                    Engine.IV = Iv;
                    using (var Decryptor = Engine.CreateDecryptor())
                        return Decryptor.TransformFinalBlock(Cipher, 0, Cipher.Length);
                }
            }
            catch
            {
                return null;
            }
        }

        private static byte[] ReadExactly(Stream Stream, int Length)
        {
            var Buffer = new byte[Length];
            var Read = 0;
            while (Read < Length)
            {
                var Got = Stream.Read(Buffer, Read, Length - Read);
                if (Got <= 0)
                    return null;
                Read += Got;
            }
            return Buffer;
        }

        public static byte[] NullPad(string Value, int Length)
        {
            var Result = new byte[Length];
            if (String.IsNullOrEmpty(Value))
                return Result;
            var Bytes = Encoding.ASCII.GetBytes(Value);
            Buffer.BlockCopy(Bytes, 0, Result, 0, Math.Min(Bytes.Length, Length));
            return Result;
        }

        private static string ReadAscii(byte[] Data, int Offset, int Length)
        {
            var End = Offset;
            var Limit = Math.Min(Data.Length, Offset + Length);
            while ((End < Limit) && (Data[End] != 0))
                End++;
            return Encoding.ASCII.GetString(Data, Offset, End - Offset);
        }

        private static string TrimZero(byte[] Data)
        {
            var End = Array.IndexOf(Data, (byte)0);
            if (End < 0)
                End = Data.Length;
            return Encoding.ASCII.GetString(Data, 0, End);
        }

        private static bool IsZero(byte[] Data, int Offset, int Length)
        {
            for (var I = 0; I < Length; I++)
                if ((Offset + I >= Data.Length) || (Data[Offset + I] != 0))
                    return false;
            return true;
        }

        private static bool IsPrintable(string Value)
        {
            if (String.IsNullOrEmpty(Value))
                return false;
            foreach (var Symbol in Value)
                if ((Symbol < 0x20) || (Symbol > 0x7E))
                    return false;
            return true;
        }

        private static byte[] Md5(byte[] Data)
        {
            using (var Hash = MD5.Create())
                return Hash.ComputeHash(Data);
        }

        private static byte[] Concat(byte[] A, byte[] B)
        {
            var Result = new byte[A.Length + B.Length];
            Buffer.BlockCopy(A, 0, Result, 0, A.Length);
            Buffer.BlockCopy(B, 0, Result, A.Length, B.Length);
            return Result;
        }
    }
}
