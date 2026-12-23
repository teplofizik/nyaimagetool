using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsBtrfs
{
    /// <summary>On-disk constants and little-endian accessors for Btrfs.</summary>
    internal static class BtrfsFormat
    {
        public const int SuperblockOffset = 0x10000;
        public const long SuperblockMirror1 = 0x4000000;
        public const long SuperblockMirror2 = 0x4000000000;
        public const int SuperblockSize = 4096;
        public const int HeaderSize = 101;
        public const int DiskKeySize = 17;
        public const int ItemSize = 25;
        public const int NodePtrSize = 33;
        public const int MaxTreeLevel = 8;

        public const ulong Magic = 0x4D5F53665248425F; // "_BHRfS_M" little-endian

        // Superblock field offsets.
        public const int SbFsid = 0x20;
        public const int SbBytenr = 0x30;
        public const int SbMagic = 0x40;
        public const int SbRoot = 0x50;
        public const int SbChunkRoot = 0x58;
        public const int SbLogRoot = 0x60;
        public const int SbLogRootTransid = 0x68;
        public const int SbTotalBytes = 0x70;
        public const int SbBytesUsed = 0x78;
        public const int SbRootDirObjectid = 0x80;
        public const int SbNumDevices = 0x88;
        public const int SbSectorSize = 0x90;
        public const int SbNodeSize = 0x94;
        public const int SbSysChunkArraySize = 0xA0;
        public const int SbIncompatFlags = 0xBC;
        public const int SbCsumType = 0xC4;
        public const int SbRootLevel = 0xC6;
        public const int SbChunkRootLevel = 0xC7;
        public const int SbLogRootLevel = 0xC8;
        public const int SbLabel = 0x12B;
        public const int SbMetadataUuid = 0x23B;
        public const int SbSysChunkArray = 0x32B;
        public const int SysChunkArraySize = 2048;

        // Key types.
        public const byte KeyInodeItem = 1;
        public const byte KeyInodeRef = 12;
        public const byte KeyInodeExtref = 13;
        public const byte KeyXattrItem = 24;
        public const byte KeyDirLogItem = 60;
        public const byte KeyDirLogIndex = 72;
        public const byte KeyDirItem = 84;
        public const byte KeyDirIndex = 96;
        public const byte KeyExtentData = 108;
        public const byte KeyExtentCsum = 128;
        public const byte KeyRootItem = 132;
        public const byte KeyExtentItem = 168;
        public const byte KeyMetadataItem = 169;
        public const byte KeyTreeBlockRef = 176;
        public const byte KeyExtentDataRef = 178;
        public const byte KeyRootBackref = 144;
        public const byte KeyRootRef = 156;
        public const byte KeyBlockGroupItem = 192;
        public const byte KeyDevExtent = 204;
        public const byte KeyDevItem = 216;
        public const byte KeyChunkItem = 228;
        public const byte KeyUuidSubvol = 251;

        // Object ids.
        public const ulong TreeLogObjectid = ulong.MaxValue - 5; // -6, tree log root items
        public const ulong RootTreeObjectid = 1;
        public const ulong ExtentTreeObjectid = 2;
        public const ulong ChunkTreeObjectid = 3;
        public const ulong DevTreeObjectid = 4;
        public const ulong FsTreeObjectid = 5;
        public const ulong RootTreeDirObjectid = 6;
        public const ulong CsumTreeObjectid = 7;
        public const ulong UuidTreeObjectid = 9;
        public const ulong ExtentCsumObjectid = ulong.MaxValue - 9;
        public const ulong DataRelocTreeObjectid = ulong.MaxValue - 8;
        public const ulong FirstFreeObjectid = 256;
        public const ulong FirstChunkTreeObjectid = 256;
        public const ulong DevItemsObjectid = 1;

        // Incompatible flags.
        public const ulong IncompatMixedBackref = 1UL << 0;
        public const ulong IncompatDefaultSubvol = 1UL << 1;
        public const ulong IncompatMixedGroups = 1UL << 2;
        public const ulong IncompatCompressLzo = 1UL << 3;
        public const ulong IncompatCompressZstd = 1UL << 4;
        public const ulong IncompatBigMetadata = 1UL << 5;
        public const ulong IncompatExtendedIref = 1UL << 6;
        public const ulong IncompatRaid56 = 1UL << 7;
        public const ulong IncompatSkinnyMetadata = 1UL << 8;
        public const ulong IncompatNoHoles = 1UL << 9;
        public const ulong IncompatMetadataUuid = 1UL << 10;
        public const ulong IncompatRaid1C34 = 1UL << 11;
        public const ulong IncompatZoned = 1UL << 12;

        // Chunk profile bits.
        public const ulong ChunkTypeData = 1;
        public const ulong ChunkTypeSystem = 2;
        public const ulong ChunkTypeMetadata = 4;
        public const ulong ChunkTypeRaid0 = 8;
        public const ulong ChunkTypeRaid1 = 16;
        public const ulong ChunkTypeDup = 32;
        public const ulong ChunkTypeRaid10 = 64;
        public const ulong ChunkTypeRaid5 = 128;
        public const ulong ChunkTypeRaid6 = 256;
        public const ulong ChunkTypeRaid1C3 = 512;
        public const ulong ChunkTypeRaid1C4 = 1024;

        // Compression.
        public const byte CompressionNone = 0;
        public const byte CompressionZlib = 1;
        public const byte CompressionLzo = 2;
        public const byte CompressionZstd = 3;

        // File extent types.
        public const byte ExtentInline = 0;
        public const byte ExtentReg = 1;
        public const byte ExtentPrealloc = 2;

        // Extent item flags.
        public const ulong ExtentFlagData = 1;
        public const ulong ExtentFlagTreeBlock = 2;

        // Directory entry file types (BTRFS_FT_*).
        public const byte FtFile = 1;
        public const byte FtDir = 2;
        public const byte FtChar = 3;
        public const byte FtBlock = 4;
        public const byte FtFifo = 5;
        public const byte FtSocket = 6;
        public const byte FtSymlink = 7;

        public const int CsumSizeCrc32 = 4;
        public const int CsumSizeXxhash = 8;
        public const int CsumSizeSha256 = 32;
        public const int CsumSizeBlake2 = 32;

        public static ushort U16(byte[] Data, long Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        public static uint U32(byte[] Data, long Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) |
                (Data[Offset + 3] << 24));

        public static ulong U64(byte[] Data, long Offset) =>
            (ulong)Data[Offset] | ((ulong)Data[Offset + 1] << 8) |
            ((ulong)Data[Offset + 2] << 16) | ((ulong)Data[Offset + 3] << 24) |
            ((ulong)Data[Offset + 4] << 32) | ((ulong)Data[Offset + 5] << 40) |
            ((ulong)Data[Offset + 6] << 48) | ((ulong)Data[Offset + 7] << 56);

        public static int CsumSize(int Type) => Type switch
        {
            0 => CsumSizeCrc32,
            1 => CsumSizeXxhash,
            2 => CsumSizeSha256,
            3 => CsumSizeBlake2,
            _ => 0
        };

        public static string TrimAscii(byte[] Data, long Offset, int Length)
        {
            int End = 0;
            while ((End < Length) && (Data[Offset + End] != 0))
                End++;
            return Encoding.UTF8.GetString(Data, (int)Offset, End);
        }
    }
}
