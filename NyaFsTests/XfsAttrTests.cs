using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.Filesystem.Xfs;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using FLink = NyaFs.Filesystem.Universal.Items.SymLink;

namespace NyaFsTests
{
    /// <summary>
    /// XFS v5 extended attributes (shortform, leaf/node and remote values) and
    /// the sparse-inode feature. Oracle: mkfs.xfs 6.18 / kernel 6.18 /
    /// xfs_repair -n / xfs_db (see the class comments and docs/xfs.md).
    /// </summary>
    public class XfsAttrTests
    {
        private const long TestSize = 32L << 20;
        private const uint LinkId = 0x5A17;

        // ------------------------------------------------------------ helpers

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 37 + 13) & 0xFF)).ToArray();

        private static byte[] Sequence(int Length, int A, int B) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * A + B) & 0xFF)).ToArray();

        private static byte[] Build(LinuxFilesystem Fs, bool Sparse = false, string Label = null)
        {
            var Writer = new XfsWriter(XfsWriter.ImageSize(Fs), 0, Sparse, Label);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            return Writer.RawStream;
        }

        private static LinuxFilesystem NewFs()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;
            Fs.Fs.Root.Mode = 0x1ED;
            return Fs;
        }

        private static int InodeOffset(uint Ino, uint AgBlocks = 4096, int AgBlkLog = 12)
        {
            int Ag = (int)(Ino >> (AgBlkLog + 3));
            int AgBno = (int)((Ino >> 3) & ((1u << AgBlkLog) - 1));
            int Slot = (int)(Ino & 7);
            return (int)(Ag * AgBlocks * 4096 + AgBno * 4096 + Slot * 512);
        }

        private static ushort ReadBe16(byte[] Data, int Offset) =>
            (ushort)((Data[Offset] << 8) | Data[Offset + 1]);

        private static uint ReadBe32(byte[] Data, int Offset) =>
            (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) |
                   (Data[Offset + 2] << 8) | Data[Offset + 3]);

        private static ulong ReadBe64(byte[] Data, int Offset) =>
            ((ulong)ReadBe32(Data, Offset) << 32) | ReadBe32(Data, Offset + 4);

        private static bool ContainsBytes(byte[] Data, byte First, byte Second)
        {
            for (int I = 0; I + 1 < Data.Length; I++)
                if ((Data[I] == First) && (Data[I + 1] == Second))
                    return true;

            return false;
        }

        private static void AssertXattr(byte[] Value, byte[] Expected, string Name)
        {
            Assert.NotNull(Value);
            Assert.Equal(Expected.Length, Value.Length);
            Assert.True(Expected.SequenceEqual(Value), "xattr " + Name + " differs");
        }

        private static Dictionary<string, byte[]> ReadXattrs(XfsReader Reader, string Path)
        {
            if (Path == "/")
                return Reader.GetRootXattrs();

            int Slash = Path.LastIndexOf('/');
            string Dir = (Slash <= 0) ? "/" : Path.Substring(0, Slash);
            string Name = Path.Substring(Slash + 1);
            return Reader.ReadDir(Dir).Single(E => E.Path == Name).Xattrs;
        }

        private static byte[] Fixture(string Name)
        {
            string PathName = System.IO.Path.Combine(AppContext.BaseDirectory,
                "Fixtures", "xfs", Name + ".gz");
            Assert.True(System.IO.File.Exists(PathName), "missing fixture " + PathName);

            using var File = System.IO.File.OpenRead(PathName);
            using var Gzip = new GZipStream(File, CompressionMode.Decompress);
            using var Result = new MemoryStream();
            Gzip.CopyTo(Result);
            return Result.ToArray();
        }

        // ------------------------------------------------------------- tests

        [Fact]
        public void Xfs_AttrShortFormBoundary()
        {
            var Fs = NewFs();
            var Small = new FFile("small", 0, 0, 0x1A4, new byte[] { 1 });
            Small.Xattrs["user.s"] = Pattern(255);          // last value that fits shortform
            Fs.Fs.Root.Items.Add(Small);

            var Leaf = new FFile("leaf", 0, 0, 0x1A4, new byte[] { 1 });
            Leaf.Xattrs["user.l"] = Pattern(256);           // 256-byte shortform entry is impossible
            Fs.Fs.Root.Items.Add(Leaf);

            var Data = Build(Fs);

            // ino 67 = small, ino 68 = leaf
            int SmallOffset = InodeOffset(67);
            int LeafOffset = InodeOffset(68);
            Assert.Equal(1, Data[SmallOffset + 0x53]);      // local / shortform
            Assert.Equal(2, Data[LeafOffset + 0x53]);       // extents (attribute leaf)

            var Reader = new XfsReader(Data);
            AssertXattr(ReadXattrs(Reader, "/small")["user.s"], Pattern(255), "user.s");
            AssertXattr(ReadXattrs(Reader, "/leaf")["user.l"], Pattern(256), "user.l");
        }

        [Fact]
        public void Xfs_AttrLeafAndRemoteValues()
        {
            var Fs = NewFs();

            var Local = new FFile("local", 0, 0, 0x1A4, new byte[] { 1 });
            Local.Xattrs["user.v256"] = Sequence(256, 1, 0);
            Fs.Fs.Root.Items.Add(Local);

            var Remote4k = new FFile("r4k", 0, 0, 0x1A4, new byte[] { 1 });
            Remote4k.Xattrs["user.v4096"] = Sequence(4096, 7, 0);
            Fs.Fs.Root.Items.Add(Remote4k);

            var Remote64k = new FFile("r64k", 0, 0, 0x1A4, new byte[] { 1 });
            Remote64k.Xattrs["user.v64k"] = Sequence(65536, 13, 0);
            Fs.Fs.Root.Items.Add(Remote64k);

            var Data = Build(Fs);

            // All three use the attribute leaf format; the two large values are
            // remote (XARM blocks), the 256-byte one is inline in the leaf.
            Assert.Equal(2, Data[InodeOffset(67) + 0x53]);
            Assert.Equal(2, Data[InodeOffset(68) + 0x53]);
            Assert.Equal(2, Data[InodeOffset(69) + 0x53]);
            Assert.True(ContainsBytes(Data, 0x3B, 0xEE));   // XFS_ATTR3_LEAF_MAGIC
            Assert.True(ContainsBytes(Data, 0x58, 0x41));   // "XA" of XARM
            Assert.Equal(1, ReadBe16(Data, InodeOffset(69) + 0x50)); // one contiguous attr extent

            // 4096 bytes needs two remote blocks (4040 + 56 payload bytes);
            // 64 KiB needs 17 blocks. di_nblocks counts them all.
            Assert.Equal(1 + 1 + 2, (int)ReadBe64(Data, InodeOffset(68) + 0x40));
            Assert.Equal(1 + 1 + 17, (int)ReadBe64(Data, InodeOffset(69) + 0x40));

            var Reader = new XfsReader(Data);
            AssertXattr(ReadXattrs(Reader, "/local")["user.v256"], Sequence(256, 1, 0), "user.v256");
            AssertXattr(ReadXattrs(Reader, "/r4k")["user.v4096"], Sequence(4096, 7, 0), "user.v4096");
            AssertXattr(ReadXattrs(Reader, "/r64k")["user.v64k"], Sequence(65536, 13, 0), "user.v64k");
        }

        [Fact]
        public void Xfs_AttrManyLeavesAndNode()
        {
            var Fs = NewFs();

            var File = new FFile("many", 0, 0, 0x1A4, new byte[] { 1 });
            for (int I = 0; I < 120; I++)
                File.Xattrs["user.f" + I.ToString("D3")] = Pattern(30);
            Fs.Fs.Root.Items.Add(File);

            var Dir = new FDir("manydir", 0, 0, 0x1ED);
            for (int I = 0; I < 300; I++)
                Dir.Xattrs["user.d" + I.ToString("D3")] = Pattern(16);
            Fs.Fs.Root.Items.Add(Dir);

            var Link = new FLink("manylink", 0, 0, 0x1FF, "many");
            for (int I = 0; I < 130; I++)
                Link.Xattrs["user.l" + I.ToString("D3")] = Pattern(20);
            Fs.Fs.Root.Items.Add(Link);

            for (int I = 0; I < 150; I++)
                Fs.Fs.Root.Xattrs["user.r" + I.ToString("D3")] = Pattern(12);

            var Data = Build(Fs);

            // Multiple leaves need a node block.
            Assert.True(ContainsBytes(Data, 0x3B, 0xEE));   // leaf
            Assert.True(ContainsBytes(Data, 0x3E, 0xBE));   // node

            var Reader = new XfsReader(Data);
            Assert.Equal(120, ReadXattrs(Reader, "/many").Count);
            Assert.Equal(300, ReadXattrs(Reader, "/manydir").Count);
            Assert.Equal(300, Reader.ReadDir("/").Single(E => E.Path == "manydir").Xattrs.Count);
            Assert.Equal(130, ReadXattrs(Reader, "/manylink").Count);
            Assert.Equal("many", Reader.ReadLink("/manylink"));
            Assert.Equal(150, Reader.GetRootXattrs().Count);

            for (int I = 0; I < 120; I++)
                AssertXattr(ReadXattrs(Reader, "/many")["user.f" + I.ToString("D3")], Pattern(30), "f");
            for (int I = 0; I < 300; I++)
                AssertXattr(ReadXattrs(Reader, "/manydir")["user.d" + I.ToString("D3")], Pattern(16), "d");
            for (int I = 0; I < 130; I++)
                AssertXattr(ReadXattrs(Reader, "/manylink")["user.l" + I.ToString("D3")], Pattern(20), "l");
            for (int I = 0; I < 150; I++)
                AssertXattr(Reader.GetRootXattrs()["user.r" + I.ToString("D3")], Pattern(12), "r");
        }

        [Fact]
        public void Xfs_AttrNamespacesSpacesAndUtf8()
        {
            var Fs = NewFs();

            var File = new FFile("names", 0, 0, 0x1A4, new byte[] { 2 });
            File.Xattrs["user.with space"] = Encoding.ASCII.GetBytes("spaced");
            File.Xattrs["user.кириллица"] = Encoding.UTF8.GetBytes("utf8-значение");
            File.Xattrs["trusted.t"] = Encoding.ASCII.GetBytes("trusted value");
            File.Xattrs["security.selinux"] = Encoding.ASCII.GetBytes("system_u:object_r:etc_t:s0");
            Fs.Fs.Root.Items.Add(File);

            var Data = Build(Fs);
            var Reader = new XfsReader(Data);
            var Xattrs = ReadXattrs(Reader, "/names");

            Assert.Equal(4, Xattrs.Count);
            Assert.Equal("spaced", Encoding.ASCII.GetString(Xattrs["user.with space"]));
            Assert.Equal("utf8-значение", Encoding.UTF8.GetString(Xattrs["user.кириллица"]));
            Assert.Equal("trusted value", Encoding.ASCII.GetString(Xattrs["trusted.t"]));
            Assert.Equal("system_u:object_r:etc_t:s0", Encoding.ASCII.GetString(Xattrs["security.selinux"]));
        }

        [Fact]
        public void Xfs_AttrHardlinkSharesInodeAndValues()
        {
            var Fs = NewFs();

            var A = new FFile("a.bin", 7, 8, 0x1A4, Pattern(1000)) { HardlinkId = LinkId };
            A.Xattrs["user.shared"] = Pattern(5000);
            A.Xattrs["trusted.shared"] = Pattern(200);
            Fs.Fs.Root.Items.Add(A);

            var Dir = new FDir("d", 0, 0, 0x1ED);
            Dir.Items.Add(new FFile("d/b.bin", 0, 0, 0x1FF, Pattern(1000)) { HardlinkId = LinkId });
            Fs.Fs.Root.Items.Add(Dir);

            var Data = Build(Fs);
            var Reader = new XfsReader(Data);

            var Root = Reader.ReadDir("/");
            var EntryA = Root.Single(E => E.Path == "a.bin");
            var EntryB = Reader.ReadDir("/d").Single(E => E.Path == "d/b.bin");
            Assert.Equal(EntryA.InodeId, EntryB.InodeId);
            Assert.Equal(2u, EntryA.LinkCount);

            AssertXattr(EntryA.Xattrs["user.shared"], Pattern(5000), "user.shared");
            AssertXattr(EntryB.Xattrs["user.shared"], Pattern(5000), "user.shared (link)");
            AssertXattr(EntryB.Xattrs["trusted.shared"], Pattern(200), "trusted.shared (link)");
            Assert.Equal(Pattern(1000), Reader.Read("/d/b.bin"));
        }

        [Fact]
        public void Xfs_SparseFeatureAndOption()
        {
            var Fs = NewFs();
            for (int I = 0; I < 12; I++)
                Fs.Fs.Root.Items.Add(new FFile("f" + I.ToString("D2"), 0, 0, 0x1A4, Pattern(10 + I)));

            var Plain = Build(Fs);
            Assert.Equal(1u, ReadBe32(Plain, 0xD8));          // FTYPE only
            Assert.Equal(4u, ReadBe32(Plain, 0xB4));          // inoalignmt
            Assert.Equal(0u, ReadBe32(Plain, 0xE4));          // spino_align
            Assert.Equal(0u, Plain[3 * 4096 + 0x38 + 4]);     // inobt: 32-bit freecount
            Assert.Equal(0u, Plain[3 * 4096 + 0x38 + 5]);

            var Sparse = Build(Fs, true, "SPARSEFS");
            Assert.Equal(3u, ReadBe32(Sparse, 0xD8));         // FTYPE | SPINODES
            Assert.Equal(8u, ReadBe32(Sparse, 0xB4));         // inoalignmt = chunk size (blocks)
            Assert.Equal(4u, ReadBe32(Sparse, 0xE4));         // spino_align
            Assert.Equal("SPARSEFS", Encoding.ASCII.GetString(Sparse, 0x6C, 8));

            int Record = 3 * 4096 + 0x38;
            Assert.Equal(64u, ReadBe32(Sparse, Record));      // ir_startino
            Assert.Equal(0, Sparse[Record + 4]);              // ir_holemask (dense)
            Assert.Equal(0, Sparse[Record + 5]);
            Assert.Equal(64, Sparse[Record + 6]);             // ir_count
            Assert.Equal(64 - 15, Sparse[Record + 7]);        // ir_freecount

            var Reader = new XfsReader(Sparse);
            Assert.Equal(12, Reader.ReadDir("/").Length);
            Assert.Equal(Pattern(21), Reader.Read("/f11"));
        }

        [Fact]
        public void Xfs_SparseOptionThroughPlugin()
        {
            var Fs = NewFs();
            Fs.Fs.Root.Items.Add(new FFile("x", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("x")));

            var Plugin = new XfsFilesystemPlugin();
            Assert.True(Plugin.TryApplyOption(Fs, "sparse", "true", out string Error), Error);
            Assert.True(Plugin.TryApplyOption(Fs, "xfs.name", "PLUGIN", out Error), Error);
            Assert.False(Plugin.TryApplyOption(Fs, "xfs.name", new string('x', 13), out _));
            Assert.True(Plugin.CheckFilesystem(Fs));

            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            var Data = Writer.RawStream;

            Assert.Equal(3u, ReadBe32(Data, 0xD8));
            Assert.Equal("PLUGIN", Encoding.ASCII.GetString(Data, 0x6C, 6));
            Assert.Equal("x", Encoding.ASCII.GetString(new XfsReader(Data).Read("/x")));
        }

        [Fact]
        public void Xfs_SparseStoreViaPipeline()
        {
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs_xfs_sparse.img");
            try
            {
                var Parser = new NyaFs.Processor.Scripting.ScriptParser(
                    new NyaFs.Processor.Scripting.ScriptBaseAll());
                var Proc = new NyaFs.Processor.ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new XfsFilesystemPlugin());

                var Fs = NewFs();
                Fs.FsSize = TestSize;
                Fs.Fs.Root.Items.Add(new FFile("hello", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("hi")));
                Proc.SetFs(Fs);

                Proc.Process(Parser.ParseScript("t", new[]
                {
                    "set ramfs xfs.sparse true",
                    "store \"" + Path + "\" ramfs xfs"
                }));

                var Data = System.IO.File.ReadAllBytes(Path);
                Assert.True(XfsReader.IsXfs(Data));
                Assert.Equal(3u, ReadBe32(Data, 0xD8));
                Assert.Equal("hi", Encoding.ASCII.GetString(new XfsReader(Data).Read("/hello")));
            }
            finally
            {
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
                if (System.IO.File.Exists(Path))
                    System.IO.File.Delete(Path);
            }
        }

        [Fact]
        public void Xfs_ReaderKernelXattrAndSparseReference()
        {
            var Data = Fixture("xfs-attrs-sparse.img");
            Assert.Equal(335544320, Data.Length);
            Assert.Equal(3u, ReadBe32(Data, 0xD8));      // mkfs.xfs -i sparse=1
            Assert.Equal(4u, ReadBe32(Data, 0xE4));

            var Reader = new XfsReader(Data);
            var Root = Reader.ReadDir("/");
            Assert.Equal(7, Root.Length);
            Assert.Contains(Root, E => E.Path == "a65536" && E.NodeType == FilesystemItemType.File);
            Assert.Contains(Root, E => E.Path == "bigdir" && E.NodeType == FilesystemItemType.Directory);

            var A256 = Root.Single(E => E.Path == "a256").Xattrs;
            AssertXattr(A256["user.v256"], Sequence(256, 1, 0), "user.v256");

            var A4096 = Root.Single(E => E.Path == "a4096").Xattrs;
            AssertXattr(A4096["user.v4096"], Sequence(4096, 7, 0), "user.v4096");

            var A64k = Root.Single(E => E.Path == "a65536").Xattrs;
            AssertXattr(A64k["user.v64k"], Sequence(65536, 13, 0), "user.v64k");

            var RootXattrs = Reader.GetRootXattrs();
            AssertXattr(RootXattrs["user.rootbig"], Enumerable.Repeat((byte)'R', 5000).ToArray(), "user.rootbig");

            var Sym = Root.Single(E => E.Path == "sym");
            Assert.Equal("a256", Reader.ReadLink("/sym"));
            AssertXattr(Sym.Xattrs["trusted.symv"], Encoding.ASCII.GetBytes("symlinkvalue"), "trusted.symv");

            var Names = Root.Single(E => E.Path == "names").Xattrs;
            Assert.Equal("spaced", Encoding.ASCII.GetString(Names["user.with space"]));
            Assert.Equal("utf8", Encoding.ASCII.GetString(Names["user.кириллица"]));
            Assert.Equal("tt", Encoding.ASCII.GetString(Names["trusted.t"]));
            Assert.Equal("system_u:object_r:etc_t:s0", Encoding.ASCII.GetString(Names["security.selinux"]));

            var LeafDir = Root.Single(E => E.Path == "leafdir").Xattrs;
            Assert.Equal(120, LeafDir.Count);
            for (int I = 0; I < 120; I++)
                AssertXattr(LeafDir["user.k" + I.ToString("D3")], ExpectedLeafValue(I), "k" + I);

            var BigDir = Root.Single(E => E.Path == "bigdir").Xattrs;
            Assert.Equal(300, BigDir.Count);
            for (int I = 0; I < 300; I++)
                AssertXattr(BigDir["user.b" + I.ToString("D3")], ExpectedBigValue(I), "b" + I);

            Assert.Equal("x", Encoding.ASCII.GetString(Reader.Read("/leafdir/sub/x")));

            // The sparse inode chunk decoder must also report dense 64-inode chunks.
            Assert.Equal(ulong.MaxValue, XfsReader.ChunkAllocMask(0));
            Assert.Equal(0xFFFFFFFFFFFF0000UL, XfsReader.ChunkAllocMask(0x0001));
            Assert.Equal(0xFFFFFFFF0000FFFFUL, XfsReader.ChunkAllocMask(0x0002));
            Assert.Equal(0x0000FFFFFFFFFFFFUL, XfsReader.ChunkAllocMask(0x0008));
            Assert.Equal(0UL, XfsReader.ChunkAllocMask(0x000F));
        }

        private static byte[] ExpectedLeafValue(int I)
        {
            byte[] Value = Encoding.ASCII.GetBytes("value-" + I.ToString("D3") + "-");
            var Result = new byte[Value.Length * 3];
            for (int K = 0; K < 3; K++)
                Array.Copy(Value, 0, Result, K * Value.Length, Value.Length);
            return Result;
        }

        private static byte[] ExpectedBigValue(int I)
        {
            byte[] Value = Encoding.ASCII.GetBytes("B" + I.ToString("D3"));
            var Result = new byte[Value.Length * 4];
            for (int K = 0; K < 4; K++)
                Array.Copy(Value, 0, Result, K * Value.Length, Value.Length);
            return Result;
        }

        [Fact]
        public void Xfs_ReferenceFixtureLoadStoreRoundTrip()
        {
            var Data = Fixture("xfs-attrs-sparse.img");

            var Fs = new LinuxFilesystem();
            new NyaFs.ImageFormat.Elements.Fs.Reader.BaseFsReader(NyaFs.ImageFormat.Types.FsType.Xfs, new XfsReader(Data)).ReadToFs(Fs);
            Fs.FsSize = 64L << 20;

            var FsFile = (FFile)Fs.Fs.Root.Items.Single(I => I.Filename == "a65536");
            AssertXattr(FsFile.Xattrs["user.v64k"], Sequence(65536, 13, 0), "imported v64k");

            var Stored = Build(Fs);
            Assert.Equal(1u, ReadBe32(Stored, 0xD8));      // sparse stays off unless requested

            var Reader = new XfsReader(Stored);
            Assert.Equal(7, Reader.ReadDir("/").Length);
            AssertXattr(ReadXattrs(Reader, "/a65536")["user.v64k"], Sequence(65536, 13, 0), "v64k");
            AssertXattr(ReadXattrs(Reader, "/a4096")["user.v4096"], Sequence(4096, 7, 0), "v4096");
            AssertXattr(ReadXattrs(Reader, "/a256")["user.v256"], Sequence(256, 1, 0), "v256");
            Assert.Equal(120, ReadXattrs(Reader, "/leafdir").Count);
            Assert.Equal(300, ReadXattrs(Reader, "/bigdir").Count);
            AssertXattr(Reader.GetRootXattrs()["user.rootbig"],
                Enumerable.Repeat((byte)'R', 5000).ToArray(), "rootbig");
            Assert.Equal("x", Encoding.ASCII.GetString(Reader.Read("/leafdir/sub/x")));
        }
    }
}
