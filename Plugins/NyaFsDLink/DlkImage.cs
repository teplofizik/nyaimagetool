using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsDLink
{
    /// <summary>
    /// One section of a D-Link DLK6 container. A section is a 0x50-byte record
    /// (same shape as the file header) followed by its payload. Some sections
    /// wrap the actual data in a further 16-byte record: magic, timestamp,
    /// inner size and CRC32.
    /// </summary>
    public sealed class DlkSection
    {
        public readonly int Index;
        public readonly int HeaderOffset;
        public readonly int Type;
        public readonly int Flags;
        public readonly uint Timestamp;
        public readonly int RawPayloadOffset;
        public readonly int RawPayloadSize;
        public readonly int PayloadOffset;
        public readonly int PayloadSize;
        public readonly bool Wrapped;
        public readonly uint InnerSize;
        public readonly uint Crc;
        public readonly string Kind;

        public DlkSection(int Index, int HeaderOffset, int Type, int Flags, uint Timestamp,
            int RawPayloadOffset, int RawPayloadSize, int PayloadOffset, int PayloadSize,
            bool Wrapped, uint InnerSize, uint Crc, string Kind)
        {
            this.Index = Index;
            this.HeaderOffset = HeaderOffset;
            this.Type = Type;
            this.Flags = Flags;
            this.Timestamp = Timestamp;
            this.RawPayloadOffset = RawPayloadOffset;
            this.RawPayloadSize = RawPayloadSize;
            this.PayloadOffset = PayloadOffset;
            this.PayloadSize = PayloadSize;
            this.Wrapped = Wrapped;
            this.InnerSize = InnerSize;
            this.Crc = Crc;
            this.Kind = Kind;
        }

        public string TypeName
        {
            get
            {
                switch (Type)
                {
                    case 4: return "kernel";
                    case 5: return "extra";
                    case 8: return "rootfs";
                    default: return "type" + Type;
                }
            }
        }
    }

    /// <summary>
    /// D-Link DLK6 firmware container used by the small "L" series routers
    /// (DIR-140L, DIR-506L, DIR-510L, DIR-640L) and early DWR-921 builds.
    ///
    /// The file is a chain of sections, each a 0x50-byte record followed by a
    /// payload; sections tile the file exactly. Payloads are not encrypted:
    /// rootfs and web/app partitions are plain SquashFS images, the kernel
    /// section carries a vendor-compressed blob.
    ///
    /// Header fields used here (little-endian):
    ///   0x00  char[12]  signature, e.g. "DLK6E3213001"
    ///   0x1C  u32       build timestamp
    ///   0x2C  u32       payload size
    ///   0x40  "BH" + type/flags + CRC32 of the payload
    /// </summary>
    public sealed class DlkImage
    {
        public const int HeaderSize = 0x50;
        public const int WrapperSize = 0x10;
        public const int SignatureSize = 12;

        private static readonly byte[] Magic = { (byte)'D', (byte)'L', (byte)'K' };
        private static readonly byte[] WrapperKernel = { 0xFF, 0x04, 0x24, 0x2B };
        private static readonly byte[] WrapperData = { 0xFF, 0x05, 0x24, 0x2B };
        private static readonly byte[][] SquashFsMagics =
        {
            new byte[] { (byte)'h', (byte)'s', (byte)'q', (byte)'s' },
            new byte[] { (byte)'s', (byte)'q', (byte)'s', (byte)'h' },
            new byte[] { (byte)'s', (byte)'h', (byte)'s', (byte)'q' },
            new byte[] { (byte)'q', (byte)'s', (byte)'h', (byte)'s' }
        };

        public readonly bool Correct;
        public readonly string Signature;
        public readonly DlkSection[] Sections;

        private DlkImage(string Signature, DlkSection[] Sections)
        {
            this.Signature = Signature;
            this.Sections = Sections;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static DlkImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize * 2))
                return null;
            if (!MatchAt(Data, 0, Magic))
                return null;

            var Signature = ReadSignature(Data, 0);
            if ((Signature == null) || !Signature.StartsWith("DLK", StringComparison.Ordinal))
                return null;

            var Sections = new List<DlkSection>();
            long Position = 0;

            while ((Position + HeaderSize <= Data.Length) && (Sections.Count < 16))
            {
                var Offset = (int)Position;
                if (!MatchAt(Data, Offset, Magic))
                    break;

                var Total = ReadLe32(Data, Offset + 0x2C);
                if (Total == 0)
                    break;

                var End = Position + HeaderSize + Total;
                if (End > Data.Length)
                    return null;

                var Type = Data[Offset + 0x46];
                var Flags = Data[Offset + 0x47];
                var Timestamp = ReadLe32(Data, Offset + 0x1C);

                var RawOffset = Offset + HeaderSize;
                var Wrapped = false;
                var InnerSize = 0u;
                var Crc = 0u;
                var PayloadOffset = RawOffset;
                var PayloadSize = (int)Total;

                if (MatchAt(Data, RawOffset, WrapperKernel) || MatchAt(Data, RawOffset, WrapperData))
                {
                    if (Total < WrapperSize)
                        return null;

                    InnerSize = ReadLe32(Data, RawOffset + 8);
                    Crc = ReadLe32(Data, RawOffset + 12);
                    if ((InnerSize == 0) || ((long)WrapperSize + InnerSize > Total))
                        return null;

                    Wrapped = true;
                    PayloadOffset = RawOffset + WrapperSize;
                    PayloadSize = (int)InnerSize;
                }

                var Kind = SectionKind(Type, Data, PayloadOffset, PayloadSize);
                Sections.Add(new DlkSection(Sections.Count, Offset, Type, Flags, Timestamp,
                    RawOffset, (int)Total, PayloadOffset, PayloadSize,
                    Wrapped, InnerSize, Crc, Kind));

                Position = End;
                if (Position == Data.Length)
                    break;
            }

            if (Sections.Count == 0)
                return null;

            // A DLK6 chain tiles the file; allow only zero padding at the end.
            for (var I = Position; I < Data.Length; I++)
                if (Data[I] != 0)
                    return null;

            return new DlkImage(Signature, Sections.ToArray());
        }

        public int TotalSize
        {
            get
            {
                var Last = Sections[Sections.Length - 1];
                return Last.RawPayloadOffset + Last.RawPayloadSize;
            }
        }

        private static string SectionKind(int Type, byte[] Data, int Offset, int Size)
        {
            if (Type == 4)
                return "kernel";
            if (Type == 8)
                return "rootfs";
            if (Size >= 4)
            {
                foreach (var Magic in SquashFsMagics)
                    if (MatchAt(Data, Offset, Magic))
                        return "squashfs";
            }
            return "part";
        }

        private static string ReadSignature(byte[] Data, int Offset)
        {
            var Builder = new StringBuilder(SignatureSize);
            for (var I = 0; I < SignatureSize; I++)
            {
                var Value = Data[Offset + I];
                if ((Value < 0x20) || (Value > 0x7E))
                    return null;
                Builder.Append((char)Value);
            }
            return Builder.ToString();
        }

        private static bool MatchAt(byte[] Data, int Offset, byte[] Value)
        {
            if ((Offset < 0) || ((long)Offset + Value.Length > Data.Length))
                return false;
            for (var I = 0; I < Value.Length; I++)
                if (Data[Offset + I] != Value[I])
                    return false;
            return true;
        }

        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
