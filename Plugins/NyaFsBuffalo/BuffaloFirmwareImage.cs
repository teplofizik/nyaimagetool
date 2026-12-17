using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsBuffalo
{
    /// <summary>
    /// Buffalo router firmware encryption container (OpenWrt firmware-utils
    /// buffalo-enc.c / buffalo-lib.c).
    ///
    /// Two shapes are recognized:
    ///  - 0xA0-byte tag header (product/brand/version/platform...) followed by
    ///    an encrypted "start"/"asar1" blob;
    ///  - a bare encrypted "start"/"asar1" blob.
    ///
    /// The blob uses the published "Buffalo" key and a 256-byte bcrypt-like
    /// state (no vendor secret), has a plaintext trailing checksum and
    /// decrypts to a raw uImage + SquashFS flash image. Read-only.
    /// </summary>
    public sealed class BuffaloFirmwareImage
    {
        public const int TagSize = 0xA0;
        public const int MaxImageSize = 512 * 1024 * 1024;
        private const string DefaultKey = "Buffalo";

        public enum ContainerKind
        {
            Encrypted,
            Tagged
        }

        public sealed class Partition
        {
            public readonly string Name;
            public readonly long Offset;
            public readonly long Size;
            public readonly ImageKind Kind;
            public readonly string Description;

            public Partition(string Name, long Offset, long Size, ImageKind Kind, string Description)
            {
                this.Name = Name;
                this.Offset = Offset;
                this.Size = Size;
                this.Kind = Kind;
                this.Description = Description;
            }
        }

        public readonly bool Correct;
        public readonly ContainerKind Kind;
        public readonly string Product;
        public readonly string Brand;
        public readonly string VersionMajor;
        public readonly string VersionMinor;
        public readonly string Version;
        public readonly string Region;
        public readonly string Language;
        public readonly string Platform;
        public readonly string HardwareVersion;
        public readonly byte Seed;
        public readonly bool ChecksumValid;
        public readonly byte[] Decrypted;
        public readonly Partition[] Partitions;

        private BuffaloFirmwareImage(ContainerKind Kind, string Product, string Brand,
            string VersionMajor, string VersionMinor, string Version, string Region,
            string Language, string Platform, string HardwareVersion, byte Seed,
            bool ChecksumValid, byte[] Decrypted, Partition[] Partitions)
        {
            this.Kind = Kind;
            this.Product = Product;
            this.Brand = Brand;
            this.VersionMajor = VersionMajor;
            this.VersionMinor = VersionMinor;
            this.Version = Version;
            this.Region = Region;
            this.Language = Language;
            this.Platform = Platform;
            this.HardwareVersion = HardwareVersion;
            this.Seed = Seed;
            this.ChecksumValid = ChecksumValid;
            this.Decrypted = Decrypted;
            this.Partitions = Partitions;
            Correct = true;
        }

        public static bool Detect(ImageData Data) => TryParse(Data) != null;

        public static BuffaloFirmwareImage TryParse(ImageData Data)
        {
            if ((Data == null) || (Data.Length < 64) || (Data.Length > MaxImageSize))
                return null;

            var Head = Data.ReadArray(0, (int)Math.Min(Data.Length, TagSize + 48));
            if (Head.Length >= TagSize + 8 && LooksLikeTag(Head, Data.Length, out var Tag))
            {
                var Len = ReadBe32(Head, 0x88);
                var DataLen = ReadBe32(Head, 0x98);
                if ((Len == Data.Length) && (DataLen > 0) && (DataLen == Data.Length - TagSize) &&
                    (TagSize + DataLen <= Data.Length))
                {
                    var Parsed = TryParseBlob(Data, TagSize, (int)DataLen, out var Product, out var Version,
                        out var Seed, out var ChecksumValid, out var Decrypted);
                    if (Parsed == null)
                        return null;
                    var Parts = BuildPartitions(Decrypted);
                    return new BuffaloFirmwareImage(ContainerKind.Tagged,
                        Product, Tag.Brand,
                        Tag.VersionMajor, Tag.VersionMinor, Version,
                        Tag.Region, Tag.Language, Tag.Platform, Tag.HardwareVersion,
                        Seed, ChecksumValid, Parsed, Parts);
                }
            }

            if (IsBlobMagic(Head, 0))
            {
                var Parsed = TryParseBlob(Data, 0, (int)Math.Min(Data.Length, MaxImageSize), out var Product, out var Version,
                    out var Seed, out var ChecksumValid, out var Decrypted);
                if (Parsed == null)
                    return null;
                var Parts = BuildPartitions(Decrypted);
                return new BuffaloFirmwareImage(ContainerKind.Encrypted,
                    Product, null, null, null, Version, null, null, null, null,
                    Seed, ChecksumValid, Parsed, Parts);
            }

            return null;
        }

        private sealed class TagInfo
        {
            public string Brand;
            public string VersionMajor;
            public string VersionMinor;
            public string Region;
            public string Language;
            public string Platform;
            public string HardwareVersion;
        }

        private static bool LooksLikeTag(byte[] Head, long FileLength, out TagInfo Tag)
        {
            Tag = null;
            var Product = ReadAscii(Head, 0, 32);
            var Brand = ReadAscii(Head, 0x20, 32);
            if ((Product == null) || (Brand == null) || (Product.Length == 0))
                return false;

            var VersionMajor = ReadAscii(Head, 0x40, 8);
            var VersionMinor = ReadAscii(Head, 0x48, 8);
            if ((VersionMajor == null) || (VersionMinor == null) ||
                (VersionMajor.Length == 0) || (VersionMinor.Length == 0))
                return false;

            var Len = ReadBe32(Head, 0x88);
            var DataLen = ReadBe32(Head, 0x98);
            if ((Len != FileLength) || (DataLen == 0) || (TagSize + (long)DataLen > FileLength))
                return false;
            if (!IsBlobMagic(Head, TagSize))
                return false;

            Tag = new TagInfo
            {
                Brand = Brand,
                VersionMajor = VersionMajor,
                VersionMinor = VersionMinor,
                Region = ReadAscii(Head, 0x50, 2, allowShort: true) ?? "",
                Language = ReadAscii(Head, 0x58, 8) ?? "",
                Platform = ReadAscii(Head, 0x60, 8) ?? "",
                HardwareVersion = ReadAscii(Head, 0x6C, 4) ?? ""
            };
            return true;
        }

        private static bool IsBlobMagic(byte[] Data, int Offset)
        {
            if ((Data == null) || (Offset < 0) || (Offset + 6 > Data.Length))
                return false;
            return (Data[Offset] == (byte)'s' && Data[Offset + 1] == (byte)'t' &&
                    Data[Offset + 2] == (byte)'a' && Data[Offset + 3] == (byte)'r' &&
                    Data[Offset + 4] == (byte)'t' && Data[Offset + 5] == 0) ||
                   (Data[Offset] == (byte)'a' && Data[Offset + 1] == (byte)'s' &&
                    Data[Offset + 2] == (byte)'a' && Data[Offset + 3] == (byte)'r' &&
                    Data[Offset + 4] == (byte)'1' && Data[Offset + 5] == 0);
        }

        private static byte[] TryParseBlob(ImageData Data, long Offset, int Length,
            out string Product, out string Version, out byte Seed, out bool ChecksumValid, out byte[] Decrypted)
        {
            Product = null;
            Version = null;
            Seed = 0;
            ChecksumValid = false;
            Decrypted = null;

            if ((Offset < 0) || (Length < 0x2E) || (Offset + Length > Data.Length))
                return null;

            var Blob = Data.ReadArray(Offset, Length);
            if (!IsBlobMagic(Blob, 0))
                return null;

            var Pos = 6;
            Seed = Blob[Pos++];
            var ProductLen = ReadBe32(Blob, Pos);
            Pos += 4;
            if ((ProductLen < 1) || (ProductLen > 32) || (Pos + ProductLen + 4 > Blob.Length))
                return null;
            var EncProduct = Slice(Blob, Pos, (int)ProductLen);
            Pos += (int)ProductLen;

            var VersionLen = ReadBe32(Blob, Pos);
            Pos += 4;
            if ((VersionLen < 1) || (VersionLen > 8) || (Pos + VersionLen + 8 > Blob.Length))
                return null;
            var EncVersion = Slice(Blob, Pos, (int)VersionLen);
            Pos += (int)VersionLen;

            var DataLen = ReadBe32(Blob, Pos);
            Pos += 4;
            if ((DataLen == 0) || (DataLen > (uint)(Blob.Length - Pos - 4)))
                return null;
            if (Pos + (long)DataLen + 4 > Blob.Length)
                return null;
            var Remaining = Blob.Length - (Pos + (int)DataLen + 4);
            if ((Remaining < 0) || (Remaining > 4))
                return null;
            for (var I = Pos + (int)DataLen + 4; I < Blob.Length; I++)
                if (Blob[I] != 0)
                    return null;

            var EncData = Slice(Blob, Pos, (int)DataLen);
            Pos += (int)DataLen;
            var StoredCsum = ReadBe32(Blob, Pos);

            var ProductBytes = Bcrypt(Seed, DefaultKey, EncProduct);
            Product = ReadAscii(ProductBytes, 0, ProductBytes.Length);
            if (String.IsNullOrEmpty(Product))
                return null;

            var VersionBytes = Bcrypt(EncProduct[0], DefaultKey, EncVersion);
            Version = ReadAscii(VersionBytes, 0, VersionBytes.Length);
            if (String.IsNullOrEmpty(Version))
                return null;

            Decrypted = Bcrypt(EncVersion[0], DefaultKey, EncData);
            var Calculated = Checksum(Decrypted, (uint)Decrypted.Length);
            ChecksumValid = Calculated == StoredCsum;
            if (!ChecksumValid)
                return null;
            return Decrypted;
        }

        private static Partition[] BuildPartitions(byte[] Data)
        {
            var Result = new List<Partition>();
            if ((Data.Length >= 64) && (ReadBe32(Data, 0) == 0x27051956))
            {
                var Rootfs = FindSquashFs(Data, 64);
                if ((Rootfs > 64) && (Rootfs < Data.Length))
                {
                    Result.Add(new Partition("kernel", 0, Rootfs, ImageKind.Kernel,
                        "Buffalo decrypted uImage kernel"));
                    Result.Add(new Partition("rootfs", Rootfs, Data.Length - Rootfs, ImageKind.Unknown,
                        "Buffalo decrypted SquashFS rootfs"));
                    return Result.ToArray();
                }
            }

            Result.Add(new Partition("firmware", 0, Data.Length, ImageKind.Unknown,
                "Buffalo decrypted firmware payload"));
            return Result.ToArray();
        }

        private static long FindSquashFs(byte[] Data, int Start)
        {
            for (var I = Math.Max(0, Start); I + 4 <= Data.Length; I++)
            {
                if ((Data[I] == (byte)'h' && Data[I + 1] == (byte)'s' && Data[I + 2] == (byte)'q' && Data[I + 3] == (byte)'s') ||
                    (Data[I] == (byte)'s' && Data[I + 1] == (byte)'q' && Data[I + 2] == (byte)'s' && Data[I + 3] == (byte)'h') ||
                    (Data[I] == (byte)'q' && Data[I + 1] == (byte)'s' && Data[I + 2] == (byte)'h' && Data[I + 3] == (byte)'s') ||
                    (Data[I] == (byte)'s' && Data[I + 1] == (byte)'h' && Data[I + 2] == (byte)'s' && Data[I + 3] == (byte)'q'))
                    return I;
            }
            return -1;
        }

        private static byte[] Bcrypt(byte Seed, string Key, byte[] Source)
        {
            const int StateLen = 256;
            var KeyBytes = new byte[Key.Length + 1];
            KeyBytes[0] = Seed;
            Encoding.ASCII.GetBytes(Key, 0, Key.Length, KeyBytes, 1);

            var State = new byte[StateLen];
            for (var I = 0; I < StateLen; I++)
                State[I] = (byte)I;

            uint K = 0;
            var J = 0;
            for (var I = 0; I < StateLen; I++, J = (J + 1) % KeyBytes.Length)
            {
                var T = State[I];
                K = (K + KeyBytes[J] + T) % StateLen;
                State[I] = State[K];
                State[K] = T;
            }

            var Result = new byte[Source.Length];
            int Ii = 0, Jj = 0;
            for (var N = 0; N < Source.Length; N++)
            {
                Ii = (Ii + 1) % StateLen;
                Jj = (Jj + State[Ii]) % StateLen;
                var T = State[Jj];
                State[Jj] = State[Ii];
                State[Ii] = T;
                Result[N] = (byte)(Source[N] ^ State[(State[Ii] + State[Jj]) % StateLen]);
            }
            return Result;
        }

        private static uint Checksum(byte[] Data, uint Init)
        {
            var C = Init;
            foreach (var Item in Data)
            {
                C ^= (uint)(sbyte)Item;
                for (var I = 0; I < 8; I++)
                    C = (C >> 1) ^ ((C & 1) != 0 ? 0xedb88320u : 0u);
            }
            return C;
        }

        private static string ReadAscii(byte[] Data, int Offset, int Length, bool allowShort = false)
        {
            if ((Data == null) || (Offset < 0) || (Offset >= Data.Length))
                return null;
            var End = Math.Min(Data.Length, Offset + Length);
            var Builder = new StringBuilder();
            for (var I = Offset; I < End; I++)
            {
                var Value = Data[I];
                if (Value == 0)
                    break;
                if ((Value < 0x20) || (Value > 0x7E))
                    return null;
                Builder.Append((char)Value);
            }
            if ((Builder.Length == 0) && !allowShort)
                return null;
            return Builder.ToString();
        }

        private static byte[] Slice(byte[] Data, int Offset, int Length)
        {
            var Result = new byte[Length];
            Buffer.BlockCopy(Data, Offset, Result, 0, Length);
            return Result;
        }

        private static uint ReadBe32(byte[] Data, int Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
            ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];
    }
}
