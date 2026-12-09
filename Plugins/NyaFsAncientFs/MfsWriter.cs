using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Builds a Macintosh File System (MFS, 1984) volume: 512-byte sectors, the
    /// MDB in block 2 with the volume allocation block map (VABM, 12 bits per
    /// allocation block) right after it, the flat directory in the following
    /// blocks and allocation blocks chained through the VABM. MFS has a flat
    /// namespace: folders do not exist on disk.
    /// </summary>
    public sealed class MfsWriter : Writer
    {
        private const int BlockSize = 512;
        private const int MdbBlock = 2;
        private const int MdbSize = 64;
        private const int RecordFixedSize = 51;
        private const int MaxNameLength = 255;
        private const int MaxAllocationBlocks = 4094; // 12-bit VABM values
        private const int Signature = 0xD2D7;

        private sealed class Entry
        {
            public string Name;
            public byte[] Content;
            public uint Mode;
            public uint Cnid;
            public int FirstBlock;
            public int Blocks;
        }

        private readonly long VolumeBytes;
        private readonly string VolumeName;

        private byte[] FsData;

        public MfsWriter(long VolumeBytes, string VolumeName = null)
        {
            if (VolumeBytes < 0)
                throw new ArgumentOutOfRangeException(nameof(VolumeBytes));

            this.VolumeBytes = VolumeBytes;
            this.VolumeName = String.IsNullOrEmpty(VolumeName) ? "NYAMFS" : VolumeName;
        }

        public static long ImageSize(LinuxFilesystem Fs)
        {
            if (Fs.FsSize > 0)
                return (Fs.FsSize / BlockSize) * BlockSize;

            long Content = Fs.GetContentSize();
            long Size = Content + Content / 2 + 1024L * 1024;
            if (Size < 1024L * 1024)
                Size = 1024L * 1024;
            return (Size / BlockSize) * BlockSize;
        }

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;

            var Entries = Collect(Fs);
            if (Entries == null)
                return false;

            if ((VolumeBytes < 4 * BlockSize) || ((VolumeBytes % BlockSize) != 0))
                return false;

            return true;
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!TryBuild(Fs))
                throw new InvalidOperationException(
                    "MFS is a flat filesystem: only files with names up to 255 bytes " +
                    "and volumes up to 4094 allocation blocks are supported");
        }

        private bool TryBuild(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;

            var Files = Collect(Fs);
            if (Files == null)
                return false;

            if ((VolumeBytes < 4 * BlockSize) || ((VolumeBytes % BlockSize) != 0))
                return false;

            long Blocks = VolumeBytes / BlockSize;
            int RecordBytes = 0;
            foreach (var Entry in Files)
            {
                int Size = RecordFixedSize + Encoding.UTF8.GetByteCount(Entry.Name);
                if ((Size & 1) != 0)
                    Size++;
                if (Size > BlockSize)
                    return false;
                RecordBytes += Size;
            }

            int DirCount = Math.Max(1, (RecordBytes + BlockSize - 1) / BlockSize);

            int AllocationSize = BlockSize;
            int AllocationCount = 0;
            int VabmSize = 0;
            int DirStart = 0;
            int AllocationStart = 0;

            for (int Attempt = 0; Attempt < 16; Attempt++)
            {
                long Estimate = (VolumeBytes + AllocationSize - 1) / AllocationSize;
                if (Estimate > int.MaxValue)
                    return false;

                int Count = (int)Estimate;
                VabmSize = (Count + 1) / 2 * 3;
                DirStart = (int)((MdbBlock * BlockSize + MdbSize + VabmSize +
                    BlockSize - 1) / BlockSize);
                if (DirStart < 3)
                    DirStart = 3;
                AllocationStart = DirStart + DirCount;

                if ((long)AllocationStart * BlockSize >= VolumeBytes)
                    return false;

                Count = (int)((VolumeBytes - (long)AllocationStart * BlockSize) /
                    AllocationSize);
                if (Count < 1)
                    return false;

                if (Count == AllocationCount)
                    break;

                AllocationCount = Count;

                if (Count > MaxAllocationBlocks)
                {
                    AllocationSize *= 2;
                    AllocationCount = 0;
                }
            }

            if ((AllocationCount < 1) || (AllocationCount > MaxAllocationBlocks))
                return false;

            // A fixed point: the VABM size must match the final count.
            VabmSize = (AllocationCount + 1) / 2 * 3;
            DirStart = (int)((MdbBlock * BlockSize + MdbSize + VabmSize +
                BlockSize - 1) / BlockSize);
            if (DirStart < 3)
                DirStart = 3;
            AllocationStart = DirStart + DirCount;
            if ((long)AllocationStart * BlockSize >= VolumeBytes)
                return false;

            var Image = new byte[(long)Blocks * BlockSize];
            var Vabm = new byte[VabmSize];
            int Next = 0;

            foreach (var Entry in Files)
            {
                int BlocksNeeded = (Entry.Content.Length + AllocationSize - 1) / AllocationSize;
                if (Next + BlocksNeeded > AllocationCount)
                    return false;

                Entry.FirstBlock = (BlocksNeeded == 0) ? 0 : Next + 2;
                Entry.Blocks = BlocksNeeded;

                for (int I = 0; I < BlocksNeeded; I++)
                {
                    int BlockNumber = Next + I + 2;
                    int Value = (I + 1 < BlocksNeeded) ? BlockNumber + 1 : 1;
                    SetVabm(Vabm, Next + I, Value);

                    long Offset = (long)AllocationStart * BlockSize +
                        (long)(Next + I) * AllocationSize;
                    int Length = Math.Min(AllocationSize,
                        Entry.Content.Length - I * AllocationSize);
                    Array.Copy(Entry.Content, I * AllocationSize, Image, Offset, Length);
                }

                Next += BlocksNeeded;
            }

            WriteMdb(Image, Vabm, AllocationCount, AllocationSize, DirStart, DirCount,
                AllocationStart, Files.Count, Next);
            WriteDirectory(Image, DirStart, DirCount, Files);

            FsData = Image;
            return true;
        }

        private List<Entry> Collect(LinuxFilesystem Fs)
        {
            var Result = new List<Entry>();
            uint Cnid = 1;

            foreach (var Item in Fs.Fs.Root.Items)
            {
                if (Item.ItemType != FilesystemItemType.File)
                    return null;

                string Name = Item.ShortFilename;
                if (String.IsNullOrEmpty(Name) ||
                    (Encoding.UTF8.GetByteCount(Name) > MaxNameLength))
                    return null;

                var Content = (Item as NyaFs.Filesystem.Universal.Items.File)?.Content
                    ?? Array.Empty<byte>();
                Result.Add(new Entry
                {
                    Name = Name,
                    Content = Content,
                    Mode = Item.Mode,
                    Cnid = Cnid++
                });
            }

            return Result;
        }

        private void WriteMdb(byte[] Image, byte[] Vabm, int AllocationCount,
            int AllocationSize, int DirStart, int DirCount, int AllocationStart,
            int FileCount, int UsedBlocks)
        {
            long Mdb = MdbBlock * BlockSize;
            PutBe16(Image, Mdb + 0, (ushort)Signature);
            PutBe32(Image, Mdb + 2, 0);
            PutBe32(Image, Mdb + 6, 0);
            PutBe16(Image, Mdb + 10, 0);
            PutBe16(Image, Mdb + 12, (ushort)FileCount);
            PutBe16(Image, Mdb + 14, (ushort)DirStart);
            PutBe16(Image, Mdb + 16, (ushort)DirCount);
            PutBe16(Image, Mdb + 18, (ushort)AllocationCount);
            PutBe32(Image, Mdb + 20, (uint)AllocationSize);
            PutBe32(Image, Mdb + 24, BlockSize);
            PutBe16(Image, Mdb + 28, (ushort)AllocationStart);
            PutBe32(Image, Mdb + 30, (uint)(FileCount + 1));
            PutBe16(Image, Mdb + 34, (ushort)Math.Max(0, AllocationCount - UsedBlocks));

            var Name = Encoding.UTF8.GetBytes(VolumeName);
            int Length = Math.Min(Name.Length, 27);
            Image[Mdb + 36] = (byte)Length;
            Array.Copy(Name, 0, Image, Mdb + 37, Length);

            Array.Copy(Vabm, 0, Image, Mdb + MdbSize, Vabm.Length);
        }

        private static void WriteDirectory(byte[] Image, int DirStart, int DirCount,
            List<Entry> Files)
        {
            int Block = 0;
            int Offset = 0;

            foreach (var Entry in Files)
            {
                var Name = Encoding.UTF8.GetBytes(Entry.Name);
                int RecordSize = RecordFixedSize + Name.Length;
                if ((RecordSize & 1) != 0)
                    RecordSize++;

                if (Offset + RecordSize > BlockSize)
                {
                    Block++;
                    Offset = 0;
                }

                long Start = (long)(DirStart + Block) * BlockSize + Offset;
                Image[Start] = (byte)(0x80 | (((Entry.Mode & 0x80) == 0) ? 0x01 : 0x00));
                PutBe32(Image, Start + 18, Entry.Cnid);
                PutBe16(Image, Start + 22, (ushort)Entry.FirstBlock);
                PutBe32(Image, Start + 24, (uint)Entry.Content.Length);
                Image[Start + 50] = (byte)Name.Length;
                Array.Copy(Name, 0, Image, Start + 51, Name.Length);

                Offset += RecordSize;
                if (Offset >= BlockSize)
                {
                    Block++;
                    Offset = 0;
                }
            }
        }

        private static void SetVabm(byte[] Vabm, int Index, int Value)
        {
            int ByteIndex = Index * 3 / 2;
            if ((Index & 1) == 0)
            {
                Vabm[ByteIndex] = (byte)((Value >> 4) & 0xFF);
                Vabm[ByteIndex + 1] = (byte)((Vabm[ByteIndex + 1] & 0x0F) |
                    ((Value & 0x0F) << 4));
            }
            else
            {
                Vabm[ByteIndex] = (byte)((Vabm[ByteIndex] & 0xF0) |
                    ((Value >> 8) & 0x0F));
                Vabm[ByteIndex + 1] = (byte)(Value & 0xFF);
            }
        }

        private static void PutBe16(byte[] Data, long Offset, ushort Value)
        {
            int O = (int)Offset;
            Data[O] = (byte)(Value >> 8);
            Data[O + 1] = (byte)Value;
        }

        private static void PutBe32(byte[] Data, long Offset, uint Value)
        {
            int O = (int)Offset;
            Data[O] = (byte)(Value >> 24);
            Data[O + 1] = (byte)(Value >> 16);
            Data[O + 2] = (byte)(Value >> 8);
            Data[O + 3] = (byte)Value;
        }
    }
}
