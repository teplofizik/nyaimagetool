using System;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace NyaFsLuks
{
    /// <summary>
    /// LUKS1 primitives (PBKDF2-HMAC, the anti-forensic splitter and AES-XTS).
    /// Everything is implemented locally so the plugin has no external crypto dependency.
    /// </summary>
    internal static class LuksCrypto
    {
        public const int SectorSize = 512;

        public static bool IsSupportedHash(string Hash) =>
            Normalize(Hash) is "sha1" or "sha256" or "sha512";

        public static int HashSize(string Hash) => Normalize(Hash) switch
        {
            "sha1" => 20,
            "sha256" => 32,
            "sha512" => 64,
            _ => throw new NotSupportedException("Unsupported LUKS hash: " + Hash)
        };

        public static HashAlgorithmName HashName(string Hash) => Normalize(Hash) switch
        {
            "sha1" => HashAlgorithmName.SHA1,
            "sha256" => HashAlgorithmName.SHA256,
            "sha512" => HashAlgorithmName.SHA512,
            _ => throw new NotSupportedException("Unsupported LUKS hash: " + Hash)
        };

        public static byte[] Pbkdf2(byte[] Password, byte[] Salt, int Iterations, int Length, string Hash) =>
            Rfc2898DeriveBytes.Pbkdf2(Password, Salt, Iterations, HashName(Hash), Length);

        /// <summary>Verify the volume key against the LUKS header MK digest.</summary>
        public static bool VerifyMasterKey(byte[] MasterKey, byte[] DigestSalt, uint DigestIterations,
            byte[] Digest, string Hash)
        {
            if ((MasterKey == null) || (Digest == null) || (Digest.Length == 0) || (DigestIterations == 0))
                return false;

            var Check = Rfc2898DeriveBytes.Pbkdf2(MasterKey, DigestSalt, (int)DigestIterations,
                HashName(Hash), Digest.Length);

            return CryptographicOperations.FixedTimeEquals(Check, Digest);
        }

        /// <summary>
        /// Merge the AF-split keyslot material into the volume key.
        ///
        /// cryptsetup's AF_merge XORs every stripe and diffuses the running block with
        /// SHA-(BE32(blockIndex) || block).  The index is the hash block index *inside*
        /// the key block (always 0 for the 32-byte LUKS1 keys used here), not the stripe.
        /// </summary>
        public static byte[] AfMerge(byte[] Material, int KeyBytes, int Stripes, string Hash)
        {
            if ((Material == null) || (KeyBytes <= 0) || (Stripes <= 0))
                throw new ArgumentException("Invalid AF parameters");

            var Required = (long)KeyBytes * Stripes;
            if (Required > Material.Length)
                throw new ArgumentException("AF material is too short");

            var Buffer = new byte[KeyBytes];

            for (int I = 0; I < Stripes - 1; I++)
            {
                int Base = I * KeyBytes;
                for (int J = 0; J < KeyBytes; J++)
                    Buffer[J] ^= Material[Base + J];

                Diffuse(Buffer, Hash);
            }

            var Result = new byte[KeyBytes];
            int Last = (Stripes - 1) * KeyBytes;
            for (int J = 0; J < KeyBytes; J++)
                Result[J] = (byte)(Material[Last + J] ^ Buffer[J]);

            return Result;
        }

        /// <summary>In-place diffuse of one AF block (hash block index starts at 0).</summary>
        private static void Diffuse(byte[] Buffer, string Hash)
        {
            int DigestSize = HashSize(Hash);
            int Block = 0;

            for (int Pos = 0; Pos < Buffer.Length; Pos += DigestSize, Block++)
            {
                int Length = Math.Min(DigestSize, Buffer.Length - Pos);
                var Input = new byte[4 + Length];
                BinaryPrimitives.WriteUInt32BigEndian(Input, (uint)Block);
                System.Buffer.BlockCopy(Buffer, Pos, Input, 4, Length);

                var Digest = HashData(Hash, Input);
                System.Buffer.BlockCopy(Digest, 0, Buffer, Pos, Length);
            }
        }

        private static byte[] HashData(string Hash, byte[] Data) => Normalize(Hash) switch
        {
            "sha1" => SHA1.HashData(Data),
            "sha256" => SHA256.HashData(Data),
            "sha512" => SHA512.HashData(Data),
            _ => throw new NotSupportedException("Unsupported LUKS hash: " + Hash)
        };

        /// <summary>
        /// AES-XTS decryption of whole 512-byte sectors (plain64 IV: little-endian
        /// 64-bit sector number in the first 8 bytes of the 16-byte tweak input).
        /// </summary>
        public static byte[] XtsDecrypt(byte[] Key, byte[] Data, long FirstSector)
        {
            if ((Key == null) || ((Key.Length != 32) && (Key.Length != 64)))
                throw new ArgumentException("XTS key must be 32 or 64 bytes");

            if ((Data == null) || ((Data.Length % SectorSize) != 0))
                throw new ArgumentException("XTS data must be a multiple of 512 bytes");

            int Half = Key.Length / 2;

            using var AesData = Aes.Create();
            AesData.Mode = CipherMode.ECB;
            AesData.Padding = PaddingMode.None;
            AesData.Key = Key[..Half];

            using var AesTweak = Aes.Create();
            AesTweak.Mode = CipherMode.ECB;
            AesTweak.Padding = PaddingMode.None;
            AesTweak.Key = Key[Half..];

            using var Decryptor = AesData.CreateDecryptor();
            using var Encryptor = AesTweak.CreateEncryptor();

            var Iv = new byte[16];
            var Tweak = new byte[16];
            var TweakStream = new byte[SectorSize];
            var Xored = new byte[SectorSize];
            var Decrypted = new byte[SectorSize];

            for (int Offset = 0, Sector = 0; Offset < Data.Length; Offset += SectorSize, Sector++)
            {
                Array.Clear(Iv, 0, Iv.Length);
                BinaryPrimitives.WriteInt64LittleEndian(Iv, FirstSector + Sector);
                Encryptor.TransformBlock(Iv, 0, 16, Tweak, 0);

                for (int Block = 0; Block < SectorSize; Block += 16)
                {
                    Buffer.BlockCopy(Tweak, 0, TweakStream, Block, 16);
                    MulAlpha(Tweak);
                }

                for (int I = 0; I < SectorSize; I++)
                    Xored[I] = (byte)(Data[Offset + I] ^ TweakStream[I]);

                Decryptor.TransformBlock(Xored, 0, SectorSize, Decrypted, 0);

                for (int I = 0; I < SectorSize; I++)
                    Data[Offset + I] = (byte)(Decrypted[I] ^ TweakStream[I]);
            }

            return Data;
        }

        /// <summary>Multiply a 16-byte XTS tweak by x in GF(2^128).</summary>
        private static void MulAlpha(byte[] Tweak)
        {
            int Carry = 0;
            for (int I = 0; I < Tweak.Length; I++)
            {
                int Value = Tweak[I];
                Tweak[I] = (byte)((Value << 1) | Carry);
                Carry = (Value >> 7) & 1;
            }

            if (Carry != 0)
                Tweak[0] ^= 0x87;
        }

        private static string Normalize(string Hash) => (Hash ?? "").Trim().ToLowerInvariant();
    }
}



