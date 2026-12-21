using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>AMSDOS disk geometry: 40 tracks, 1 side, 9 sectors of 512 bytes, 1 KiB blocks.</summary>
    public sealed class AmsdosFormat
    {
        public const int Tracks = 40;
        public const int Sides = 1;
        public const int SectorsPerTrack = 9;
        public const int SectorSize = 512;
        public const int BlockSize = 1024;
        public const int DirectoryEntries = 64;
        public const int DirectoryBlocks = 2;
        public const int RecordSize = 128;
        public const int HeaderSize = 128;

        public static readonly AmsdosFormat Data =
            new AmsdosFormat("data", 0xC1, 0, 180);
        public static readonly AmsdosFormat System =
            new AmsdosFormat("system", 0x41, 2, 171);

        public readonly string Name;
        /// <summary>First sector ID (R) used on every track: 0xC1 for DATA, 0x41 for SYSTEM.</summary>
        public readonly int FirstSectorId;
        /// <summary>Reserved tracks before the AMSDOS/CP/M data area (0 or 2).</summary>
        public readonly int ReservedTracks;
        /// <summary>Number of 1 KiB blocks in the volume, including the two directory blocks.</summary>
        public readonly int Blocks;

        private AmsdosFormat(string Name, int FirstSectorId, int ReservedTracks, int Blocks)
        {
            this.Name = Name;
            this.FirstSectorId = FirstSectorId;
            this.ReservedTracks = ReservedTracks;
            this.Blocks = Blocks;
        }

        public int DataBlocks => Blocks - DirectoryBlocks;
        public int BaseSectorId => FirstSectorId;

        public static AmsdosFormat ByName(string Name)
        {
            if (string.Equals(Name, "system", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Name, "cpm", StringComparison.OrdinalIgnoreCase))
                return System;
            if (string.Equals(Name, "data", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Name, "amsdos", StringComparison.OrdinalIgnoreCase))
                return Data;
            return null;
        }

        public override string ToString() => Name;
    }

    /// <summary>AMSDOS 128-byte file header helpers (prefixing binary/BASIC files).</summary>
    public static class AmsdosHeader
    {
        public const int Size = 128;
        public const int TypeOffset = 0x12;
        public const int LoadOffset = 0x15;
        public const int Length16Offset = 0x18;
        public const int ExecOffset = 0x1A;
        public const int Length24Offset = 0x40;
        public const int ChecksumOffset = 0x43;
        public const int ChecksumCovered = 67;

        /// <summary>
        /// Parse a checksum-valid AMSDOS header at the start of <paramref name="Raw"/>.
        /// The declared 24-bit payload length must fit in the remaining bytes.
        /// </summary>
        public static bool TryParse(byte[] Raw, out int Type, out int LoadAddress,
            out int ExecAddress, out int Length)
        {
            Type = 0;
            LoadAddress = 0;
            ExecAddress = 0;
            Length = 0;
            if ((Raw == null) || (Raw.Length < Size))
                return false;

            bool Any = false;
            for (int I = 0; I < ChecksumOffset + 2; I++)
            {
                if (Raw[I] != 0)
                {
                    Any = true;
                    break;
                }
            }
            if (!Any)
                return false;

            int Sum = 0;
            for (int I = 0; I < ChecksumCovered; I++)
                Sum += Raw[I];
            Sum &= 0xFFFF;
            int Stored = Raw[ChecksumOffset] | (Raw[ChecksumOffset + 1] << 8);
            if (Sum != Stored)
                return false;

            int Len = Raw[Length24Offset] |
                (Raw[Length24Offset + 1] << 8) |
                (Raw[Length24Offset + 2] << 16);
            if (Len > Raw.Length - Size)
                return false;

            Type = Raw[TypeOffset];
            LoadAddress = Raw[LoadOffset] | (Raw[LoadOffset + 1] << 8);
            ExecAddress = Raw[ExecOffset] | (Raw[ExecOffset + 1] << 8);
            Length = Len;
            return true;
        }

        /// <summary>Build a 128-byte AMSDOS header with a valid checksum.</summary>
        public static byte[] Build(string Field11, int Type, int LoadAddress,
            int ExecAddress, int Length)
        {
            var Header = new byte[Size];
            if (!string.IsNullOrEmpty(Field11))
            {
                int Count = Math.Min(11, Field11.Length);
                for (int I = 0; I < Count; I++)
                    Header[1 + I] = (byte)Field11[I];
            }

            Header[TypeOffset] = (byte)(Type & 0xFF);
            Header[LoadOffset] = (byte)(LoadAddress & 0xFF);
            Header[LoadOffset + 1] = (byte)((LoadAddress >> 8) & 0xFF);
            Header[Length16Offset] = (byte)(Length & 0xFF);
            Header[Length16Offset + 1] = (byte)((Length >> 8) & 0xFF);
            Header[ExecOffset] = (byte)(ExecAddress & 0xFF);
            Header[ExecOffset + 1] = (byte)((ExecAddress >> 8) & 0xFF);
            Header[Length24Offset] = (byte)(Length & 0xFF);
            Header[Length24Offset + 1] = (byte)((Length >> 8) & 0xFF);
            Header[Length24Offset + 2] = (byte)((Length >> 16) & 0xFF);

            int Sum = 0;
            for (int I = 0; I < ChecksumCovered; I++)
                Sum += Header[I];
            Sum &= 0xFFFF;
            Header[ChecksumOffset] = (byte)(Sum & 0xFF);
            Header[ChecksumOffset + 1] = (byte)((Sum >> 8) & 0xFF);
            return Header;
        }
    }
}
