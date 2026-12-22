using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;

namespace NyaFsMcuFs
{
    /// <summary>
    /// NuttX NXFFS builder. Produces a fresh clean NXFFS volume with block
    /// headers, flat root files stored sequentially in a NuttX-compatible
    /// layout (inode header, name, then full data blocks), and correct CRC32
    /// values. Obsolete/deleted records and packing are not emitted.
    /// </summary>
    public sealed class NxffsBuilder : IFilesystemBuilder
    {
        private sealed class Node
        {
            public string Name;
            public byte[] NameBytes;
            public byte[] Content;
            public uint Utc;
        }

        private sealed class Allocator
        {
            public readonly int BlockSize;
            public int Block;
            public int Offset;
            public int UsedBlocks;

            public Allocator(int BlockSize)
            {
                this.BlockSize = BlockSize;
                Block = 0;
                Offset = NxffsImage.BlockHeaderSize;
            }

            public int Reserve(int Size)
            {
                if (Offset + Size > BlockSize)
                {
                    Block++;
                    Offset = NxffsImage.BlockHeaderSize;
                }
                int Abs = Block * BlockSize + Offset;
                Offset += Size;
                if (Block + 1 > UsedBlocks)
                    UsedBlocks = Block + 1;
                return Abs;
            }
        }

        private readonly long TargetSize;
        private readonly int BlockSize;
        private readonly byte ErasedState;
        private readonly List<Node> Files = new List<Node>();
        private string Error;

        public NxffsBuilder(long Size = 0, int BlockSize = 512, byte ErasedState = 0xFF)
        {
            TargetSize = Size;
            this.BlockSize = BlockSize;
            this.ErasedState = ErasedState;
        }

        private void Fail(string Message)
        {
            if (Error == null)
                Error = Message;
        }

        public static bool ValidateBlockSize(int Value) =>
            (Value >= NxffsImage.MinBlockSize) && (Value <= NxffsImage.MaxBlockSize) &&
            ((Value & (Value - 1)) == 0);

        public static bool ValidateErased(int Value) => (Value == 0) || (Value == 255);

        public static bool ValidateName(string Name, out byte[] Bytes, out string Error)
        {
            Bytes = null;
            Error = null;
            if (string.IsNullOrEmpty(Name))
            {
                Error = "empty NXFFS file name";
                return false;
            }
            if ((Name == ".") || (Name == ".."))
            {
                Error = $"invalid NXFFS file name '{Name}'";
                return false;
            }
            if (Name.IndexOf('/') >= 0 || Name.IndexOf('\\') >= 0 || Name.IndexOf('\0') >= 0)
            {
                Error = $"invalid NXFFS file name '{Name}' (NXFFS plugin uses flat names without slash/NUL)";
                return false;
            }
            Bytes = Encoding.UTF8.GetBytes(Name);
            if ((Bytes.Length == 0) || (Bytes.Length > NxffsImage.MaxNameLength))
            {
                Error = $"NXFFS file name '{Name}' is too long (max {NxffsImage.MaxNameLength} bytes)";
                return false;
            }
            return true;
        }

        public void Directory(string Path, uint User, uint Group, uint Mode)
        {
            string P = NxffsImage.Normalize(Path);
            if (P.Length != 0)
                Fail("NXFFS is a flat filesystem and does not support directories");
        }

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode)
        {
            string Name = NxffsImage.Normalize(Path);
            if (Name.IndexOf('/') >= 0)
            {
                Fail("NXFFS plugin is flat and does not support nested directories");
                return;
            }
            if (!ValidateName(Name, out byte[] Bytes, out string NameError))
            {
                Fail(NameError);
                return;
            }
            foreach (var Existing in Files)
                if (Existing.Name == Name)
                {
                    Fail($"duplicate NXFFS file name '{Name}'");
                    return;
                }
            Files.Add(new Node
            {
                Name = Name,
                NameBytes = Bytes,
                Content = Content ?? Array.Empty<byte>(),
                Utc = 0
            });
        }

        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode) =>
            Fail("NXFFS does not support symlinks");
        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("NXFFS does not support block devices");
        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("NXFFS does not support character devices");
        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            Fail("NXFFS does not support fifos");
        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            Fail("NXFFS does not support sockets");

        private static int CompareBytes(byte[] A, byte[] B)
        {
            int Len = Math.Min(A.Length, B.Length);
            for (int I = 0; I < Len; I++)
                if (A[I] != B[I])
                    return A[I] < B[I] ? -1 : 1;
            return A.Length.CompareTo(B.Length);
        }

        private void AllocateFile(byte[] Raw, Allocator A, Node F)
        {
            int HeaderOff = A.Reserve(NxffsImage.InodeHeaderSize);
            int NameOff = A.Reserve(F.NameBytes.Length);
            int DataOff = 0;
            var Blocks = new List<(int Header, int Length)>();
            int Total = F.Content.Length;
            int Done = 0;

            while (Done < Total)
            {
                int Remaining = Total - Done;
                int Hdr = A.Reserve(NxffsImage.DataHeaderSize + Math.Min(NxffsImage.MinData, Remaining));
                int DataStart = Hdr + NxffsImage.DataHeaderSize;
                int InBlock = Hdr % BlockSize;
                int Cap = BlockSize - (InBlock + NxffsImage.DataHeaderSize);
                int Take = Math.Min(Cap, Remaining);
                if (Take <= 0)
                    throw new InvalidOperationException("NXFFS layout failed to allocate data block");
                if (DataOff == 0)
                    DataOff = Hdr;
                Blocks.Add((Hdr, Take));
                if (Raw != null)
                {
                    Buffer.BlockCopy(F.Content, Done, Raw, DataStart, Take);
                    Buffer.BlockCopy(NxffsImage.DataMagic, 0, Raw, Hdr, 4);
                    NxffsImage.WriteU16(Raw, Hdr + 8, (ushort)Take);
                    // Data header CRC: header with crc field zero + payload.
                    NxffsImage.WriteU32(Raw, Hdr + 4, 0);
                    uint Crc = NxffsImage.Crc32Part(Raw, Hdr, NxffsImage.DataHeaderSize, 0);
                    Crc = NxffsImage.Crc32Part(Raw, DataStart, Take, Crc);
                    NxffsImage.WriteU32(Raw, Hdr + 4, Crc);
                }
                A.Offset = (InBlock + NxffsImage.DataHeaderSize + Take);
                Done += Take;
            }

            if (Raw != null)
            {
                Buffer.BlockCopy(F.NameBytes, 0, Raw, NameOff, F.NameBytes.Length);
                Buffer.BlockCopy(NxffsImage.InodeMagic, 0, Raw, HeaderOff, 4);
                Raw[HeaderOff + 4] = ErasedState;
                Raw[HeaderOff + 5] = (byte)F.NameBytes.Length;
                NxffsImage.WriteU32(Raw, HeaderOff + 6, (uint)NameOff);
                NxffsImage.WriteU32(Raw, HeaderOff + 10, (uint)DataOff);
                NxffsImage.WriteU32(Raw, HeaderOff + 14, F.Utc);
                NxffsImage.WriteU32(Raw, HeaderOff + 18, 0);
                NxffsImage.WriteU32(Raw, HeaderOff + 22, (uint)Total);
                uint Crc = NxffsImage.Crc32Part(Raw, HeaderOff, NxffsImage.InodeHeaderSize, 0);
                Crc = NxffsImage.Crc32Part(Raw, NameOff, F.NameBytes.Length, Crc);
                NxffsImage.WriteU32(Raw, HeaderOff + 18, Crc);
                Raw[HeaderOff + 4] = (byte)(ErasedState ^ 0x22);
            }
        }

        public byte[] GetFilesystemImage()
        {
            if (Error != null)
                throw new InvalidOperationException(Error);
            if (!ValidateBlockSize(BlockSize))
                throw new InvalidOperationException(
                    $"NXFFS block size must be a power of two in {NxffsImage.MinBlockSize}..{NxffsImage.MaxBlockSize}");
            if (!ValidateErased(ErasedState))
                throw new InvalidOperationException("NXFFS erased state must be 0 or 255");

            Files.Sort((A, B) => CompareBytes(A.NameBytes, B.NameBytes));
            foreach (var F in Files)
                if (F.Content.Length > int.MaxValue - NxffsImage.DataHeaderSize)
                    throw new InvalidOperationException("NXFFS file is too large");

            // Dry-run layout to determine how many blocks are required.
            var Dry = new Allocator(BlockSize);
            foreach (var F in Files)
                AllocateFile(null, Dry, F);
            int RequiredBlocks = Dry.UsedBlocks;

            int BlockCount;
            if (TargetSize > 0)
            {
                if (TargetSize % BlockSize != 0)
                    throw new InvalidOperationException(
                        $"NXFFS image size must be a multiple of the block size ({BlockSize} bytes)");
                if (TargetSize > NxffsImage.MaxSize)
                    throw new InvalidOperationException(
                        $"NXFFS image size must be at most {NxffsImage.MaxSize} bytes");
                long Requested = TargetSize / BlockSize;
                if (Requested > int.MaxValue)
                    throw new InvalidOperationException("NXFFS image has too many blocks");
                if (Requested < RequiredBlocks)
                    throw new InvalidOperationException(
                        $"filesystem contents do not fit in the NXFFS image ({TargetSize} bytes)");
                BlockCount = (int)Requested;
            }
            else
            {
                long Auto = Math.Max(4, RequiredBlocks + 1);
                if (Auto * BlockSize > NxffsImage.MaxSize)
                    throw new InvalidOperationException(
                        $"NXFFS image would exceed {NxffsImage.MaxSize} bytes");
                BlockCount = (int)Auto;
            }

            byte[] Raw = new byte[BlockCount * BlockSize];
            for (int I = 0; I < Raw.Length; I++)
                Raw[I] = ErasedState;
            for (int B = 0; B < BlockCount; B++)
            {
                int Off = B * BlockSize;
                Buffer.BlockCopy(NxffsImage.BlockMagic, 0, Raw, Off, 4);
                Raw[Off + 4] = (byte)(ErasedState ^ 0x44);
            }

            var Alloc = new Allocator(BlockSize);
            foreach (var F in Files)
                AllocateFile(Raw, Alloc, F);

            return Raw;
        }
    }
}
