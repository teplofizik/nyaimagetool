using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace NyaFsTpLinkFw
{
    /// <summary>
    /// TP-Link "safeloader" factory image (Archer C6/C7, CPE, etc.).
    ///
    /// Layout (OpenWrt firmware-utils tplink-safeloader.c):
    ///   0x0000  u32 BE image size (including preamble)
    ///   0x0004  MD5(salt + image[0x14..size])
    ///   0x0014  vendor block (0x1000 bytes, padded 0xFF)
    ///   0x1014  text partition table (0x800 bytes, padded 0xFF)
    ///   0x1814  firmware partitions (os-image, file-system, metadata)
    ///
    /// Base offsets inside the text table are relative to 0x1014.
    /// Read-only.
    /// </summary>
    public sealed class TpLinkSafeloaderImage
    {
        public const int PreambleSize = 0x14;
        public const int HeaderSize = 0x1000;
        public const int PayloadTableSize = 0x800;
        public const int PayloadOffset = PreambleSize + HeaderSize;

        private static readonly byte[] Md5Salt =
        {
            0x7a, 0x2b, 0x15, 0xed, 0x9b, 0x98, 0x59, 0x6d,
            0xe5, 0x04, 0xab, 0x44, 0xac, 0x2a, 0x9f, 0x4e
        };

        public sealed class Partition
        {
            public readonly string Name;
            public readonly string Type;
            public readonly long Offset;
            public readonly long Size;
            public readonly ImageKind Kind;

            public Partition(string Name, long Offset, long Size, string Type, ImageKind Kind)
            {
                this.Name = Name;
                this.Offset = Offset;
                this.Size = Size;
                this.Type = Type;
                this.Kind = Kind;
            }
        }

        public readonly bool Correct;
        public readonly long ImageSize;
        public readonly bool Md5Valid;
        public readonly string SoftVersion;
        public readonly string SupportList;
        public readonly string[] SupportedProducts;
        public readonly Partition[] Partitions;

        private TpLinkSafeloaderImage(long ImageSize, bool Md5Valid, string SoftVersion, string SupportList,
            string[] SupportedProducts, Partition[] Partitions)
        {
            this.ImageSize = ImageSize;
            this.Md5Valid = Md5Valid;
            this.SoftVersion = SoftVersion;
            this.SupportList = SupportList;
            this.SupportedProducts = SupportedProducts;
            this.Partitions = Partitions;
            Correct = true;
        }

        public static bool Detect(ImageData Data) => TryParse(Data) != null;

        public static TpLinkSafeloaderImage TryParse(ImageData Data)
        {
            if ((Data == null) || (Data.Length < PayloadOffset + PayloadTableSize))
                return null;

            var Preamble = Data.ReadArray(0, PreambleSize);
            long Size = ReadBe32(Preamble, 0);
            if ((Size < PayloadOffset + PayloadTableSize) || (Size > Data.Length))
                return null;
            if ((Data.Length - Size) > 0x10000)
                return null;

            var StoredMd5 = new byte[16];
            Buffer.BlockCopy(Preamble, 4, StoredMd5, 0, 16);
            var Md5Valid = VerifyMd5(Data, (int)Size, StoredMd5);

            var TableBytes = Data.ReadArray(PayloadOffset, PayloadTableSize);
            var TableEnd = Array.IndexOf(TableBytes, (byte)0);
            if (TableEnd < 0)
                TableEnd = TableBytes.Length;
            if (TableEnd == 0)
                return null;

            var TableText = Encoding.ASCII.GetString(TableBytes, 0, TableEnd);
            if (!TableText.StartsWith("fwup-ptn ", StringComparison.Ordinal))
                return null;

            var Parts = new List<Partition>();
            foreach (var RawLine in TableText.Split('\n'))
            {
                var Line = RawLine.Trim('\r', ' ', '\t');
                if (Line.Length == 0)
                    continue;
                if (!Line.StartsWith("fwup-ptn ", StringComparison.Ordinal))
                    return null;

                var Tokens = Line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if ((Tokens.Length < 6) || (Tokens[0] != "fwup-ptn") || (Tokens[2] != "base") || (Tokens[4] != "size"))
                    return null;
                if (!TryParseHex(Tokens[3], out var Base) || !TryParseHex(Tokens[5], out var PartSize))
                    return null;

                long Offset = PayloadOffset + Base;
                if ((Base < 0) || (PartSize < 0) || (Offset < PayloadOffset) || (Offset + PartSize > Size))
                    return null;

                var Name = Tokens[1];
                var Kind = (Name == "os-image") ? ImageKind.Kernel : ImageKind.Unknown;
                Parts.Add(new Partition(Name, Offset, PartSize, "partition", Kind));
            }

            if ((Parts.Count == 0) || !Md5Valid)
                return null;

            string SoftVersion = null;
            string SupportList = null;
            var Supported = new List<string>();

            foreach (var Part in Parts)
            {
                if ((Part.Name != "soft-version") && (Part.Name != "support-list"))
                    continue;

                var Content = ReadMetaContent(Data, Part);
                if (Content == null)
                    continue;

                if (Part.Name == "soft-version")
                {
                    SoftVersion = DecodeSoftVersion(Content);
                }
                else
                {
                    SupportList = Encoding.ASCII.GetString(Content);
                    ParseSupportList(SupportList, Supported);
                }
            }

            return new TpLinkSafeloaderImage(Size, Md5Valid, SoftVersion, SupportList,
                Supported.ToArray(), Parts.ToArray());
        }

        private static bool VerifyMd5(ImageData Data, int ImageSize, byte[] Stored)
        {
            using (var Md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5))
            {
                Md5.AppendData(Md5Salt);
                var Chunk = new byte[64 * 1024];
                long Pos = PreambleSize;
                while (Pos < ImageSize)
                {
                    var Count = (int)Math.Min(Chunk.Length, ImageSize - Pos);
                    var Block = Data.ReadArray(Pos, Count);
                    Md5.AppendData(Block);
                    Pos += Count;
                }
                var Hash = Md5.GetHashAndReset();
                for (var I = 0; I < 16; I++)
                    if (Hash[I] != Stored[I])
                        return false;
                return true;
            }
        }

        private static byte[] ReadMetaContent(ImageData Data, Partition Part)
        {
            if ((Part.Size < 8) || (Part.Size > 1024 * 1024))
                return null;

            var Raw = Data.ReadArray(Part.Offset, Part.Size);
            long Length = ReadBe32(Raw, 0);
            if ((Length < 0) || (Length > Raw.Length - 8))
                return null;

            var Start = 8;
            var Count = (int)Length;
            while ((Count > 0) && (Raw[Start + Count - 1] == 0))
                Count--;
            if (Count <= 0)
                return null;

            var Result = new byte[Count];
            Buffer.BlockCopy(Raw, Start, Result, 0, Count);
            return Result;
        }

        private static string DecodeSoftVersion(byte[] Content)
        {
            var Text = Encoding.ASCII.GetString(Content);
            if (Text.StartsWith("soft_ver:", StringComparison.Ordinal))
                return Text.Substring("soft_ver:".Length).Trim();

            if (Content.Length >= 8)
                return $"{Content[1]}.{Content[2]}.{Content[3]}";

            return Text.Trim();
        }

        private static void ParseSupportList(string Content, List<string> Products)
        {
            var Index = 0;
            while (Index < Content.Length)
            {
                var Start = Content.IndexOf("product_name:", Index, StringComparison.Ordinal);
                if (Start < 0)
                    break;
                Start += "product_name:".Length;
                var End = Content.IndexOfAny(new[] { ',', '}', '\r', '\n' }, Start);
                if (End < 0)
                    End = Content.Length;
                var Product = Content.Substring(Start, End - Start).Trim();
                if ((Product.Length > 0) && !Products.Contains(Product))
                    Products.Add(Product);
                Index = End;
            }
        }

        private static bool TryParseHex(string Text, out long Value)
        {
            Value = 0;
            if (String.IsNullOrEmpty(Text))
                return false;
            if (Text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                Text = Text.Substring(2);
            if (Text.Length == 0)
                return false;
            try
            {
                Value = Convert.ToInt64(Text, 16);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static uint ReadBe32(byte[] Data, int Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
            ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];
    }
}
