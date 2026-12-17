using System;
using System.Text;

namespace NyaFsNetgear
{
    public enum NetgearVariant
    {
        Unknown,
        Chk,
        Img
    }

    /// <summary>
    /// Netgear router firmware:
    ///  - CHK: `*#$^` header (big-endian lengths/checksums) + board id + kernel + rootfs;
    ///  - IMG: text `device:`/`version:`/`region:` header + SquashFS (`sqsh`/`hsqs`).
    /// </summary>
    public sealed class NetgearFirmware
    {
        public const uint ChkMagic = 0x2A23245E; // "*#$^"

        public readonly bool Correct;
        public readonly byte[] Raw;
        public readonly NetgearVariant Variant;
        public readonly string BoardId;
        public readonly string Device;
        public readonly string Version;
        public readonly string Region;
        public readonly int HeaderSize;
        public readonly int KernelOffset;
        public readonly int KernelSize;
        public readonly int RootFsOffset;
        public readonly int RootFsSize;
        public readonly uint KernelChecksum;
        public readonly uint RootFsChecksum;
        public readonly uint ImageChecksum;
        public readonly uint HeaderChecksum;

        private NetgearFirmware(byte[] Raw, NetgearVariant Variant, string BoardId,
            string Device, string Version, string Region,
            int HeaderSize, int KernelOffset, int KernelSize,
            int RootFsOffset, int RootFsSize,
            uint KernelChecksum, uint RootFsChecksum, uint ImageChecksum, uint HeaderChecksum)
        {
            this.Raw = Raw;
            this.Variant = Variant;
            this.BoardId = BoardId;
            this.Device = Device;
            this.Version = Version;
            this.Region = Region;
            this.HeaderSize = HeaderSize;
            this.KernelOffset = KernelOffset;
            this.KernelSize = KernelSize;
            this.RootFsOffset = RootFsOffset;
            this.RootFsSize = RootFsSize;
            this.KernelChecksum = KernelChecksum;
            this.RootFsChecksum = RootFsChecksum;
            this.ImageChecksum = ImageChecksum;
            this.HeaderChecksum = HeaderChecksum;
            Correct = true;
        }

        public bool HasKernel => KernelSize > 0;
        public bool HasRootFs => RootFsSize > 0;

        public static NetgearFirmware TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 0x40))
                return null;

            if (ReadBe32(Data, 0) == ChkMagic)
                return ParseChk(Data);

            if (MatchAt(Data, 0, Encoding.ASCII.GetBytes("device:")))
                return ParseImg(Data);

            return null;
        }

        private static NetgearFirmware ParseChk(byte[] Data)
        {
            var HeaderSize = ReadBe32(Data, 4);
            if ((HeaderSize < 0x28) || (HeaderSize > (uint)Data.Length))
                return null;

            var BoardId = ReadString(Data, 0x28, (int)HeaderSize - 0x28);
            if (!IsPrintable(BoardId))
                return null;

            var KernelLength = ReadBe32(Data, 24);
            var RootFsLength = ReadBe32(Data, 28);
            if (((long)HeaderSize + KernelLength + RootFsLength) > Data.Length)
                return null;

            var KernelOffset = (int)HeaderSize;
            var RootFsOffset = (int)(HeaderSize + KernelLength);
            var RootFsSize = (int)RootFsLength;

            var Inner = FindSquashFs(Data, RootFsOffset, RootFsOffset + RootFsSize);
            if (Inner >= 0)
            {
                RootFsOffset = Inner;
                RootFsSize = (int)(HeaderSize + KernelLength + RootFsLength) - Inner;
            }

            return new NetgearFirmware(Data, NetgearVariant.Chk, BoardId, null, null, null,
                (int)HeaderSize, KernelOffset, (int)KernelLength,
                RootFsOffset, RootFsSize,
                ReadBe32(Data, 16), ReadBe32(Data, 20),
                ReadBe32(Data, 32), ReadBe32(Data, 36));
        }

        private static NetgearFirmware ParseImg(byte[] Data)
        {
            var Text = Encoding.ASCII.GetString(Data, 0, Math.Min(0x200, Data.Length));
            var Device = Field(Text, "device:");
            var Version = Field(Text, "version:");
            var Region = Field(Text, "region:");
            if (String.IsNullOrEmpty(Device) || String.IsNullOrEmpty(Version))
                return null;

            var RootFsOffset = FindSquashFs(Data, 0x40, Data.Length);
            if (RootFsOffset < 0)
                RootFsOffset = FindSquashMagic(Data, 0x40, Math.Min(0x1000, Data.Length));
            if (RootFsOffset < 0)
                return null;

            var KernelOffset = FindUImage(Data, 0x40, RootFsOffset);
            var KernelSize = 0;
            if (KernelOffset >= 0)
            {
                var PayloadSize = ReadBe32(Data, KernelOffset + 12);
                if ((PayloadSize > 0) && (KernelOffset + 64L + PayloadSize <= RootFsOffset))
                    KernelSize = (int)(64 + PayloadSize);
                else
                    KernelOffset = -1;
            }
            if (KernelOffset < 0)
                KernelOffset = 0;

            return new NetgearFirmware(Data, NetgearVariant.Img, null,
                Device, Version, Region,
                RootFsOffset, KernelOffset, KernelSize, RootFsOffset, Data.Length - RootFsOffset,
                0, 0, 0, 0);
        }

        private static int FindUImage(byte[] Data, int Start, int End)
        {
            var Limit = Math.Min(End - 64, Data.Length - 64);
            for (var I = Math.Max(0, Start); I <= Limit; I += 4)
            {
                if ((Data[I] == 0x27) && (Data[I + 1] == 0x05) &&
                    (Data[I + 2] == 0x19) && (Data[I + 3] == 0x56))
                    return I;
            }
            return -1;
        }

        private static string Field(string Text, string Name)
        {
            var Start = Text.IndexOf(Name, StringComparison.OrdinalIgnoreCase);
            if (Start < 0)
                return null;
            Start += Name.Length;
            var End = Text.IndexOf('\n', Start);
            if (End < 0)
                End = Text.Length;
            return Text.Substring(Start, End - Start).TrimEnd('\r', ' ', '\0');
        }

        private static int FindSquashFs(byte[] Data, int Start, int End)
        {
            var Limit = Math.Min(End, Data.Length);
            for (var I = Math.Max(0, Start); I + 96 <= Limit; I++)
            {
                var Little = (Data[I] == (byte)'h') && (Data[I + 1] == (byte)'s') &&
                             (Data[I + 2] == (byte)'q') && (Data[I + 3] == (byte)'s');
                var Big = (Data[I] == (byte)'s') && (Data[I + 1] == (byte)'q') &&
                          (Data[I + 2] == (byte)'s') && (Data[I + 3] == (byte)'h');
                if (!Little && !Big)
                    continue;

                var Block = Little ? ReadLe32(Data, I + 12) : ReadBe32(Data, I + 12);
                var Major = Little ? ReadLe16(Data, I + 28) : ReadBe16(Data, I + 28);
                if ((Major == 4) && (Block >= 4096) && (Block <= 1048576) &&
                    ((Block & (Block - 1)) == 0))
                    return I;
            }

            return -1;
        }

        private static int FindSquashMagic(byte[] Data, int Start, int End)
        {
            var Limit = Math.Min(End, Data.Length);
            for (var I = Math.Max(0, Start); I + 4 <= Limit; I++)
            {
                var Little = (Data[I] == (byte)'h') && (Data[I + 1] == (byte)'s') &&
                             (Data[I + 2] == (byte)'q') && (Data[I + 3] == (byte)'s');
                var Big = (Data[I] == (byte)'s') && (Data[I + 1] == (byte)'q') &&
                          (Data[I + 2] == (byte)'s') && (Data[I + 3] == (byte)'h');
                if (Little || Big)
                    return I;
            }

            return -1;
        }

        private static bool IsPrintable(string Value)
        {
            foreach (var C in Value)
                if ((C < 0x20) || (C > 0x7E))
                    return false;
            return true;
        }

        private static bool MatchAt(byte[] Data, int Offset, byte[] Value)
        {
            if ((Offset < 0) || (Offset + Value.Length > Data.Length))
                return false;
            for (var I = 0; I < Value.Length; I++)
                if (Data[Offset + I] != Value[I])
                    return false;
            return true;
        }

        private static string ReadString(byte[] Data, int Offset, int Length)
        {
            var End = Offset;
            var Limit = Math.Min(Offset + Length, Data.Length);
            while ((End < Limit) && (Data[End] != 0))
                End++;
            return Encoding.ASCII.GetString(Data, Offset, End - Offset);
        }

        private static ushort ReadBe16(byte[] Data, int Offset) =>
            (ushort)((Data[Offset] << 8) | Data[Offset + 1]);

        private static ushort ReadLe16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private static uint ReadBe32(byte[] Data, int Offset) =>
            (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) | (Data[Offset + 2] << 8) | Data[Offset + 3]);

        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
