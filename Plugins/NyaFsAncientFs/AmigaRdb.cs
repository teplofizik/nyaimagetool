using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>One partition from an Amiga Rigid Disk Block (RDB) image.</summary>
    public sealed class AmigaRdbPartition
    {
        public string Name = "";
        public uint BlockNumber;
        public long Offset;
        public long Length;
        public int FileSystemBlockSize = 512;
        public uint DosType;
        public uint LowCylinder;
        public uint HighCylinder;
        public uint Surfaces;
        public uint SectorsPerTrack;
        public uint ReservedBlocks;
        public uint PreallocBlocks;
        public int BootPriority;
        public byte[] PartitionFlags = Array.Empty<byte>();
        public bool Bootable;
        public string DosTypeName = "";
    }

    /// <summary>
    /// Minimal read-only Amiga RDB (Rigid Disk Block / PART) parser.
    /// Supports the standard 512-byte RDB block layout used by AmigaOS,
    /// WinUAE/FS-UAE, amitools rdbtool and AmiFUSE.
    /// </summary>
    public static class AmigaRdb
    {
        public const uint RdskMagic = 0x5244534B;
        public const uint PartMagic = 0x50415254;
        public const uint FshdMagic = 0x46534844;
        public const uint LsegMagic = 0x4C534547;
        public const uint PfsDiskType = 0x50465301;
        public const uint Pfs2DiskType = 0x50465302;
        public const uint Pfs3DiskType = 0x50465303;
        public const uint Pds1DiskType = 0x50445301;
        public const uint Pds2DiskType = 0x50445302;
        public const uint Pds3DiskType = 0x50445303;
        public const uint AfsDiskType = 0x41465301;
        public const uint MuafDiskType = 0x6D754146;
        public const uint MupfsDiskType = 0x6D755046;
        public const uint Sfs0DiskType = 0x53465300;
        public const uint Sfs2DiskType = 0x53465302;

        public static uint ReadBe32(byte[] Data, int Offset)
        {
            return ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
                   ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];
        }

        public static uint ReadBe32(byte[] Data, long Offset)
        {
            return ReadBe32(Data, checked((int)Offset));
        }

        public static void WriteBe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 24);
            Data[Offset + 1] = (byte)(Value >> 16);
            Data[Offset + 2] = (byte)(Value >> 8);
            Data[Offset + 3] = (byte)Value;
        }

        public static string DecodeLatin1(byte[] Data, int Offset, int Length)
        {
            var Sb = new StringBuilder(Length);
            for (int I = 0; I < Length; I++)
                Sb.Append((char)Data[Offset + I]);
            return Sb.ToString();
        }

        public static bool IsPfsDosType(uint Type)
        {
            return (Type == PfsDiskType) || (Type == Pfs2DiskType) ||
                (Type == Pfs3DiskType) || (Type == Pds1DiskType) ||
                (Type == Pds2DiskType) || (Type == Pds3DiskType) ||
                (Type == AfsDiskType) || (Type == MuafDiskType) ||
                (Type == MupfsDiskType);
        }

        public static bool IsSfsDosType(uint Type)
        {
            return (Type == Sfs0DiskType) || (Type == Sfs2DiskType);
        }

        public static bool IsOs9DosType(uint Type)
        {
            return (Type >= 0x4F533900) && (Type <= 0x4F533903);
        }

        public static bool IsAmigaDosType(uint Type)
        {
            return (Type >= 0x444F5300) && (Type <= 0x444F5307);
        }

        public static string DosTypeToString(uint Type)
        {
            if (IsPfsDosType(Type))
            {
                switch (Type)
                {
                    case PfsDiskType: return "PFS\\1";
                    case Pfs2DiskType: return "PFS\\2";
                    case Pfs3DiskType: return "PFS\\3";
                    case Pds1DiskType: return "PDS\\1";
                    case Pds2DiskType: return "PDS\\2";
                    case Pds3DiskType: return "PDS\\3";
                    case AfsDiskType: return "AFS\\1";
                    case MuafDiskType: return "muAF";
                    case MupfsDiskType: return "muPF";
                }
            }
            if (IsSfsDosType(Type))
                return (Type == Sfs2DiskType) ? "SFS\\2" : "SFS\\0";
            if (IsOs9DosType(Type))
                return "OS9\\" + (Type & 3).ToString();
            if (IsAmigaDosType(Type))
                return "DOS" + (Type & 7).ToString();
            var B = new char[4];
            for (int I = 0; I < 4; I++)
            {
                byte C = (byte)(Type >> ((3 - I) * 8));
                B[I] = (C >= 0x20 && C < 0x7F) ? (char)C : '.';
            }
            return new string(B);
        }

        public static bool IsRdb(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 512))
                return false;
            if (ReadBe32(Data, 0) != RdskMagic)
                return false;
            uint BlockBytes = ReadBe32(Data, 0x10);
            return (BlockBytes >= 512) && (BlockBytes <= 4096) &&
                ((BlockBytes & (BlockBytes - 1)) == 0);
        }

        private static byte[] ReadBlock(byte[] Data, long Offset, int Length)
        {
            if ((Offset < 0) || (Offset >= Data.Length))
                return null;
            int Count = (int)Math.Min(Length, (long)Data.Length - Offset);
            byte[] Result = new byte[Length];
            Buffer.BlockCopy(Data, (int)Offset, Result, 0, Count);
            return Result;
        }

        public static bool TryParse(byte[] Data, out List<AmigaRdbPartition> Partitions)
        {
            Partitions = new List<AmigaRdbPartition>();
            if (!IsRdb(Data))
                return false;
            return ParseRdb(Data, null, Data.Length, Partitions);
        }

        public static bool TryParse(ImageData Image, out List<AmigaRdbPartition> Partitions)
        {
            Partitions = new List<AmigaRdbPartition>();
            if ((Image == null) || (Image.Length < 512))
                return false;
            byte[] Head = Image.ReadArray(0, 512);
            if (ReadBe32(Head, 0) != RdskMagic)
                return false;
            uint BlockBytes = ReadBe32(Head, 0x10);
            if ((BlockBytes < 512) || (BlockBytes > 4096) || ((BlockBytes & (BlockBytes - 1)) != 0))
                return false;
            return ParseRdb(null, Image, Image.Length, Partitions);
        }

        private static byte[] ReadBlockFrom(byte[] Data, ImageData Image, long Offset, int Length)
        {
            if (Data != null)
                return ReadBlock(Data, Offset, Length);
            if ((Offset < 0) || (Offset >= Image.Length))
                return null;
            int Count = (int)Math.Min(Length, Image.Length - Offset);
            byte[] Result = new byte[Length];
            byte[] Actual = Image.ReadArray(Offset, Count);
            Buffer.BlockCopy(Actual, 0, Result, 0, Count);
            return Result;
        }

        private static bool ParseRdb(byte[] Data, ImageData Image, long TotalLength,
            List<AmigaRdbPartition> Partitions)
        {
            byte[] Rdsk = ReadBlockFrom(Data, Image, 0, 512);
            if ((Rdsk == null) || (ReadBe32(Rdsk, 0) != RdskMagic))
                return false;
            uint BlockBytes = ReadBe32(Rdsk, 0x10);
            if ((BlockBytes < 512) || (BlockBytes > 4096) ||
                ((BlockBytes & (BlockBytes - 1)) != 0))
                return false;
            uint PartBlock = ReadBe32(Rdsk, 0x1C);
            var Seen = new HashSet<uint>();
            int Guard = 0;
            while ((PartBlock != 0xFFFFFFFF) && (PartBlock != 0) && (Guard++ < 1024))
            {
                if (!Seen.Add(PartBlock))
                    break;
                long Offset = (long)PartBlock * BlockBytes;
                byte[] Part = ReadBlockFrom(Data, Image, Offset, 512);
                if ((Part == null) || (ReadBe32(Part, 0) != PartMagic))
                    break;

                int NameLen = Part[0x24];
                if (NameLen > 31)
                    NameLen = 31;
                var P = new AmigaRdbPartition
                {
                    BlockNumber = PartBlock,
                    Name = DecodeLatin1(Part, 0x25, NameLen).TrimEnd('\0', ' '),
                    Bootable = (Part[0x14] & 0x01) != 0
                };
                int Env = 0x80;
                uint SizeBlockLongs = ReadBe32(Part, Env + 0x04);
                P.FileSystemBlockSize = (int)(SizeBlockLongs * 4);
                if ((P.FileSystemBlockSize < 256) || (P.FileSystemBlockSize > 65536))
                    P.FileSystemBlockSize = (int)BlockBytes;
                P.Surfaces = ReadBe32(Part, Env + 0x0C);
                P.SectorsPerTrack = ReadBe32(Part, Env + 0x14);
                P.ReservedBlocks = ReadBe32(Part, Env + 0x18);
                P.PreallocBlocks = ReadBe32(Part, Env + 0x1C);
                P.LowCylinder = ReadBe32(Part, Env + 0x24);
                P.HighCylinder = ReadBe32(Part, Env + 0x28);
                P.BootPriority = unchecked((int)ReadBe32(Part, Env + 0x3C));
                P.DosType = ReadBe32(Part, Env + 0x40);
                P.DosTypeName = DosTypeToString(P.DosType);

                if ((P.Surfaces > 0) && (P.SectorsPerTrack > 0) &&
                    (P.HighCylinder >= P.LowCylinder))
                {
                    long CylBlocks = (long)P.Surfaces * P.SectorsPerTrack;
                    P.Offset = (long)P.LowCylinder * CylBlocks * BlockBytes;
                    P.Length = (long)(P.HighCylinder - P.LowCylinder + 1) * CylBlocks * BlockBytes;
                    if ((P.Offset < TotalLength) && (P.Length > 0))
                    {
                        if (P.Offset + P.Length > TotalLength)
                            P.Length = TotalLength - P.Offset;
                        Partitions.Add(P);
                    }
                }
                PartBlock = ReadBe32(Part, 0x10);
            }
            return true;
        }
    }
}
