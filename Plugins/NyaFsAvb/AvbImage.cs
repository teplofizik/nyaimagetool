using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAvb
{
    /// <summary>
    /// Android Verified Boot 2.0 vbmeta image (AVB0). The image is a 256-byte
    /// header followed by an authentication block (hash + signature) and an
    /// auxiliary block (public key + descriptors). All integers are big-endian.
    /// </summary>
    public sealed class AvbImage
    {
        public const int HeaderSize = 256;
        private static readonly byte[] Magic = { (byte)'A', (byte)'V', (byte)'B', (byte)'0' };

        public enum DescriptorTag : ulong
        {
            Property = 0,
            Hashtree = 1,
            Hash = 2,
            KernelCmdline = 3,
            ChainPartition = 4
        }

        public abstract class Descriptor
        {
            public DescriptorTag Tag;
            public ulong RawTag;
            public long Offset;
            public byte[] Body;

            public virtual string TagName => Tag.ToString();
        }

        public sealed class PropertyDescriptor : Descriptor
        {
            public string Key;
            public byte[] Value;
        }

        public sealed class HashDescriptor : Descriptor
        {
            public ulong ImageSize;
            public string HashAlgorithm;
            public string PartitionName;
            public byte[] Salt;
            public byte[] Digest;
            public uint Flags;
        }

        public sealed class HashtreeDescriptor : Descriptor
        {
            public uint DmVerityVersion;
            public ulong ImageSize;
            public ulong TreeOffset;
            public ulong TreeSize;
            public uint DataBlockSize;
            public uint HashBlockSize;
            public uint FecNumRoots;
            public ulong FecOffset;
            public ulong FecSize;
            public string HashAlgorithm;
            public string PartitionName;
            public byte[] Salt;
            public byte[] Digest;
            public uint Flags;
        }

        public sealed class KernelCmdlineDescriptor : Descriptor
        {
            public uint Flags;
            public string CommandLine;
        }

        public sealed class ChainPartitionDescriptor : Descriptor
        {
            public uint RollbackIndexLocation;
            public string PartitionName;
            public byte[] PublicKey;
        }

        public sealed class UnknownDescriptor : Descriptor
        {
        }

        public readonly bool Correct;
        public readonly uint RequiredVersionMajor;
        public readonly uint RequiredVersionMinor;
        public readonly ulong AuthenticationSize;
        public readonly ulong AuxiliarySize;
        public readonly uint AlgorithmType;
        public readonly ulong HashOffset;
        public readonly ulong HashSize;
        public readonly ulong SignatureOffset;
        public readonly ulong SignatureSize;
        public readonly ulong PublicKeyOffset;
        public readonly ulong PublicKeySize;
        public readonly ulong PublicKeyMetadataOffset;
        public readonly ulong PublicKeyMetadataSize;
        public readonly ulong DescriptorsOffset;
        public readonly ulong DescriptorsSize;
        public readonly ulong RollbackIndex;
        public readonly uint Flags;
        public readonly uint RollbackIndexLocation;
        public readonly string ReleaseString;

        public readonly byte[] Hash;
        public readonly byte[] Signature;
        public readonly byte[] PublicKey;
        public readonly byte[] PublicKeyMetadata;
        public readonly Descriptor[] Descriptors;

        private AvbImage(uint RequiredVersionMajor, uint RequiredVersionMinor,
            ulong AuthenticationSize, ulong AuxiliarySize, uint AlgorithmType,
            ulong HashOffset, ulong HashSize, ulong SignatureOffset, ulong SignatureSize,
            ulong PublicKeyOffset, ulong PublicKeySize, ulong PublicKeyMetadataOffset, ulong PublicKeyMetadataSize,
            ulong DescriptorsOffset, ulong DescriptorsSize, ulong RollbackIndex, uint Flags, uint RollbackIndexLocation,
            string ReleaseString, byte[] Hash, byte[] Signature, byte[] PublicKey, byte[] PublicKeyMetadata,
            Descriptor[] Descriptors)
        {
            this.RequiredVersionMajor = RequiredVersionMajor;
            this.RequiredVersionMinor = RequiredVersionMinor;
            this.AuthenticationSize = AuthenticationSize;
            this.AuxiliarySize = AuxiliarySize;
            this.AlgorithmType = AlgorithmType;
            this.HashOffset = HashOffset;
            this.HashSize = HashSize;
            this.SignatureOffset = SignatureOffset;
            this.SignatureSize = SignatureSize;
            this.PublicKeyOffset = PublicKeyOffset;
            this.PublicKeySize = PublicKeySize;
            this.PublicKeyMetadataOffset = PublicKeyMetadataOffset;
            this.PublicKeyMetadataSize = PublicKeyMetadataSize;
            this.DescriptorsOffset = DescriptorsOffset;
            this.DescriptorsSize = DescriptorsSize;
            this.RollbackIndex = RollbackIndex;
            this.Flags = Flags;
            this.RollbackIndexLocation = RollbackIndexLocation;
            this.ReleaseString = ReleaseString;
            this.Hash = Hash;
            this.Signature = Signature;
            this.PublicKey = PublicKey;
            this.PublicKeyMetadata = PublicKeyMetadata;
            this.Descriptors = Descriptors;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static AvbImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize))
                return null;

            for (var I = 0; I < Magic.Length; I++)
                if (Data[I] != Magic[I])
                    return null;

            var Major = ReadU32(Data, 4);
            var Minor = ReadU32(Data, 8);
            var AuthSize = ReadU64(Data, 12);
            var AuxSize = ReadU64(Data, 20);
            var Algorithm = ReadU32(Data, 28);

            if ((Major != 1) || (Minor > 2))
                return null;
            if ((AuthSize % 64 != 0) || (AuxSize % 64 != 0))
                return null;
            if (AuthSize > (ulong)Data.Length || AuxSize > (ulong)Data.Length ||
                AuthSize + AuxSize > (ulong)Data.Length - HeaderSize)
                return null;

            var HashOffset = ReadU64(Data, 32);
            var HashSize = ReadU64(Data, 40);
            var SignatureOffset = ReadU64(Data, 48);
            var SignatureSize = ReadU64(Data, 56);
            var PublicKeyOffset = ReadU64(Data, 64);
            var PublicKeySize = ReadU64(Data, 72);
            var PublicKeyMetadataOffset = ReadU64(Data, 80);
            var PublicKeyMetadataSize = ReadU64(Data, 88);
            var DescriptorsOffset = ReadU64(Data, 96);
            var DescriptorsSize = ReadU64(Data, 104);
            var RollbackIndex = ReadU64(Data, 112);
            var Flags = ReadU32(Data, 120);
            var RollbackIndexLocation = ReadU32(Data, 124);
            var Release = ReadCString(Data, 128, 48);

            if (!Fits(HashOffset, HashSize, AuthSize) ||
                !Fits(SignatureOffset, SignatureSize, AuthSize) ||
                !Fits(PublicKeyOffset, PublicKeySize, AuxSize) ||
                !Fits(PublicKeyMetadataOffset, PublicKeyMetadataSize, AuxSize) ||
                !Fits(DescriptorsOffset, DescriptorsSize, AuxSize))
                return null;

            var AuthStart = HeaderSize;
            var AuxStart = HeaderSize + (long)AuthSize;

            var Hash = Copy(Data, AuthStart + (long)HashOffset, (int)HashSize);
            var Signature = Copy(Data, AuthStart + (long)SignatureOffset, (int)SignatureSize);
            var PublicKey = Copy(Data, AuxStart + (long)PublicKeyOffset, (int)PublicKeySize);
            var PublicKeyMetadata = Copy(Data, AuxStart + (long)PublicKeyMetadataOffset, (int)PublicKeyMetadataSize);

            var Descriptors = ParseDescriptors(Data, AuxStart + (long)DescriptorsOffset, (long)DescriptorsSize);
            if (Descriptors == null)
                return null;

            return new AvbImage(Major, Minor, AuthSize, AuxSize, Algorithm,
                HashOffset, HashSize, SignatureOffset, SignatureSize,
                PublicKeyOffset, PublicKeySize, PublicKeyMetadataOffset, PublicKeyMetadataSize,
                DescriptorsOffset, DescriptorsSize, RollbackIndex, Flags, RollbackIndexLocation,
                Release, Hash, Signature, PublicKey, PublicKeyMetadata, Descriptors);
        }

        public T[] GetDescriptors<T>() where T : Descriptor
        {
            var Result = new List<T>();
            foreach (var Descriptor in Descriptors)
                if (Descriptor is T Typed)
                    Result.Add(Typed);
            return Result.ToArray();
        }

        public string AlgorithmName
        {
            get
            {
                switch (AlgorithmType)
                {
                    case 0: return "NONE";
                    case 1: return "SHA256_RSA2048";
                    case 2: return "SHA256_RSA4096";
                    case 3: return "SHA256_RSA8192";
                    case 4: return "SHA512_RSA2048";
                    case 5: return "SHA512_RSA4096";
                    case 6: return "SHA512_RSA8192";
                    default: return "UNKNOWN_" + AlgorithmType;
                }
            }
        }

        public string HashAlgorithmName =>
            (AlgorithmType == 4) || (AlgorithmType == 5) || (AlgorithmType == 6) ? "sha512" : "sha256";

        public string FlagsDescription
        {
            get
            {
                if (Flags == 0)
                    return "0x0";

                var Parts = new List<string>();
                if ((Flags & 1) != 0)
                    Parts.Add("hashtree-disabled");
                if ((Flags & 2) != 0)
                    Parts.Add("verification-disabled");
                if (Parts.Count == 0)
                    Parts.Add("0x" + Flags.ToString("x"));
                return "0x" + Flags.ToString("x") + " (" + String.Join(", ", Parts) + ")";
            }
        }

        public static string Sanitize(byte[] Data)
        {
            if (Data == null)
                return "";

            var Text = new StringBuilder(Data.Length);
            foreach (var B in Data)
            {
                if ((B >= 0x20) && (B <= 0x7E))
                    Text.Append((char)B);
                else
                    Text.Append("\\x").Append(B.ToString("x2"));
            }
            return Text.ToString();
        }

        private static Descriptor[] ParseDescriptors(byte[] Data, long Start, long Size)
        {
            if ((Start < 0) || (Size < 0) || (Start + Size > Data.Length))
                return null;

            var Result = new List<Descriptor>();
            var Position = Start;
            var End = Start + Size;

            while (Position + 16 <= End)
            {
                var Tag = ReadU64(Data, Position);
                var Length = ReadU64(Data, Position + 8);
                if (Length > (ulong)(End - Position - 16))
                    return null;

                var BodyStart = Position + 16;
                var Body = new byte[Length];
                Buffer.BlockCopy(Data, (int)BodyStart, Body, 0, (int)Length);

                Descriptor Parsed;
                switch (Tag)
                {
                    case 0: Parsed = ParseProperty(Body); break;
                    case 1: Parsed = ParseHashtree(Body); break;
                    case 2: Parsed = ParseHash(Body); break;
                    case 3: Parsed = ParseKernelCmdline(Body); break;
                    case 4: Parsed = ParseChain(Body); break;
                    default: Parsed = new UnknownDescriptor(); break;
                }

                if (Parsed == null)
                    return null;

                Parsed.RawTag = Tag;
                Parsed.Tag = (DescriptorTag)Tag;
                Parsed.Offset = Position;
                Parsed.Body = Body;
                Result.Add(Parsed);

                Position += 16 + (long)Length;
            }

            return Result.ToArray();
        }

        private static Descriptor ParseProperty(byte[] Body)
        {
            if (Body.Length < 16)
                return null;

            var KeyLength = ReadU64(Body, 0);
            var ValueLength = ReadU64(Body, 8);
            if ((KeyLength > (ulong)Body.Length) || (ValueLength > (ulong)Body.Length))
                return null;

            var ValueStart = 16 + (int)KeyLength + 1;
            if (ValueStart + (long)ValueLength > Body.Length)
                return null;

            var Key = Encoding.UTF8.GetString(Body, 16, (int)KeyLength);
            var Value = new byte[ValueLength];
            Buffer.BlockCopy(Body, ValueStart, Value, 0, (int)ValueLength);

            return new PropertyDescriptor { Key = Key, Value = Value };
        }

        private static Descriptor ParseHash(byte[] Body)
        {
            const int Fixed = 116;
            if (Body.Length < Fixed)
                return null;

            var ImageSize = ReadU64(Body, 0);
            var Algorithm = ReadCString(Body, 8, 32);
            var NameLength = ReadU32(Body, 40);
            var SaltLength = ReadU32(Body, 44);
            var DigestLength = ReadU32(Body, 48);
            var Flags = ReadU32(Body, 52);

            if ((ulong)Fixed + NameLength + SaltLength + DigestLength > (ulong)Body.Length)
                return null;

            var Offset = Fixed;
            var Name = Encoding.UTF8.GetString(Body, Offset, (int)NameLength);
            Offset += (int)NameLength;
            var Salt = Copy(Body, Offset, (int)SaltLength);
            Offset += (int)SaltLength;
            var Digest = Copy(Body, Offset, (int)DigestLength);

            return new HashDescriptor
            {
                ImageSize = ImageSize,
                HashAlgorithm = Algorithm,
                PartitionName = Name,
                Salt = Salt,
                Digest = Digest,
                Flags = Flags
            };
        }

        private static Descriptor ParseHashtree(byte[] Body)
        {
            const int Fixed = 164;
            if (Body.Length < Fixed)
                return null;

            var Version = ReadU32(Body, 0);
            var ImageSize = ReadU64(Body, 4);
            var TreeOffset = ReadU64(Body, 12);
            var TreeSize = ReadU64(Body, 20);
            var DataBlockSize = ReadU32(Body, 28);
            var HashBlockSize = ReadU32(Body, 32);
            var FecNumRoots = ReadU32(Body, 36);
            var FecOffset = ReadU64(Body, 40);
            var FecSize = ReadU64(Body, 48);
            var Algorithm = ReadCString(Body, 56, 32);
            var NameLength = ReadU32(Body, 88);
            var SaltLength = ReadU32(Body, 92);
            var DigestLength = ReadU32(Body, 96);
            var Flags = ReadU32(Body, 100);

            if ((ulong)Fixed + NameLength + SaltLength + DigestLength > (ulong)Body.Length)
                return null;

            var Offset = Fixed;
            var Name = Encoding.UTF8.GetString(Body, Offset, (int)NameLength);
            Offset += (int)NameLength;
            var Salt = Copy(Body, Offset, (int)SaltLength);
            Offset += (int)SaltLength;
            var Digest = Copy(Body, Offset, (int)DigestLength);

            return new HashtreeDescriptor
            {
                DmVerityVersion = Version,
                ImageSize = ImageSize,
                TreeOffset = TreeOffset,
                TreeSize = TreeSize,
                DataBlockSize = DataBlockSize,
                HashBlockSize = HashBlockSize,
                FecNumRoots = FecNumRoots,
                FecOffset = FecOffset,
                FecSize = FecSize,
                HashAlgorithm = Algorithm,
                PartitionName = Name,
                Salt = Salt,
                Digest = Digest,
                Flags = Flags
            };
        }

        private static Descriptor ParseKernelCmdline(byte[] Body)
        {
            if (Body.Length < 8)
                return null;

            var Flags = ReadU32(Body, 0);
            var Length = ReadU32(Body, 4);
            if ((ulong)8 + Length > (ulong)Body.Length)
                return null;

            return new KernelCmdlineDescriptor
            {
                Flags = Flags,
                CommandLine = Encoding.UTF8.GetString(Body, 8, (int)Length)
            };
        }

        private static Descriptor ParseChain(byte[] Body)
        {
            const int Fixed = 76;
            if (Body.Length < Fixed)
                return null;

            var Location = ReadU32(Body, 0);
            var NameLength = ReadU32(Body, 4);
            var KeyLength = ReadU32(Body, 8);
            if ((ulong)Fixed + NameLength + KeyLength > (ulong)Body.Length)
                return null;

            var Name = Encoding.UTF8.GetString(Body, Fixed, (int)NameLength);
            var PublicKey = Copy(Body, Fixed + NameLength, (int)KeyLength);

            return new ChainPartitionDescriptor
            {
                RollbackIndexLocation = Location,
                PartitionName = Name,
                PublicKey = PublicKey
            };
        }

        private static bool Fits(ulong Offset, ulong Size, ulong BlockSize) =>
            (Offset <= BlockSize) && (Size <= BlockSize - Offset);

        private static string ReadCString(byte[] Data, int Offset, int Length)
        {
            if ((Offset < 0) || (Length < 0) || (Offset + Length > Data.Length))
                return "";

            var End = Offset;
            var Limit = Offset + Length;
            while ((End < Limit) && (Data[End] != 0))
                End++;

            return Encoding.UTF8.GetString(Data, Offset, End - Offset);
        }

        private static byte[] Copy(byte[] Data, long Offset, int Length)
        {
            if ((Offset < 0) || (Length < 0) || (Offset + Length > Data.Length))
                return Array.Empty<byte>();

            var Result = new byte[Length];
            Buffer.BlockCopy(Data, (int)Offset, Result, 0, Length);
            return Result;
        }

        private static ulong ReadU64(byte[] Data, long Offset) =>
            ((ulong)Data[Offset] << 56) | ((ulong)Data[Offset + 1] << 48) |
            ((ulong)Data[Offset + 2] << 40) | ((ulong)Data[Offset + 3] << 32) |
            ((ulong)Data[Offset + 4] << 24) | ((ulong)Data[Offset + 5] << 16) |
            ((ulong)Data[Offset + 6] << 8) | Data[Offset + 7];

        private static uint ReadU32(byte[] Data, long Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
            ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];
    }
}
