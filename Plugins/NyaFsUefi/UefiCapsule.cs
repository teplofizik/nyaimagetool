using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;

namespace NyaFsUefi
{
    public sealed class UefiCapsuleChild
    {
        public string Name;
        public string TypeGuid;
        public long Offset;
        public long Length;
        public string Description;
        public bool IsDriver;
        public byte ImageIndex;
        public ulong CapsuleSupport;
        public bool Authenticated;
        public ulong MonotonicCount;
        public bool HasPayloadHeader;
        public uint FwVersion;
        public uint LowestSupportedVersion;
        public uint VendorCodeSize;
    }

    /// <summary>
    /// UEFI capsule container (EFI_CAPSULE_HEADER) with FMP capsule payloads,
    /// Windows UX display capsules and generic vendor capsules.
    /// </summary>
    public sealed class UefiCapsuleImage
    {
        public const int MinHeaderSize = 28;
        public const long MaxParseSize = 256L * 1024 * 1024;

        public const string FmpCapsuleGuid = "6dcbd5ed-e82d-4c44-bda1-7194199ad92a";
        public const string UxCapsuleGuid = "3b8c8162-188c-46a4-aec9-be43f1d65697";
        public const string GenericCapsuleGuid = "3b6686bd-0d76-4030-b70e-b5519e2fc5a0";
        private const string Pkcs7CertGuid = "4aafd29d-68df-49ee-8aa9-347d375665a7";

        public readonly bool Correct;
        public readonly bool Incomplete;
        public readonly string Error;
        public readonly string CapsuleGuid;
        public readonly string Kind;
        public readonly uint HeaderSize;
        public readonly uint Flags;
        public readonly uint ImageSize;
        public readonly List<UefiCapsuleChild> Children = new List<UefiCapsuleChild>();

        public uint FmpVersion;
        public int EmbeddedDriverCount;
        public int PayloadItemCount;

        public int DisplayVersion;
        public int DisplayImageType;
        public uint DisplayMode;
        public uint DisplayOffsetX;
        public uint DisplayOffsetY;

        private UefiCapsuleImage(bool Correct, bool Incomplete, string Error,
            string CapsuleGuid, string Kind, uint HeaderSize, uint Flags, uint ImageSize)
        {
            this.Correct = Correct;
            this.Incomplete = Incomplete;
            this.Error = Error;
            this.CapsuleGuid = CapsuleGuid;
            this.Kind = Kind;
            this.HeaderSize = HeaderSize;
            this.Flags = Flags;
            this.ImageSize = ImageSize;
        }

        public static bool IsKnownCapsuleGuid(string Guid)
        {
            string Normalized = (Guid ?? "").ToLowerInvariant();
            return (Normalized == FmpCapsuleGuid) || (Normalized == UxCapsuleGuid) ||
                (Normalized == GenericCapsuleGuid);
        }

        public static bool LooksLike(byte[] Prefix, long TotalLength)
        {
            if ((Prefix == null) || (Prefix.Length < MinHeaderSize) || (TotalLength < MinHeaderSize))
                return false;
            string Guid = ReadGuid(Prefix, 0);
            if (!IsKnownCapsuleGuid(Guid))
                return false;
            return ValidateHeader(Prefix, TotalLength);
        }

        private static bool ValidateHeader(byte[] Data, long TotalLength)
        {
            uint HeaderSize = ReadU32(Data, 16);
            uint ImageSize = ReadU32(Data, 24);
            if ((HeaderSize < MinHeaderSize) || (HeaderSize > ImageSize) || (ImageSize > TotalLength))
                return false;
            return true;
        }

        public static UefiCapsuleImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < MinHeaderSize) || (Data.Length > MaxParseSize))
                return null;
            if (!ValidateHeader(Data, Data.Length))
                return null;

            string Guid = ReadGuid(Data, 0);
            uint HeaderSize = ReadU32(Data, 16);
            uint Flags = ReadU32(Data, 20);
            uint ImageSize = ReadU32(Data, 24);
            int End = (int)Math.Min((long)ImageSize, (long)Data.Length);
            if (End <= (int)HeaderSize)
                return null;

            string Kind;
            string NormalizedGuid = Guid.ToLowerInvariant();
            if (NormalizedGuid == FmpCapsuleGuid)
                Kind = "fmp";
            else if (NormalizedGuid == UxCapsuleGuid)
                Kind = "ux";
            else
                Kind = "generic";

            var Capsule = new UefiCapsuleImage(true, false, null, Guid, Kind, HeaderSize, Flags, ImageSize);
            if (Kind == "fmp")
                Capsule.ParseFmp(Data, (int)HeaderSize, End);
            else if (Kind == "ux")
                Capsule.ParseUx(Data, (int)HeaderSize, End);
            else
                Capsule.ParseGeneric(Data, (int)HeaderSize, End);
            return Capsule;
        }

        private void ParseGeneric(byte[] Data, int Start, int End)
        {
            int Length = End - Start;
            Children.Add(new UefiCapsuleChild
            {
                Name = "payload",
                Offset = Start,
                Length = Length > 0 ? Length : 0,
                Description = $"generic capsule payload ({Length} bytes)"
            });
        }

        private void ParseUx(byte[] Data, int Start, int End)
        {
            if (Start + 16 > End)
                return;
            DisplayVersion = Data[Start];
            DisplayImageType = Data[Start + 2];
            DisplayMode = ReadU32(Data, Start + 4);
            DisplayOffsetX = ReadU32(Data, Start + 8);
            DisplayOffsetY = ReadU32(Data, Start + 12);
            int ImageStart = Start + 16;
            int Length = End - ImageStart;
            if (Length > 0)
            {
                Children.Add(new UefiCapsuleChild
                {
                    Name = "display.bmp",
                    Offset = ImageStart,
                    Length = Length,
                    Description = $"Windows UX capsule image (mode={DisplayMode}, offset={DisplayOffsetX},{DisplayOffsetY})"
                });
            }
        }

        private void ParseFmp(byte[] Data, int Base, int End)
        {
            if (Base + 8 > End)
                return;
            FmpVersion = ReadU32(Data, Base);
            EmbeddedDriverCount = ReadU16(Data, Base + 4);
            PayloadItemCount = ReadU16(Data, Base + 6);
            int TotalItems = EmbeddedDriverCount + PayloadItemCount;
            if ((FmpVersion < 1) || (TotalItems > 10000))
                return;
            if ((long)Base + 8 + (long)TotalItems * 8 > End)
                return;
            var Offsets = new ulong[TotalItems];
            ulong HeaderEnd = 8UL + (ulong)TotalItems * 8UL;
            for (int I = 0; I < TotalItems; I++)
            {
                Offsets[I] = ReadU64(Data, Base + 8 + I * 8);
                if ((Offsets[I] < HeaderEnd) || (Offsets[I] > (ulong)(End - Base)))
                    return;
                if ((I > 0) && (Offsets[I] < Offsets[I - 1]))
                    return;
            }

            for (int I = 0; I < TotalItems; I++)
            {
                long ItemStart = Base + (long)Offsets[I];
                long ItemEnd = (I + 1 < TotalItems) ? (Base + (long)Offsets[I + 1]) : End;
                if ((ItemStart < Base) || (ItemEnd < ItemStart) || (ItemEnd > End))
                    continue;
                int ItemLength = (int)(ItemEnd - ItemStart);
                if (I < EmbeddedDriverCount)
                {
                    Children.Add(new UefiCapsuleChild
                    {
                        Name = "driver_" + I.ToString(CultureInfo.InvariantCulture) + ".bin",
                        IsDriver = true,
                        Offset = ItemStart,
                        Length = ItemLength,
                        Description = $"FMP embedded driver {I} ({ItemLength} bytes)"
                    });
                    continue;
                }

                int PayloadIndex = I - EmbeddedDriverCount;
                ParseFmpPayloadItem(Data, (int)ItemStart, ItemLength, PayloadIndex);
            }
        }

        private void ParseFmpPayloadItem(byte[] Data, int ItemStart, int ItemLength, int PayloadIndex)
        {
            if (ItemLength < 48)
            {
                Children.Add(new UefiCapsuleChild
                {
                    Name = "payload_" + PayloadIndex.ToString(CultureInfo.InvariantCulture) + ".raw",
                    Offset = ItemStart,
                    Length = ItemLength,
                    Description = $"FMP payload {PayloadIndex} (truncated header, {ItemLength} bytes)"
                });
                return;
            }

            uint Version = ReadU32(Data, ItemStart);
            string TypeGuid = ReadGuid(Data, ItemStart + 4);
            byte ImageIndex = Data[ItemStart + 20];
            uint UpdateImageSize = ReadU32(Data, ItemStart + 24);
            uint VendorCodeSize = ReadU32(Data, ItemStart + 28);
            ulong HardwareInstance = ReadU64(Data, ItemStart + 32);
            ulong Support = ReadU64(Data, ItemStart + 40);

            if ((Version < 3) || (48L + UpdateImageSize + VendorCodeSize > ItemLength))
            {
                Children.Add(new UefiCapsuleChild
                {
                    Name = "payload_" + PayloadIndex.ToString(CultureInfo.InvariantCulture) + ".raw",
                    Offset = ItemStart,
                    Length = ItemLength,
                    Description = $"FMP payload {PayloadIndex} (unsupported image header v{Version}, {ItemLength} bytes)"
                });
                return;
            }

            int PayloadStart = ItemStart + 48;
            int PayloadLength = (int)UpdateImageSize;
            ulong MonotonicCount = 0;
            bool Authenticated = false;

            if (((Support & 0x1) != 0) && (PayloadLength >= 32))
            {
                uint DwLength = ReadU32(Data, PayloadStart + 8);
                ushort Revision = ReadU16(Data, PayloadStart + 12);
                ushort CertType = ReadU16(Data, PayloadStart + 14);
                string CertGuid = ReadGuid(Data, PayloadStart + 16);
                if ((Revision == 0x0200) && (CertType == 0x0EF1) &&
                    (String.Equals(CertGuid, Pkcs7CertGuid, StringComparison.OrdinalIgnoreCase)) &&
                    (DwLength >= 24) && ((long)8 + DwLength <= PayloadLength))
                {
                    Authenticated = true;
                    MonotonicCount = ReadU64(Data, PayloadStart);
                    int Skip = 8 + (int)DwLength;
                    PayloadStart += Skip;
                    PayloadLength -= Skip;
                }
            }

            bool HasPayloadHeader = false;
            uint FwVersion = 0;
            uint LowestSupportedVersion = 0;
            if ((PayloadLength >= 16) && (Data[PayloadStart] == (byte)'M') &&
                (Data[PayloadStart + 1] == (byte)'S') && (Data[PayloadStart + 2] == (byte)'S') &&
                (Data[PayloadStart + 3] == (byte)'1'))
            {
                uint HeaderSize = ReadU32(Data, PayloadStart + 4);
                if ((HeaderSize >= 16) && (HeaderSize <= PayloadLength))
                {
                    FwVersion = ReadU32(Data, PayloadStart + 8);
                    LowestSupportedVersion = ReadU32(Data, PayloadStart + 12);
                    HasPayloadHeader = true;
                    PayloadStart += (int)HeaderSize;
                    PayloadLength -= (int)HeaderSize;
                }
            }

            string Name = "image_" + ImageIndex.ToString(CultureInfo.InvariantCulture) + "_" + TypeGuid + ".bin";
            Children.Add(new UefiCapsuleChild
            {
                Name = Name,
                TypeGuid = TypeGuid,
                ImageIndex = ImageIndex,
                Offset = PayloadStart,
                Length = PayloadLength,
                CapsuleSupport = Support,
                Authenticated = Authenticated,
                MonotonicCount = MonotonicCount,
                HasPayloadHeader = HasPayloadHeader,
                FwVersion = FwVersion,
                LowestSupportedVersion = LowestSupportedVersion,
                VendorCodeSize = VendorCodeSize,
                Description = $"FMP image {ImageIndex} {TypeGuid} " +
                    $"({PayloadLength} bytes, hardware=0x{HardwareInstance:x}, support=0x{Support:x})"
            });
        }

        private static uint ReadU32(byte[] Data, int Offset) =>
            BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(Offset, 4));

        private static ushort ReadU16(byte[] Data, int Offset) =>
            BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan(Offset, 2));

        private static ulong ReadU64(byte[] Data, int Offset) =>
            BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan(Offset, 8));

        private static string ReadGuid(byte[] Data, int Offset)
        {
            if ((Offset < 0) || (Offset + 16 > Data.Length))
                return "00000000-0000-0000-0000-000000000000";
            var Bytes = new byte[16];
            Array.Copy(Data, Offset, Bytes, 0, 16);
            return new Guid(Bytes).ToString("D");
        }
    }
}
