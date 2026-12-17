using System;
using System.Buffers.Binary;

namespace NyaFsUboot
{
    /// <summary>
    /// Freescale/NXP i.MX boot image (U-Boot `mkimage -T imximage`), V1
    /// (i.MX25/35/51) and V2 (i.MX53/6/7) DCD-mode headers.
    /// </summary>
    public sealed class ImxImage
    {
        public const long MaxParseSize = 64L * 1024 * 1024;

        public readonly bool Correct;
        public readonly int Version;
        public readonly long PayloadOffset;
        public readonly uint EntryPoint;
        public readonly uint LoadAddress;
        public readonly uint DcdPtr;
        public readonly uint DcdPtrPtr;
        public readonly uint Self;
        public readonly uint BootDataPtr;
        public readonly uint BootDataSize;
        public readonly bool Plugin;
        public readonly uint Barker;
        public readonly byte[] Payload;

        private ImxImage(bool Correct, int Version, long PayloadOffset, uint EntryPoint,
            uint LoadAddress, uint DcdPtr, uint DcdPtrPtr, uint Self,
            uint BootDataPtr, uint BootDataSize, bool Plugin, uint Barker, byte[] Payload)
        {
            this.Correct = Correct;
            this.Version = Version;
            this.PayloadOffset = PayloadOffset;
            this.EntryPoint = EntryPoint;
            this.LoadAddress = LoadAddress;
            this.DcdPtr = DcdPtr;
            this.DcdPtrPtr = DcdPtrPtr;
            this.Self = Self;
            this.BootDataPtr = BootDataPtr;
            this.BootDataSize = BootDataSize;
            this.Plugin = Plugin;
            this.Barker = Barker;
            this.Payload = Payload;
        }

        public static bool LooksLike(byte[] Prefix, long TotalLength) =>
            TryParseCore(Prefix, TotalLength, false, out _);

        public static ImxImage TryParse(byte[] Data)
        {
            if (Data == null)
                return null;
            if (!TryParseCore(Data, Data.Length, true, out var Info))
                return null;
            return Info;
        }

        private static bool TryParseCore(byte[] Data, long TotalLength, bool IncludePayload, out ImxImage Info)
        {
            Info = null;
            if ((Data == null) || (Data.Length < 0x30) || (Data.Length > TotalLength))
                return false;

            // V1: word0 = entry point, word1 = 0xB1 barker, word @0x0C = dcd_ptr_ptr.
            if ((Data.Length >= 0x20) &&
                (Data[4] == 0xB1) && (Data[5] == 0) && (Data[6] == 0) && (Data[7] == 0))
            {
                uint Entry = ReadU32(Data, 0);
                uint DcdPtrPtr = ReadU32(Data, 0x0C);
                uint DcdPtr = ReadU32(Data, 0x14);
                uint Load = ReadU32(Data, 0x18);
                if ((DcdPtrPtr < 0x14) || (Entry < (DcdPtrPtr - 0x14)) ||
                    ((Entry & 3) != 0) || ((Load & 3) != 0))
                    return false;
                uint HeaderBase = DcdPtrPtr - 0x14;
                long PayloadOffset = Entry - HeaderBase;
                if ((PayloadOffset < 0x20) || (PayloadOffset > TotalLength))
                    return false;

                byte[] Payload = null;
                if (IncludePayload)
                {
                    if (PayloadOffset > Data.Length)
                        return false;
                    Payload = new byte[Data.Length - (int)PayloadOffset];
                    Array.Copy(Data, (int)PayloadOffset, Payload, 0, Payload.Length);
                }
                Info = new ImxImage(true, 1, PayloadOffset, Entry, Load, DcdPtr,
                    DcdPtrPtr, HeaderBase, 0, 0, false, 0xB1, Payload);
                return true;
            }

            // V2/V3: IVT header tag 0xD1, big-endian header length 0x20, version 0x40 or 0x41 (i.MX8M).
            if ((Data[0] == 0xD1) && ((Data[3] == 0x40) || (Data[3] == 0x41)))
            {
                int HeaderLength = (Data[1] << 8) | Data[2];
                if ((HeaderLength < 0x20) || (Data.Length < 0x30))
                    return false;
                uint Entry = ReadU32(Data, 4);
                uint DcdPtr = ReadU32(Data, 0x0C);
                uint BootDataPtr = ReadU32(Data, 0x10);
                uint Self = ReadU32(Data, 0x14);
                if ((Self == 0) || (Entry < Self) || ((Entry & 3) != 0) || ((Self & 3) != 0))
                    return false;
                long PayloadOffset = Entry - Self;
                if ((PayloadOffset < 0x20) || (PayloadOffset > TotalLength))
                    return false;

                long BootDataOffset = (BootDataPtr >= Self) ? (long)(BootDataPtr - Self) : 0x20;
                if ((BootDataOffset < 0) || (BootDataOffset + 12 > Data.Length) ||
                    (BootDataOffset + 12 > TotalLength))
                    return false;
                uint Load = ReadU32(Data, (int)BootDataOffset);
                uint BootDataSize = ReadU32(Data, (int)BootDataOffset + 4);
                uint PluginValue = ReadU32(Data, (int)BootDataOffset + 8);
                if ((PluginValue != 0) || ((Load & 3) != 0))
                    return false;

                byte[] Payload = null;
                if (IncludePayload)
                {
                    if (PayloadOffset > Data.Length)
                        return false;
                    Payload = new byte[Data.Length - (int)PayloadOffset];
                    Array.Copy(Data, (int)PayloadOffset, Payload, 0, Payload.Length);
                }
                Info = new ImxImage(true, (Data[3] == 0x41) ? 3 : 2, PayloadOffset, Entry, Load, DcdPtr, 0,
                    Self, BootDataPtr, BootDataSize, false, Data[3], Payload);
                return true;
            }

            return false;
        }

        private static uint ReadU32(byte[] Data, int Offset) =>
            BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(Offset, 4));
    }
}
