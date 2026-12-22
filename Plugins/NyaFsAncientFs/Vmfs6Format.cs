using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// On-disk constants and helpers for VMware VMFS6 (format 6.82, LVM6).
    /// Layout reference: openvmfs docs/format (erSitzt/openvmfs, Apache-2.0).
    /// </summary>
    internal static class Vmfs6Format
    {
        public const int SectorSize = 512;
        public const long LvmDeviceHeaderOffset = 0x100000;
        public const uint LvmMagic = 0xC001D00D;
        public const int LvmDeviceHeaderSize = 0xD6;
        public const int VolumeDescriptorSize = 512;
        public const long VolumeAreaSectors = 1024;
        public const long DeviceNameTableSize = 32 * 256;
        public const int DeviceNameSize = 256;
        public const int PeEntryStride = 128;
        public const long MaxPeEntries = 8192;
        public const long PeUnitSize = 256L << 20;
        public const uint VolStateNormal = 1;
        public const long FsDescriptorOffset = 0x200000;
        public const uint FsMagic = 0x2FABF15E;
        public const uint FsMagicVmfsL = 0x2FABF15F;
        public const int FsDescriptorReadSize = 0x170;
        public const uint FsMajor = 24;
        public const byte FsMinorVerified = 82;
        public const long HeartbeatOffset = 0x300000;
        public const int HeartbeatSlots = 1024;
        public const uint HeartbeatFree = 0xABCDEF01;
        public const uint HeartbeatInUse = 0xABCDEF02;
        public const int MetadataBlockSize = 4096;
        public const int DescriptorSize = 8192;
        public const int ResidentOffset = 0x1200;
        public const int ResidentCapacity = 0xE00; // 3584
        public const int AddressArrayOffset = 0x1600;
        public const int AddressArrayCount = 320;
        public const int SubBlockSize = 65536;
        public const int PointerBlockSize = 65536;
        public const int PointersPerBlock = 8192;
        public const long FileBlockSize = 1L << 20;
        public const int FileBlockShift = 20;
        public const int LargeBlockShift = 9;
        public const int LfbShift = 29;
        public const int SfbPerCluster = 512;
        public const int ResourceHeaderSize = 0x58;
        public const uint ResourceMagic = 0x72666D64;

        public const uint DirHeaderVersion = 0x00F50001;
        public const int DirHeaderSize = 0x5F8;
        public const long DirHeaderBlockSize = 0x10000;
        public const int DirEntrySize = 0x120;
        public const int DirBlockHeaderSize = 0x40;
        public const int DirMaxMapBlocks = 128;
        public const ushort DirBlockTypeEntries = 1;
        public const ushort DirBlockTypeLinks = 2;
        public const ushort DirBlockTypeAllocMap = 3;

        public const uint LockTypeFd = 0x10C00001;
        public const uint FileMetadataSignature = 0x66646D64;

        public const uint KindDirectory = 2;
        public const uint KindRegular = 3;
        public const uint KindSymlink = 4;
        public const uint KindSystem = 5;
        public const uint KindRawDeviceMap = 6;

        public static readonly byte[] VmfsPartitionTypeGuid =
        {
            0x2A, 0xE0, 0x31, 0xAA, 0x0F, 0x40, 0xDB, 0x11,
            0x95, 0x90, 0x00, 0x0C, 0x29, 0x11, 0xD1, 0xB8
        };

        public static ushort ReadU16(byte[] B, int O) =>
            (ushort)(B[O] | (B[O + 1] << 8));

        public static uint ReadU32(byte[] B, int O) =>
            (uint)(B[O] | (B[O + 1] << 8) | (B[O + 2] << 16) | (B[O + 3] << 24));

        public static ulong ReadU64(byte[] B, int O) =>
            (ulong)ReadU32(B, O) | ((ulong)ReadU32(B, O + 4) << 32);

        public static long CheckedAdd(long A, long B, string What)
        {
            checked
            {
                return A + B;
            }
        }

        public static long CheckedMul(long A, long B, string What)
        {
            checked
            {
                return A * B;
            }
        }

        public static bool IsValidGuid(byte[] B, int O, byte[] Guid)
        {
            for (int I = 0; I < 16; I++)
                if (B[O + I] != Guid[I])
                    return false;
            return true;
        }

        public static bool AllZero(byte[] B, int O, int Len)
        {
            for (int I = 0; I < Len; I++)
                if (B[O + I] != 0)
                    return false;
            return true;
        }

        public static string DecodeText(byte[] B, int O, int Len)
        {
            int End = O;
            int Limit = O + Len;
            while (End < Limit && B[End] != 0)
                End++;
            return Encoding.UTF8.GetString(B, O, End - O);
        }

        private static uint[] CrcTable;

        public static uint Crc32(byte[] Data, int Offset, int Length)
        {
            if (CrcTable == null)
            {
                var T = new uint[256];
                for (uint I = 0; I < 256; I++)
                {
                    uint C = I;
                    for (int J = 0; J < 8; J++)
                        C = (C & 1) != 0 ? 0xEDB88320u ^ (C >> 1) : C >> 1;
                    T[I] = C;
                }
                CrcTable = T;
            }
            uint Crc = 0xFFFFFFFFu;
            for (int I = 0; I < Length; I++)
                Crc = CrcTable[(Crc ^ Data[Offset + I]) & 0xFF] ^ (Crc >> 8);
            return ~Crc;
        }

        public static DateTime FromUnix(uint Seconds)
        {
            try
            {
                return DateTimeOffset.FromUnixTimeSeconds((long)Seconds).UtcDateTime;
            }
            catch
            {
                return DateTime.MinValue;
            }
        }
    }

    internal sealed class Vmfs6Uuid
    {
        public readonly byte[] Bytes;
        public Vmfs6Uuid(byte[] Source, int Offset)
        {
            Bytes = new byte[16];
            Buffer.BlockCopy(Source, Offset, Bytes, 0, 16);
        }
        public Vmfs6Uuid(byte[] Bytes)
        {
            this.Bytes = (byte[])Bytes.Clone();
        }
        public bool IsZero()
        {
            for (int I = 0; I < 16; I++)
                if (Bytes[I] != 0) return false;
            return true;
        }
        public bool Equals(Vmfs6Uuid Other)
        {
            if (Other == null) return false;
            for (int I = 0; I < 16; I++)
                if (Bytes[I] != Other.Bytes[I]) return false;
            return true;
        }
        public override string ToString()
        {
            uint Seconds = Vmfs6Format.ReadU32(Bytes, 0);
            uint Fraction = Vmfs6Format.ReadU32(Bytes, 4);
            ushort Rand = Vmfs6Format.ReadU16(Bytes, 8);
            var Sb = new StringBuilder(36);
            Sb.Append(Seconds.ToString("x8")).Append('-');
            Sb.Append(Fraction.ToString("x8")).Append('-');
            Sb.Append(Rand.ToString("x4")).Append('-');
            for (int I = 10; I < 16; I++)
                Sb.Append(Bytes[I].ToString("x2"));
            return Sb.ToString();
        }
    }

    internal sealed class Vmfs6FdAddr
    {
        public readonly uint Raw;
        private Vmfs6FdAddr(uint Raw) { this.Raw = Raw; }
        public static readonly Vmfs6FdAddr Root = new Vmfs6FdAddr(4);

        public static Vmfs6FdAddr FromRaw(uint Raw)
        {
            if ((Raw & 7u) != 4u)
                throw new InvalidOperationException("VMFS6: 0x" + Raw.ToString("x") + " is not a file descriptor address");
            if ((Raw & 0x38u) != 0)
                throw new InvalidOperationException("VMFS6: file descriptor address uses unknown bits: 0x" + Raw.ToString("x"));
            return new Vmfs6FdAddr(Raw);
        }

        public static Vmfs6FdAddr System(uint Resource) =>
            new Vmfs6FdAddr(((Resource & 0x3FFu) << 22) | 4u);

        public ulong Cluster => (Raw >> 6) & 0xFFFFu;
        public ulong Resource => Raw >> 22;
        public override string ToString() => "vmfs6:" + Raw.ToString("x");
    }

    internal enum Vmfs6AddrKind
    {
        Null,
        SmallFileBlock,
        LargeFileBlock,
        SubBlock,
        PointerBlock,
        PointerBlock2
    }

    internal sealed class Vmfs6Addr
    {
        public Vmfs6AddrKind Kind;
        public ulong Cluster;
        public ulong Resource;
        public ulong Block;
        public byte Tbz;

        public static Vmfs6Addr Decode(ulong Raw)
        {
            if (Raw == 0)
                return new Vmfs6Addr { Kind = Vmfs6AddrKind.Null };
            ulong Kind = Raw & 7UL;
            const ulong CowBit = 1UL << 5;
            ulong Known;
            switch (Kind)
            {
                case 1:
                    Known = 7UL | CowBit | (0xFFUL << 7) | (0x7FFFFFFFUL << 15) | (0x1FFFUL << 51);
                    break;
                case 7:
                    Known = 7UL | CowBit | (0xFFUL << 7) | (0x7FFFFFFFUL << 15);
                    break;
                case 2:
                case 3:
                case 5:
                    Known = 7UL | CowBit | (0xFFFFFFFFFUL << 6) | (0xFFUL << 56);
                    break;
                default:
                    throw new InvalidOperationException("VMFS6: block address 0x" + Raw.ToString("x16") + " has unexpected type " + Kind);
            }
            if ((Raw & ~Known) != 0)
                throw new InvalidOperationException("VMFS6: block address 0x" + Raw.ToString("x16") + " uses unknown bits");
            if ((Raw & CowBit) != 0)
                throw new InvalidOperationException("VMFS6: copy-on-write block address is not supported");
            byte Tbz = (byte)((Raw >> 7) & 0xFF);
            switch (Kind)
            {
                case 1:
                    return new Vmfs6Addr
                    {
                        Kind = Vmfs6AddrKind.SmallFileBlock,
                        Cluster = (Raw >> 15) & 0x7FFFFFFFUL,
                        Resource = Raw >> 51,
                        Tbz = Tbz
                    };
                case 7:
                    return new Vmfs6Addr
                    {
                        Kind = Vmfs6AddrKind.LargeFileBlock,
                        Block = (Raw >> 15) & 0x7FFFFFFFUL,
                        Tbz = Tbz
                    };
                case 2:
                    return new Vmfs6Addr
                    {
                        Kind = Vmfs6AddrKind.SubBlock,
                        Cluster = (Raw >> 6) & 0xFFFFFFFFFUL,
                        Resource = Raw >> 56
                    };
                case 3:
                    return new Vmfs6Addr
                    {
                        Kind = Vmfs6AddrKind.PointerBlock,
                        Cluster = (Raw >> 6) & 0xFFFFFFFFFUL,
                        Resource = Raw >> 56
                    };
                default:
                    return new Vmfs6Addr
                    {
                        Kind = Vmfs6AddrKind.PointerBlock2,
                        Cluster = (Raw >> 6) & 0xFFFFFFFFFUL,
                        Resource = Raw >> 56
                    };
            }
        }
    }

    internal sealed class Vmfs6ResourceHeader
    {
        public long ResourcesPerCluster;
        public long ClustersPerGroup;
        public long FirstGroupOffset;
        public long ResourceSize;
        public long GroupSize;
        public long GroupCount;
        public uint Flags;
        public uint NestedHeaderOffset;

        public static Vmfs6ResourceHeader Parse(byte[] Raw, string File)
        {
            if (Raw == null || Raw.Length < Vmfs6Format.ResourceHeaderSize)
                throw new InvalidOperationException("VMFS6: " + File + " resource header is too small");
            uint Sig = Vmfs6Format.ReadU32(Raw, 0x20);
            if (Sig != Vmfs6Format.ResourceMagic)
                throw new InvalidOperationException("VMFS6: " + File + " bad resource header signature 0x" + Sig.ToString("x8"));
            return new Vmfs6ResourceHeader
            {
                ResourcesPerCluster = Vmfs6Format.ReadU32(Raw, 0x00),
                ClustersPerGroup = Vmfs6Format.ReadU32(Raw, 0x04),
                FirstGroupOffset = Vmfs6Format.ReadU32(Raw, 0x08),
                ResourceSize = Vmfs6Format.ReadU32(Raw, 0x0C),
                GroupSize = Vmfs6Format.ReadU32(Raw, 0x10),
                GroupCount = Vmfs6Format.ReadU32(Raw, 0x18),
                Flags = Vmfs6Format.ReadU32(Raw, 0x28),
                NestedHeaderOffset = Vmfs6Format.ReadU32(Raw, 0x34)
            };
        }

        public long ResourceOffset(long Cluster, long Resource, string File)
        {
            if ((Flags & 2) != 0)
                throw new InvalidOperationException("VMFS6: " + File + " nested resource groups are not supported");
            if (ClustersPerGroup <= 0 || ResourcesPerCluster <= 0)
                throw new InvalidOperationException("VMFS6: " + File + " empty resource layout");
            long Group = Cluster / ClustersPerGroup;
            long InGroup = Cluster % ClustersPerGroup;
            if (Resource < 0 || Resource >= ResourcesPerCluster || Group < 0 || Group >= GroupCount)
                throw new InvalidOperationException("VMFS6: " + File + " resource <cluster " + Cluster + ", resource " + Resource + "> is out of range");
            long HeaderSize = Vmfs6Format.MetadataBlockSize * 2;
            long ClusterSize = checked(ResourcesPerCluster * ResourceSize);
            long Offset = checked(FirstGroupOffset + Group * GroupSize);
            Offset = checked(Offset + ClustersPerGroup * HeaderSize);
            Offset = checked(Offset + InGroup * ClusterSize);
            Offset = checked(Offset + Resource * ResourceSize);
            return Offset;
        }
    }
}
