using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using NyaFs.Filesystem.Ext2;
using NyaFs.Filesystem.Universal;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using Xunit;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;

namespace NyaFsTests
{
    /// <summary>
    /// ext4 inline data (INCOMPAT_INLINE_DATA, EXT4_INLINE_DATA_FL):
    ///
    ///  * the first 60 bytes of the payload live in i_block (EXT4_MIN_INLINE_DATA_SIZE);
    ///  * the remainder lives in the value of the `system.data` inode-body xattr (index 7);
    ///  * i_inline_size = 60 + e_value_size, i_size equals it for directories and is the real
    ///    file length for files, i_blocks stays 0 and the extent flag is clear;
    ///  * an inline directory stores the `..` inode number in the first 4 bytes of i_block and
    ///    its dirents from offset 4; the dirents never cross the 60-byte boundary, the tail (if
    ///    any) goes to the xattr value as a second independent area;
    ///  * inline areas carry no ext4_dir_entry_tail - the inode checksum protects them.
    ///
    /// Layout facts are verified against an independent crc32c implementation and, when WSL with
    /// e2fsprogs is available, against mke2fs / e2fsck -fn / dumpe2fs / debugfs / a real mount.
    /// </summary>
    public class Ext4InlineDataTests
    {
        const uint IncompatInlineData = 0x8000;
        const uint InlineDataFlag = 0x10000000;
        const uint ExtentsFlag = 0x80000;

        // ---- crc32c (Castagnoli, reflected, raw update: no final xor) ----

        private static readonly uint[] CrcTable = BuildCrcTable();

        private static uint[] BuildCrcTable()
        {
            var Table = new uint[256];
            for (uint I = 0; I < 256; I++)
            {
                uint C = I;
                for (int B = 0; B < 8; B++)
                    C = ((C & 1) != 0) ? ((C >> 1) ^ 0x82F63B78) : (C >> 1);
                Table[I] = C;
            }
            return Table;
        }

        private static uint Crc(uint Value, byte[] Data, int Offset, int Length)
        {
            for (int I = 0; I < Length; I++)
                Value = (Value >> 8) ^ CrcTable[(Value ^ Data[Offset + I]) & 0xFF];
            return Value;
        }

        private static uint CrcLe32(uint Value, uint V) =>
            Crc(Value, new[] { (byte)V, (byte)(V >> 8), (byte)(V >> 16), (byte)(V >> 24) }, 0, 4);

        private static uint U16(byte[] D, long O) => (uint)(D[O] | (D[O + 1] << 8));
        private static uint U32(byte[] D, long O) => (uint)(D[O] | (D[O + 1] << 8) | (D[O + 2] << 16) | (D[O + 3] << 24));

        // ---- on-disk layout accessor ----

        private sealed class Layout
        {
            public readonly byte[] Image;
            public readonly int BlockSize;
            public readonly int InodeSize;
            public readonly int DescSize;
            public readonly uint InodesPerGroup;
            public readonly uint BlocksPerGroup;
            public readonly uint FirstDataBlock;
            public readonly uint BlocksCount;
            public readonly uint InodesCount;
            public readonly uint Incompat;
            public readonly uint RoCompat;
            public readonly uint Seed;
            public readonly long GdtOffset;

            public Layout(byte[] Image)
            {
                this.Image = Image;
                Assert.Equal(0xEF53u, U16(Image, 0x438));

                BlockSize = 1024 << (int)U32(Image, 0x418);
                InodeSize = (int)U16(Image, 0x458);
                DescSize = (int)U16(Image, 0x4FE);
                InodesPerGroup = U32(Image, 0x428);
                BlocksPerGroup = U32(Image, 0x420);
                FirstDataBlock = U32(Image, 0x414);
                BlocksCount = U32(Image, 0x404);
                InodesCount = U32(Image, 0x400);
                Incompat = U32(Image, 0x460);
                RoCompat = U32(Image, 0x464);
                Seed = U32(Image, 0x670);
                GdtOffset = (long)(FirstDataBlock + 1) * BlockSize;
            }

            public uint GroupCount => (BlocksCount + BlocksPerGroup - 1) / BlocksPerGroup;

            public long GroupOffset(uint Group) => GdtOffset + (long)Group * DescSize;

            public ulong BlockBitmap(uint Group) => U32(Image, GroupOffset(Group) + 0) | ((ulong)U32(Image, GroupOffset(Group) + 0x20) << 32);
            public ulong INodeBitmap(uint Group) => U32(Image, GroupOffset(Group) + 4) | ((ulong)U32(Image, GroupOffset(Group) + 0x24) << 32);
            public ulong INodeTable(uint Group) => U32(Image, GroupOffset(Group) + 8) | ((ulong)U32(Image, GroupOffset(Group) + 0x28) << 32);

            public byte[] Block(ulong Block) => Image.Skip(checked((int)(Block * (ulong)BlockSize))).Take(BlockSize).ToArray();

            public byte[] INode(uint Id)
            {
                var Group = (Id - 1) / InodesPerGroup;
                var Index = (Id - 1) % InodesPerGroup;
                var Offset = checked((int)(INodeTable(Group) * (ulong)BlockSize + Index * (ulong)InodeSize));
                return Image.Skip(Offset).Take(InodeSize).ToArray();
            }

            public IEnumerable<uint> UsedINodes()
            {
                for (uint G = 0; G < GroupCount; G++)
                {
                    var Map = Block(INodeBitmap(G));
                    for (uint I = 0; I < InodesPerGroup; I++)
                        if ((Map[I / 8] & (1 << (int)(I % 8))) != 0)
                            yield return G * InodesPerGroup + I + 1;
                }
            }

            /// <summary>Inode-body `system.data` xattr: value offset relative to the first entry, value size.</summary>
            public (int First, int ValueOffset, uint ValueSize)? InlineXattr(byte[] Inode)
            {
                int Extra = (int)U16(Inode, 0x80);
                int Header = 0x80 + Extra;
                if (U32(Inode, Header) != 0xEA020000u)
                    return null;

                int First = Header + 4;
                int Off = First;
                while (Off + 16 <= Inode.Length)
                {
                    int NameLen = Inode[Off];
                    if (NameLen == 0)
                        break;

                    int Index = Inode[Off + 1];
                    if ((Index == 7) && (NameLen == 4) && (Inode[Off + 16] == (byte)'d') &&
                        (Inode[Off + 17] == (byte)'a') && (Inode[Off + 18] == (byte)'t') && (Inode[Off + 19] == (byte)'a'))
                        return (First, (int)U16(Inode, Off + 2), U32(Inode, Off + 8));

                    Off += 16 + ((NameLen + 3) & ~3);
                }

                return null;
            }

            /// <summary>Reassemble the inline payload: i_block followed by the system.data value.</summary>
            public byte[] InlinePayload(byte[] Inode)
            {
                var Xattr = InlineXattr(Inode);
                int ValueSize = (Xattr.HasValue) ? (int)Xattr.Value.ValueSize : 0;

                var Res = new byte[60 + ValueSize];
                Array.Copy(Inode, 0x28, Res, 0, 60);
                if (ValueSize > 0)
                    Array.Copy(Inode, Xattr.Value.First + Xattr.Value.ValueOffset, Res, 60, ValueSize);

                return Res;
            }
        }

        // ---- helpers ----

        private static byte[] Bytes(string Text) => Encoding.ASCII.GetBytes(Text);

        private static byte[] Pattern(int Seed, int Length)
        {
            var Data = new byte[Length];
            new Random(Seed).NextBytes(Data);
            return Data;
        }

        private static LinuxFilesystem Tree(long Size)
        {
            var Fs = new LinuxFilesystem { FsSize = Size };
            Fs.Fs.Root.Mode = 0x1ED;
            return Fs;
        }

        private static byte[] Build(IFilesystemBuilder Builder, LinuxFilesystem Fs)
        {
            BaseFsWriter.Populate(Builder, Fs);
            return Builder.GetFilesystemImage();
        }

        private static NyaFs.Processor.ImageProcessor Processor()
        {
            var Proc = new NyaFs.Processor.ImageProcessor(
                new NyaFs.Processor.Scripting.ScriptParser(new NyaFs.Processor.Scripting.ScriptBaseAll()), new string[0]);
            return Proc;
        }

        private static void Run(NyaFs.Processor.ImageProcessor Proc, params string[] Lines) =>
            Proc.Process(new NyaFs.Processor.Scripting.ScriptParser(
                new NyaFs.Processor.Scripting.ScriptBaseAll()).ParseScript("t", Lines));

        /// <summary>Every in-use inode carries a valid metadata_csum checksum (covers inline data).</summary>
        private static void VerifyINodeChecksums(byte[] Image)
        {
            var L = new Layout(Image);

            foreach (var Id in L.UsedINodes())
            {
                var Raw = L.INode(Id);
                var Generation = U32(Raw, 0x64);
                int Extra = (int)U16(Raw, 0x80);

                Raw[0x7C] = Raw[0x7D] = 0;
                Raw[0x82] = Raw[0x83] = 0;

                var CrcValue = Crc(CrcLe32(CrcLe32(L.Seed, Id), Generation), Raw, 0, Raw.Length);
                Assert.Equal(CrcValue & 0xFFFF, U16(L.INode(Id), 0x7C));
                if (Extra >= 4)
                    Assert.Equal(CrcValue >> 16, U16(L.INode(Id), 0x82));
            }

            var Super = Image.Skip(0x400).Take(0x400).ToArray();
            Assert.Equal(U32(Super, 0x3FC), Crc(0xFFFFFFFF, Super, 0, 0x3FC));
        }

        private static uint INodeOf(byte[] Image, string Path)
        {
            var Reader = new Ext4FsReader(Image);
            var Parent = Path.Substring(0, Path.LastIndexOf('/'));
            if (Parent.Length == 0) Parent = "/";

            var Name = Path.Substring(Path.LastIndexOf('/') + 1);
            var Entry = Reader.ReadDir(Parent).FirstOrDefault(E => E.ShortName == Name);
            Assert.NotNull(Entry);
            Assert.True(Entry.InodeId.HasValue);
            return (uint)Entry.InodeId.Value;
        }

        // ---- tests ----

        [Fact]
        public void Ext4_InlineData_Disabled_KeepsClassicLayout()
        {
            var Fs = Tree(8L << 20);
            Fs.Fs.Root.Items.Add(new FFile("small.txt", 0, 0, 0x1A4, Bytes("0123456789")));

            var Inline = new FDir("dir", 0, 0, 0x1ED);
            Inline.Items.Add(new FFile("dir/f.txt", 0, 0, 0x1A4, Bytes("x")));
            Fs.Fs.Root.Items.Add(Inline);

            foreach (var Image in new[]
            {
                Build(new Ext4FsBuilder(8u << 20), Fs),
                Build(new Ext4FsBuilder(8u << 20, InlineData: false), Fs)
            })
            {
                var L = new Layout(Image);

                Assert.Equal(0u, L.Incompat & IncompatInlineData);
                Assert.True((L.Incompat & 0x0040) != 0, "extents");

                foreach (var Id in L.UsedINodes())
                    Assert.False((U32(L.INode(Id), 0x20) & InlineDataFlag) != 0, $"inode {Id} must not be inline");

                // The 10-byte file is a regular extent file with one data block.
                var SmallInode = L.INode(INodeOf(Image, "/small.txt"));
                Assert.True((U32(SmallInode, 0x20) & ExtentsFlag) != 0);
                Assert.Equal(0xF30Au, U16(SmallInode, 0x28));       // extent tree magic in i_block
                Assert.Equal(2u, U32(SmallInode, 0x1C));            // i_blocks: one 1 KiB block
                Assert.Equal(10u, U32(SmallInode, 0x04));

                // The directory is block based: full block size, extent tree in i_block.
                var DirInode = L.INode(INodeOf(Image, "/dir"));
                Assert.Equal((uint)L.BlockSize, U32(DirInode, 0x04));
                Assert.Equal(0xF30Au, U16(DirInode, 0x28));

                VerifyINodeChecksums(Image);

                var Reader = new Ext4FsReader(Image);
                Assert.Equal(Bytes("0123456789"), Reader.Read("/small.txt"));
                Assert.Equal(Bytes("x"), Reader.Read("/dir/f.txt"));
            }
        }

        [Fact]
        public void Ext4_InlineData_Files_RoundTrip()
        {
            var Fs = Tree(8L << 20);

            var Sizes = new[] { 0, 1, 60, 61, 100, 127, 128 };
            foreach (var Size in Sizes)
            {
                var Content = Enumerable.Range(0, Size).Select(I => (byte)('A' + (I % 26))).ToArray();
                Fs.Fs.Root.Items.Add(new FFile($"f{Size:D3}.bin", 0, 0, 0x1A4, Content));
            }

            var Large129 = Pattern(3, 129);
            var Large4096 = Pattern(4, 4096);
            Fs.Fs.Root.Items.Add(new FFile("f129.bin", 0, 0, 0x1A4, Large129));
            Fs.Fs.Root.Items.Add(new FFile("f4096.bin", 0, 0, 0x1A4, Large4096));

            var Image = Build(new Ext4FsBuilder(8u << 20, InlineData: true), Fs);
            var L = new Layout(Image);

            Assert.True((L.Incompat & IncompatInlineData) != 0, "INCOMPAT_INLINE_DATA");
            Assert.Equal(256, L.InodeSize);
            VerifyINodeChecksums(Image);

            foreach (var Size in Sizes)
            {
                var Expected = Enumerable.Range(0, Size).Select(I => (byte)('A' + (I % 26))).ToArray();
                var Inode = L.INode(INodeOf(Image, $"/f{Size:D3}.bin"));

                var Flags = U32(Inode, 0x20);
                Assert.True((Flags & InlineDataFlag) != 0, $"f{Size} must be inline");
                Assert.True((Flags & ExtentsFlag) == 0, $"f{Size} must not carry the extent flag");
                Assert.Equal(0u, U32(Inode, 0x1C));                  // i_blocks
                Assert.Equal((uint)Size, U32(Inode, 0x04));          // i_size
                Assert.Equal(0u, U32(Inode, 0x6C));                  // i_size_high

                // Inline area: i_block + the system.data value.
                var Xattr = L.InlineXattr(Inode);
                Assert.True(Xattr.HasValue, $"f{Size} must carry system.data");

                uint ValueSize = (uint)Math.Max(0, Size - 60);
                Assert.Equal(ValueSize, Xattr.Value.ValueSize);

                if (ValueSize > 0)
                {
                    int Position = (L.InodeSize - (int)ValueSize) & ~3;
                    Assert.Equal(Position - Xattr.Value.First, Xattr.Value.ValueOffset);
                }
                else
                    Assert.Equal(0, Xattr.Value.ValueOffset);

                var Payload = L.InlinePayload(Inode);
                Assert.Equal(Expected, Payload.Take(Size).ToArray());
                Assert.Equal(new byte[60 - Math.Min(Size, 60)], Payload.Skip(Size).Take(60 - Math.Min(Size, 60)).ToArray());

                Assert.Equal(Expected, new Ext4FsReader(Image).Read($"/f{Size:D3}.bin"));
            }

            // 129 bytes no longer fit (the inline capacity is 128).
            foreach (var Name in new[] { "f129.bin", "f4096.bin" })
            {
                var Inode = L.INode(INodeOf(Image, "/" + Name));
                Assert.True((U32(Inode, 0x20) & InlineDataFlag) == 0);
                Assert.True((U32(Inode, 0x20) & ExtentsFlag) != 0);
                Assert.True(U32(Inode, 0x1C) > 0);
                Assert.False(L.InlineXattr(Inode).HasValue);
            }

            var Reader = new Ext4FsReader(Image);
            Assert.Equal(Large129, Reader.Read("/f129.bin"));
            Assert.Equal(Large4096, Reader.Read("/f4096.bin"));
            Assert.Equal(9, Reader.ReadDir("/").Length);

            if (!OracleAvailable())
                return;

            var Result = RunWsl(OracleScript("files", "/f061.bin"), Image);
            Assert.Contains("E2FSCK_EXIT=0", Result);
            Assert.Contains("inline_data", Result);
            Assert.Contains("Flags: 0x10000000", Result);
            Assert.Contains("Size of inline data: 61", Result);
            Assert.Contains("MOUNT_OK", Result);
            Assert.Contains(Sha256Hex(Enumerable.Range(0, 61).Select(I => (byte)('A' + (I % 26))).ToArray()) + "  ./f061.bin", Result);
            Assert.Contains(Sha256Hex(Large4096) + "  ./f4096.bin", Result);
        }

        [Fact]
        public void Ext4_InlineData_Directories_RoundTrip()
        {
            var Fs = Tree(8L << 20);

            // empty, one short name, area-A only (4 x 12 bytes), spill into the xattr (5), 9 entries,
            // and a directory that does not fit inline at all (20 entries).
            Fs.Fs.Root.Items.Add(new FDir("d_empty", 0, 0, 0x1ED));

            var One = new FDir("d_one", 0, 0, 0x1ED);
            One.Items.Add(new FFile("d_one/a", 0, 0, 0x1A4, Bytes("x")));
            Fs.Fs.Root.Items.Add(One);

            foreach (var (Name, Count) in new[] { ("d_four", 4), ("d_five", 5), ("d_nine", 9), ("d_twenty", 20) })
            {
                var Dir = new FDir(Name, 0, 0, 0x1ED);
                for (int I = 0; I < Count; I++)
                    Dir.Items.Add(new FFile($"{Name}/e{I:D2}", 0, 0, 0x1A4, Bytes("x")));
                Fs.Fs.Root.Items.Add(Dir);
            }

            var Image = Build(new Ext4FsBuilder(8u << 20, InlineData: true), Fs);
            var L = new Layout(Image);

            Assert.True((L.Incompat & IncompatInlineData) != 0);
            VerifyINodeChecksums(Image);

            var Expected = new Dictionary<string, (uint Size, int Entries)>
            {
                ["/d_empty"] = (60, 0),
                ["/d_one"] = (60, 1),
                ["/d_four"] = (60, 4),
                ["/d_five"] = (128, 5),
                ["/d_nine"] = (128, 9),
            };

            var Reader = new Ext4FsReader(Image);

            foreach (var KV in Expected)
            {
                var Inode = L.INode(INodeOf(Image, KV.Key));
                var Flags = U32(Inode, 0x20);

                Assert.True((Flags & InlineDataFlag) != 0, $"{KV.Key} must be inline");
                Assert.True((Flags & ExtentsFlag) == 0);
                Assert.Equal(0u, U32(Inode, 0x1C));                        // i_blocks
                Assert.Equal(KV.Value.Size, U32(Inode, 0x04));             // i_size == inline size

                var Payload = L.InlinePayload(Inode);
                Assert.Equal((int)KV.Value.Size, Payload.Length);

                // i_block starts with the parent inode number (the `..` target).
                Assert.Equal(2u, U32(Payload, 0));

                // Two independent areas, each covered by one final dirent; no dirent tail.
                AssertInlineArea(Payload, 4, 60);
                if (KV.Value.Size > 60)
                    AssertInlineArea(Payload, 60, (int)KV.Value.Size);

                var Entries = Reader.ReadDir(KV.Key);
                Assert.Equal(KV.Value.Entries, Entries.Length);
                Assert.DoesNotContain(Entries, E => (E.ShortName == ".") || (E.ShortName == ".."));
                foreach (var E in Entries)
                    Assert.Equal(Bytes("x"), Reader.Read($"{KV.Key}/{E.ShortName}"));

                Assert.Equal(2u, U16(Inode, 0x1A)); // links: "." + ".." only
            }

            // The empty inline directory is a single free dirent in i_block.
            var EmptyInode = L.INode(INodeOf(Image, "/d_empty"));
            var EmptyPayload = L.InlinePayload(EmptyInode);
            Assert.Equal(0u, U32(EmptyPayload, 4));
            Assert.Equal(56u, U16(EmptyPayload, 8));

            // 20 entries: block directory with a metadata_csum dirent tail.
            var BigInode = L.INode(INodeOf(Image, "/d_twenty"));
            Assert.True((U32(BigInode, 0x20) & InlineDataFlag) == 0);
            Assert.True((U32(BigInode, 0x20) & ExtentsFlag) != 0);
            Assert.Equal((uint)L.BlockSize, U32(BigInode, 0x04));
            Assert.Equal(20, Reader.ReadDir("/d_twenty").Length);

            if (!OracleAvailable())
                return;

            var Result = RunWsl(OracleScript("dirs", "/d_five", "/d_five"), Image);
            Assert.Contains("E2FSCK_EXIT=0", Result);
            Assert.Contains("Size of inline data: 128", Result);
            Assert.Contains("MOUNT_OK", Result);
            Assert.Contains("e04", Result);
            Assert.Contains("MOUNT_RW_OK", Result);
            Assert.Contains("INLINE_RW_OK", Result);
            Assert.Contains("E2FSCK2_EXIT=0", Result);
        }

        /// <summary>
        /// Each inline area must be exactly covered by its dirents and the last record must
        /// reach the end of the area (ext4 keeps two independent areas).
        /// </summary>
        private static void AssertInlineArea(byte[] Payload, int Start, int End)
        {
            int Offset = Start;

            while (Offset + 8 <= End)
            {
                var Inode = U32(Payload, Offset);
                var RecLen = U16(Payload, Offset + 4);

                Assert.True(RecLen >= 8, "rec_len");
                Assert.Equal(0, (int)RecLen % 4);
                Assert.True(Offset + RecLen <= End, "rec_len must stay inside the area");

                if (Inode == 0)
                {
                    // Free space: must cover the rest of the area.
                    Assert.Equal(End - Offset, (int)RecLen);
                    return;
                }

                Offset += (int)RecLen;
            }

            Assert.Equal(End, Offset);
        }

        [Fact]
        public void Ext4_InlineData_Xattr_Hardlink_Timestamps()
        {
            var Content = Bytes("inline payload with a user xattr");
            var When = new DateTime(2021, 2, 3, 4, 5, 6, DateTimeKind.Utc);

            var B = new Ext4FsBuilder(8u << 20, InlineData: true);
            B.Directory("/", 0, 0, 0x1ED);
            B.File("/inline.txt", Content, 7, 8, 0x1A4);
            B.Xattr("/inline.txt", "user.tag", Bytes("inline"));
            B.HardLink("/hard.txt", "/inline.txt", 7, 8, 0x1A4);
            B.File("/other.txt", Bytes("plain"), 0, 0, 0x1A4);
            B.SymLink("/link", "inline.txt", 0, 0, 0x1FF);
            B.SetItemTimes("/inline.txt", When, When);

            var Image = B.GetFilesystemImage();
            var L = new Layout(Image);

            Assert.True((L.Incompat & IncompatInlineData) != 0);
            VerifyINodeChecksums(Image);

            var Id = INodeOf(Image, "/inline.txt");
            Assert.Equal(Id, INodeOf(Image, "/hard.txt"));

            var Inode = L.INode(Id);
            Assert.True((U32(Inode, 0x20) & InlineDataFlag) != 0);
            Assert.Equal(2u, U16(Inode, 0x1A));           // i_links_count
            Assert.Equal((uint)Content.Length, U32(Inode, 0x04));

            // The user xattr does not fit next to the inline data, so it lives in an external
            // block, and that block is counted in i_blocks (the kernel does the same).
            Assert.NotEqual(0u, U32(Inode, 0x68));       // i_file_acl_lo
            Assert.Equal((uint)(L.BlockSize / 512), U32(Inode, 0x1C));

            var XattrBlock = L.Block(U32(Inode, 0x68));
            Assert.Equal(0xEA020000u, U32(XattrBlock, 0));

            var Reader = new Ext4FsReader(Image);
            Assert.Equal(Content, Reader.Read("/inline.txt"));
            Assert.Equal(Content, Reader.Read("/hard.txt"));

            var Entry = Reader.ReadDir("/").First(E => E.ShortName == "inline.txt");
            Assert.True(Entry.Xattrs.ContainsKey("user.tag"));
            Assert.Equal(Bytes("inline"), Entry.Xattrs["user.tag"]);
            Assert.False(Entry.Xattrs.ContainsKey("system.data"), "system.data is inline data, not a user xattr");

            Assert.Equal(1612325106u, U32(Inode, 0x10));                 // i_mtime (2021-02-03 04:05:06 UTC)
            var Modified = (Entry.Modified.Kind == DateTimeKind.Unspecified)
                ? DateTime.SpecifyKind(Entry.Modified, DateTimeKind.Utc)
                : Entry.Modified.ToUniversalTime();
            Assert.Equal(When, Modified);

            Assert.Equal("inline.txt", Reader.ReadLink("/link"));
            Assert.Equal(Bytes("plain"), Reader.Read("/other.txt"));

            if (!OracleAvailable())
                return;

            var Result = RunWsl(OracleScript("xattr", "/inline.txt"), Image);
            Assert.Contains("E2FSCK_EXIT=0", Result);
            Assert.Contains("MOUNT_OK", Result);
            Assert.Contains(Sha256Hex(Content) + "  ./inline.txt", Result);
            Assert.Contains(Sha256Hex(Content) + "  ./hard.txt", Result);
        }

        [Fact]
        public void Ext4_InlineData_Read_RealKernelImage()
        {
            // Fixtures/ext4/ext4-inline.img.gz was produced by the kernel and e2fsprogs:
            //   truncate -s 32M img && mke2fs -q -t ext4 -b 1024 -O inline_data,metadata_csum,64bit
            //     -N 96 -F img 32768
            //   mount -o loop img mnt ; ... files/dirs/symlink/device/fifo/xattrs ; umount
            //   e2fsck -fn img (clean), dumpe2fs -h (inline_data)
            // Payloads: hello.txt 18 bytes, empty.txt 0, f60/f61/f100/f128 inline, f129/f4000
            // extents, sub/ (one name), d5/ (5 names), d9/ (9 names), big/ (20 names).
            var Image = ReadGzipFixture("ext4", "ext4-inline.img.gz");
            if (Image == null)
                return;

            var L = new Layout(Image);
            Assert.True((L.Incompat & IncompatInlineData) != 0, "the fixture must use inline_data");

            var Reader = new Ext4FsReader(Image);

            Assert.Equal(Bytes("hello inline ext4\n"), Reader.Read("/hello.txt"));
            Assert.Equal(new byte[0], Reader.Read("/empty.txt"));
            Assert.Equal(Enumerable.Repeat((byte)'A', 60).ToArray(), Reader.Read("/f60.bin"));
            Assert.Equal(Enumerable.Repeat((byte)'B', 61).ToArray(), Reader.Read("/f61.bin"));
            Assert.Equal(Enumerable.Repeat((byte)'C', 100).ToArray(), Reader.Read("/f100.bin"));
            Assert.Equal(Enumerable.Repeat((byte)'D', 128).ToArray(), Reader.Read("/f128.bin"));
            Assert.Equal(Enumerable.Repeat((byte)'E', 129).ToArray(), Reader.Read("/f129.bin"));
            Assert.Equal(Enumerable.Repeat((byte)'F', 4000).ToArray(), Reader.Read("/f4000.bin"));

            // Inline directories: i_block carries `..`, the names are stored as dirents.
            Assert.Equal("note.txt", Reader.ReadDir("/sub").Single().ShortName);
            Assert.Equal(Bytes("x"), Reader.Read("/sub/note.txt"));

            Assert.Equal(5, Reader.ReadDir("/d5").Length);
            Assert.Equal(Enumerable.Range(1, 5).Select(I => "a" + I).OrderBy(N => N),
                Reader.ReadDir("/d5").Select(E => E.ShortName).OrderBy(N => N));

            Assert.Equal(9, Reader.ReadDir("/d9").Length);
            Assert.Equal(20, Reader.ReadDir("/big").Length);
            Assert.Equal(Bytes("x"), Reader.Read("/big/e19"));

            Assert.Equal("hello.txt", Reader.ReadLink("/link"));
            var Device = Reader.ReadDevice("/null");
            Assert.NotNull(Device);
            Assert.Equal(1u, Device.Major);
            Assert.Equal(3u, Device.Minor);
            Assert.Equal(Bytes("x"), Reader.Read("/big/e19"));

            // Inline files carry their xattrs; system.data must stay hidden.
            var Hello = Reader.ReadDir("/").First(E => E.ShortName == "hello.txt");
            Assert.Equal(Bytes("inline"), Hello.Xattrs["user.tag"]);
            Assert.False(Hello.Xattrs.ContainsKey("system.data"));

            var Root = ((NyaFs.Filesystem.Universal.IRootXattrs)Reader).GetRootXattrs();
            Assert.Equal(Bytes("root"), Root["user.root"]);

            // f61.bin was touched to 2021-02-03 04:05:06 UTC.
            var F61 = L.INode(INodeOf(Image, "/f61.bin"));
            Assert.Equal(1612325106u, U32(F61, 0x10));

            // The inline areas themselves follow the kernel layout.
            var F128 = L.INode(INodeOf(Image, "/f128.bin"));
            Assert.Equal(InlineDataFlag, U32(F128, 0x20) & InlineDataFlag);
            Assert.Equal(0u, U32(F128, 0x1C));
            Assert.Equal(68u, L.InlineXattr(F128).Value.ValueSize);

            var D5 = L.INode(INodeOf(Image, "/d5"));
            Assert.Equal(128u, U32(D5, 0x04));
            Assert.Equal(2u, U32(L.InlinePayload(D5), 0));
            AssertInlineArea(L.InlinePayload(D5), 4, 60);
            AssertInlineArea(L.InlinePayload(D5), 60, 128);

            // ... and our own reader agrees with a full import/export round-trip.
            var Loaded = new LinuxFilesystem();
            new NyaFs.ImageFormat.Elements.Fs.Reader.BaseFsReader(
                NyaFs.ImageFormat.Types.FsType.Ext4, new Ext4FsReader(Image)).ReadToFs(Loaded);

            var Stored = Build(new Ext4FsBuilder(16u << 20, InlineData: true), Loaded);
            VerifyINodeChecksums(Stored);
            Assert.True((new Layout(Stored).Incompat & IncompatInlineData) != 0);

            var ReReader = new Ext4FsReader(Stored);
            Assert.Equal(Bytes("hello inline ext4\n"), ReReader.Read("/hello.txt"));
            Assert.Equal(Enumerable.Repeat((byte)'D', 128).ToArray(), ReReader.Read("/f128.bin"));
            Assert.Equal(Enumerable.Repeat((byte)'E', 129).ToArray(), ReReader.Read("/f129.bin"));
            Assert.Equal(5, ReReader.ReadDir("/d5").Length);
            Assert.Equal(9, ReReader.ReadDir("/d9").Length);
            Assert.Equal("hello.txt", ReReader.ReadLink("/link"));

            if (!OracleAvailable())
                return;

            // The rebuilt image must be a valid filesystem for e2fsprogs and the kernel.
            var Result = RunWsl(OracleScript("rebuild", "/f128.bin"), Stored);
            Assert.Contains("E2FSCK_EXIT=0", Result);
            Assert.Contains("MOUNT_OK", Result);
            Assert.Contains("inline_data", Result);
            Assert.Contains(Sha256Hex(Enumerable.Repeat((byte)'D', 128).ToArray()) + "  ./f128.bin", Result);
            Assert.Contains(Sha256Hex(Enumerable.Repeat((byte)'E', 129).ToArray()) + "  ./f129.bin", Result);
        }

        [Fact]
        public void Ext4_InlineData_Utf8_And_Long_Names()
        {
            var Fs = Tree(8L << 20);

            const string Cyrillic = "\u0434\u0438\u0440";
            var Dir = new FDir(Cyrillic, 0, 0, 0x1ED);
            Dir.Items.Add(new FFile($"{Cyrillic}/\u0444\u0430\u0439\u043b.txt", 0, 0, 0x1A4, Bytes("utf8")));
            Fs.Fs.Root.Items.Add(Dir);

            // A 60-byte name needs 68 bytes of dirent space: it does not fit into the 56 bytes of
            // i_block and is placed into the xattr area only.
            var Long = new FDir("long", 0, 0, 0x1ED);
            Long.Items.Add(new FFile("long/" + new string('n', 60), 0, 0, 0x1A4, Bytes("long")));
            Fs.Fs.Root.Items.Add(Long);

            // A long name followed by a short one: ext4 spills only the entry that does not fit
            // (the short name still goes into i_block, the long one into the xattr area).
            var Mixed = new FDir("mixed", 0, 0, 0x1ED);
            Mixed.Items.Add(new FFile("mixed/" + new string('m', 60), 0, 0, 0x1A4, Bytes("big")));
            Mixed.Items.Add(new FFile("mixed/s", 0, 0, 0x1A4, Bytes("small")));
            Fs.Fs.Root.Items.Add(Mixed);

            // A name longer than the 68 bytes of the xattr area keeps the directory block based.
            var VeryLong = new FDir("verylong", 0, 0, 0x1ED);
            VeryLong.Items.Add(new FFile("verylong/" + new string('v', 100), 0, 0, 0x1A4, Bytes("very long")));
            Fs.Fs.Root.Items.Add(VeryLong);

            var Image = Build(new Ext4FsBuilder(8u << 20, InlineData: true), Fs);
            var L = new Layout(Image);

            var Reader = new Ext4FsReader(Image);
            Assert.Equal(Bytes("utf8"), Reader.Read($"/{Cyrillic}/\u0444\u0430\u0439\u043b.txt"));
            Assert.Equal(Bytes("long"), Reader.Read("/long/" + new string('n', 60)));

            var LongDir = L.INode(INodeOf(Image, "/long"));
            Assert.True((U32(LongDir, 0x20) & InlineDataFlag) != 0);
            Assert.Equal(128u, U32(LongDir, 0x04));

            var Payload = L.InlinePayload(LongDir);
            Assert.Equal(0u, U32(Payload, 4));   // area A is a single free dirent
            Assert.Equal(56u, U16(Payload, 8));
            Assert.Equal(68u, U16(Payload, 64)); // the dirent lives in the xattr area only

            var MixedDir = L.INode(INodeOf(Image, "/mixed"));
            Assert.True((U32(MixedDir, 0x20) & InlineDataFlag) != 0);
            Assert.Equal(128u, U32(MixedDir, 0x04));

            var MixedPayload = L.InlinePayload(MixedDir);
            Assert.NotEqual(0u, U32(MixedPayload, 4));      // short name in i_block
            Assert.Equal(56u, U16(MixedPayload, 8));        // ... covering the area
            Assert.Equal((byte)'s', MixedPayload[12]);      // name of the i_block dirent
            Assert.Equal(68u, U16(MixedPayload, 64));       // long name in the xattr area
            Assert.Equal(Bytes("small"), Reader.Read("/mixed/s"));
            Assert.Equal(Bytes("big"), Reader.Read("/mixed/" + new string('m', 60)));
            Assert.Equal(2, Reader.ReadDir("/mixed").Length);

            var VeryLongDir = L.INode(INodeOf(Image, "/verylong"));
            Assert.True((U32(VeryLongDir, 0x20) & InlineDataFlag) == 0);
            Assert.True((U32(VeryLongDir, 0x20) & ExtentsFlag) != 0);
            Assert.Equal((uint)L.BlockSize, U32(VeryLongDir, 0x04));
            Assert.Equal(Bytes("very long"), Reader.Read("/verylong/" + new string('v', 100)));

            VerifyINodeChecksums(Image);

            if (!OracleAvailable())
                return;

            // The kernel must read (and be able to write) both inline areas of the mixed layout.
            var Result = RunWsl(OracleScript("mixed", "/mixed", "/mixed"), Image);
            Assert.Contains("E2FSCK_EXIT=0", Result);
            Assert.Contains("MOUNT_OK", Result);
            Assert.Contains("./mixed/s", Result);
            Assert.Contains("./mixed/" + new string('m', 60), Result);
            Assert.Contains(Sha256Hex(Bytes("small")) + "  ./mixed/s", Result);
            Assert.Contains(Sha256Hex(Bytes("big")) + "  ./mixed/" + new string('m', 60), Result);
            Assert.Contains("INLINE_RW_OK", Result);
            Assert.Contains("E2FSCK2_EXIT=0", Result);
        }

        [Fact]
        public void Ext4_InlineData_Option_Through_Plan_And_Script()
        {
            var Dir = Path.Combine(Path.GetTempPath(), "ext4-inline-" + Guid.NewGuid().ToString("N"));
            var Root = Path.Combine(Dir, "root");
            Directory.CreateDirectory(Path.Combine(Root, "etc"));
            Directory.CreateDirectory(Path.Combine(Root, "dir"));

            var Layout = Path.Combine(Dir, "ext4.yaml");
            var Out = Path.Combine(Dir, "out.img");
            var OutPlain = Path.Combine(Dir, "plain.img");

            try
            {
                File.WriteAllText(Path.Combine(Root, "etc", "hello"), "plan inline");
                File.WriteAllText(Path.Combine(Root, "dir", "a"), "x");

                File.WriteAllText(Layout,
                    "schema: 1\nformat: ext4\n" +
                    "options: { ext4.inline-data: true, fs-size: 8M }\n" +
                    "content: { dir: root }\n",
                    new UTF8Encoding(false));

                var Proc = Processor();
                Run(Proc, "build \"" + Layout + "\" \"" + Out + "\"");

                var Image = File.ReadAllBytes(Out);
                var L = new Layout(Image);
                Assert.True((L.Incompat & IncompatInlineData) != 0, "the plan option must enable inline_data");

                var Reader = new Ext4FsReader(Image);
                Assert.Equal(Bytes("plan inline"), Reader.Read("/etc/hello"));
                Assert.Equal(Bytes("x"), Reader.Read("/dir/a"));
                Assert.True((U32(L.INode(INodeOf(Image, "/etc/hello")), 0x20) & InlineDataFlag) != 0);

                // Same plan without the option: classic ext4, no inline flag anywhere.
                File.WriteAllText(Layout,
                    "schema: 1\nformat: ext4\n" +
                    "options: { fs-size: 8M }\n" +
                    "content: { dir: root }\n",
                    new UTF8Encoding(false));

                Run(Proc, "build \"" + Layout + "\" \"" + OutPlain + "\"");

                var Plain = File.ReadAllBytes(OutPlain);
                var PL = new Layout(Plain);
                Assert.Equal(0u, PL.Incompat & IncompatInlineData);
                foreach (var Id in PL.UsedINodes())
                    Assert.False((U32(PL.INode(Id), 0x20) & InlineDataFlag) != 0);
                Assert.Equal(Bytes("plan inline"), new Ext4FsReader(Plain).Read("/etc/hello"));

                // ... and through `load` + `set ramfs ext4.inline-data` + `store`.
                var Reloaded = Path.Combine(Dir, "reloaded.img");
                Run(Proc,
                    "load \"" + OutPlain + "\" all ext4",
                    "set ramfs ext4.inline-data true",
                    "store \"" + Reloaded + "\" ramfs ext4");

                var Stored = File.ReadAllBytes(Reloaded);
                var SL = new Layout(Stored);
                Assert.True((SL.Incompat & IncompatInlineData) != 0, "set ramfs ext4.inline-data must enable inline_data");
                Assert.Equal(Bytes("plan inline"), new Ext4FsReader(Stored).Read("/etc/hello"));
                Assert.True((U32(SL.INode(INodeOf(Stored, "/etc/hello")), 0x20) & InlineDataFlag) != 0);
                VerifyINodeChecksums(Stored);
            }
            finally
            {
                if (Directory.Exists(Dir)) Directory.Delete(Dir, true);
            }
        }

        // ---- helpers: fixture / sha256 ----

        private static string Sha256Hex(byte[] Data)
        {
            var Hash = SHA256.HashData(Data);
            var Sb = new StringBuilder();
            foreach (var B in Hash)
                Sb.Append(B.ToString("x2"));
            return Sb.ToString();
        }

        private static byte[] ReadGzipFixture(string Directory, string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", Directory, Name);
            if (!File.Exists(Path))
                return null;

            using (var Stream = File.OpenRead(Path))
            using (var Gzip = new GZipStream(Stream, CompressionMode.Decompress))
            using (var Output = new MemoryStream())
            {
                Gzip.CopyTo(Output);
                return Output.ToArray();
            }
        }

        // ---- oracle (WSL + e2fsprogs) ----

        /// <summary>
        /// One WSL run: image on stdin; e2fsck/dumpe2fs/debugfs stat, a read-only mount with
        /// sha256 of every file, and a read-write mount that creates and deletes a file inside an
        /// inline directory.
        /// </summary>
        private static string OracleScript(string Tag, string StatPath, string RwDir = "")
        {
            string InlineRw = "";

            if (!String.IsNullOrEmpty(RwDir))
            {
                InlineRw = $@"
  if [ -d ""$MNT{RwDir}"" ]; then
    echo inline-rw > ""$MNT{RwDir}/inline_rw.txt""
    cat ""$MNT{RwDir}/inline_rw.txt""
    rm -f ""$MNT{RwDir}/inline_rw.txt""
    echo INLINE_RW_OK
  fi
";
            }

            return $@"
IMG=/tmp/nyafs-ext4-inline-{Tag}-$$.img
MNT=/tmp/nyafs-ext4-inline-{Tag}-$$.mnt
cat > ""$IMG""
chmod 644 ""$IMG""
echo E2FSCK_BEGIN
e2fsck -fn ""$IMG"" 2>&1
echo E2FSCK_EXIT=$?
echo DUMPE2FS_BEGIN
dumpe2fs -h ""$IMG"" 2>/dev/null | grep -E 'Filesystem features|Inode size'
echo DEBUGFS_BEGIN
debugfs -R 'stat {StatPath}' ""$IMG"" 2>/dev/null
mkdir -p ""$MNT""
if mount -o loop,ro ""$IMG"" ""$MNT""; then
  echo MOUNT_OK
  ( cd ""$MNT"" && find . -type f -print0 | sort -z | xargs -0 sha256sum )
  umount ""$MNT""
else
  echo MOUNT_FAIL
fi
if mount -o loop,rw ""$IMG"" ""$MNT""; then
  echo MOUNT_RW_OK
  mkdir -p ""$MNT/rwtest"" 2>/dev/null
  echo rw > ""$MNT/rwtest/file""
  rm -f ""$MNT/rwtest/file""
  rmdir ""$MNT/rwtest"" 2>/dev/null
  echo probe > ""$MNT/rw_probe.txt""
  rm -f ""$MNT/rw_probe.txt""
{InlineRw}  umount ""$MNT""
else
  echo MOUNT_RW_FAIL
fi
echo E2FSCK2_BEGIN
e2fsck -fn ""$IMG"" 2>&1
echo E2FSCK2_EXIT=$?
rm -f ""$IMG""
rmdir ""$MNT"" 2>/dev/null
echo ORACLE_DONE
";
        }

        private static bool WslAvailable()
        {
            var Result = Run("wsl", "-e bash -c \"command -v e2fsck >/dev/null && command -v debugfs >/dev/null && echo WSL_OK\"", null, 60000);
            return (Result != null) && Result.Contains("WSL_OK");
        }

        /// <summary>
        /// The oracle tests need WSL with e2fsprogs (and root for loop mounts). They are skipped
        /// when unavailable; set NYAIMAGETOOL_EXT4_REQUIRE_ORACLE=1 (CI) to fail instead.
        /// </summary>
        private static bool OracleAvailable()
        {
            var Available = WslAvailable();
            if (!Available && (Environment.GetEnvironmentVariable("NYAIMAGETOOL_EXT4_REQUIRE_ORACLE") == "1"))
                Assert.Fail("WSL with e2fsprogs is required (NYAIMAGETOOL_EXT4_REQUIRE_ORACLE=1) because WSL/e2fsck/debugfs was not found.");

            return Available;
        }

        private static string RunWsl(string Script, byte[] Stdin)
        {
            // The repository is checked out with CRLF on Windows (core.autocrlf=true),
            // but bash must receive LF; otherwise every command keeps a trailing '\r'.
            Script = Script.Replace("\r\n", "\n").Replace("\r", "");
            var Path = "/tmp/nyafs-ext4-inline-oracle-" + Guid.NewGuid().ToString("N") + ".sh";
            var Write = Run("wsl", "-e bash -c \"cat > " + Path + "\"", Encoding.UTF8.GetBytes(Script), 60000);
            if (Write == null)
                return null;

            var Result = Run("wsl", "-e bash " + Path, Stdin, 900000);
            Run("wsl", "-e bash -c \"rm -f " + Path + "\"", null, 60000);
            return Result ?? "";
        }

        private static string Run(string FileName, string Arguments, byte[] Stdin, int TimeoutMs)
        {
            try
            {
                var Info = new ProcessStartInfo
                {
                    FileName = FileName,
                    Arguments = Arguments,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using var Proc = Process.Start(Info);
                if (Proc == null)
                    return null;

                var OutTask = Proc.StandardOutput.ReadToEndAsync();
                var ErrTask = Proc.StandardError.ReadToEndAsync();

                if (Stdin != null)
                {
                    Proc.StandardInput.BaseStream.Write(Stdin, 0, Stdin.Length);
                    Proc.StandardInput.BaseStream.Flush();
                }
                Proc.StandardInput.Close();

                if (!Proc.WaitForExit(TimeoutMs))
                {
                    try { Proc.Kill(true); } catch { }
                    return null;
                }

                Task.WaitAll(OutTask, ErrTask);
                return OutTask.Result + ErrTask.Result;
            }
            catch
            {
                return null;
            }
        }
    }
}
