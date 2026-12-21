using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFsAncientFs;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;
using FsDir = NyaFs.Filesystem.Universal.Items.Dir;
using FsFile = NyaFs.Filesystem.Universal.Items.File;
using FsFifo = NyaFs.Filesystem.Universal.Items.Fifo;
using FsLink = NyaFs.Filesystem.Universal.Items.SymLink;

namespace NyaFsTests
{
    public class AfsTests
    {
        private static readonly DateTime FixedTime =
            new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc);

        private static byte[] GzFixture(string Name)
        {
            string FilePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "afs", Name);
            Assert.True(File.Exists(FilePath), "Missing fixture " + FilePath);
            using var Stream = File.OpenRead(FilePath);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static byte[] Pattern(int Length, int Mul = 37, int Add = 11) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * Mul + Add) & 0xFF)).ToArray();

        private static string Sha256Hex(byte[] Data) =>
            Convert.ToHexString(SHA256.HashData(Data)).ToLowerInvariant();

        private static FilesystemEntry Find(AfsReader Reader, string Path)
        {
            string Norm = Path.Trim('/');
            int Slash = Norm.LastIndexOf('/');
            string Dir = Slash < 0 ? "/" : "/" + Norm.Substring(0, Slash);
            string Name = Slash < 0 ? Norm : Norm.Substring(Slash + 1);
            return Reader.ReadDir(Dir).Single(E => E.ShortName == Name);
        }

        private static byte[] Xattr(FilesystemEntry Entry, string Name) =>
            Entry.Xattrs != null && Entry.Xattrs.TryGetValue(Name, out byte[] Value) ?
                Value : null;

        [Fact]
        public void Reader_ReadsOfficialBlankVolume()
        {
            byte[] Data = GzFixture("afs-blank.img.gz");
            Assert.Equal(4096 * 1024, Data.Length);
            Assert.True(AfsReader.IsAfs(Data));
            var Reader = new AfsReader(Data, "afs-blank.img");
            Assert.True(Reader.IsComplete);
            Assert.Equal("BLANKAFS", Reader.VolumeName);
            Assert.Equal(1024, Reader.BlockSizeBytes);
            Assert.Equal(4096, Reader.TotalBlocks);
            Assert.Equal(2086, Reader.UsedBlocks);
            Assert.Equal(2086, Reader.BitmapUsedBlocks);
            Assert.Equal(4096 - 2086, Reader.FreeBlocks);
            Assert.Equal(1024, Reader.SuperBlockOffset);
            Assert.False(Reader.BigEndianOrder);
            Assert.False(Reader.JournalReplayed);
            Assert.True(Reader.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0u, U);
            Assert.Equal(0u, G);
            Assert.Equal(0x1FFu, M);
            Assert.Empty(Reader.ReadDir("/"));
            Assert.Null(Reader.GetRootXattrs());
            var Plugin = new AfsFilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data, "afs-blank.img")));
        }

        private static LinuxFilesystem SampleTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.SetFilesystemOption("afs", "name", "TESTAFS");
            Fs.Fs.Root.User = 10;
            Fs.Fs.Root.Group = 20;
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Created = FixedTime;
            Fs.Fs.Root.Modified = FixedTime.AddHours(1);
            Fs.Fs.Root.Xattrs["user.root"] = Encoding.UTF8.GetBytes("root-value");

            var Hello = new FsFile("hello.txt", 100, 200, 0x1A4,
                Encoding.UTF8.GetBytes("hello afs\n"))
            {
                Created = FixedTime,
                Modified = FixedTime.AddMinutes(5)
            };
            Fs.Fs.Root.Items.Add(Hello);

            var Empty = new FsFile("empty.bin", 0, 0, 0x1A4, Array.Empty<byte>())
            {
                Created = FixedTime,
                Modified = FixedTime
            };
            Fs.Fs.Root.Items.Add(Empty);

            var Big = new FsFile("big.bin", 0, 0, 0x1A4, Pattern(300000, 13, 7))
            {
                Created = FixedTime,
                Modified = FixedTime
            };
            Fs.Fs.Root.Items.Add(Big);

            var SmallAttr = new FsFile("smallattr.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("small attrs\n"));
            SmallAttr.Xattrs["user.one"] = Encoding.ASCII.GetBytes("one");
            SmallAttr.Xattrs["user.two"] = new byte[] { 0, 1, 2, 255 };
            Fs.Fs.Root.Items.Add(SmallAttr);

            var BigAttr = new FsFile("bigattr.bin", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("big attrs\n"));
            BigAttr.Xattrs["user.big"] = Pattern(2000, 7, 3);
            BigAttr.Xattrs["user.other"] = Encoding.ASCII.GetBytes("other");
            Fs.Fs.Root.Items.Add(BigAttr);

            var Link = new FsLink("link", 0, 0, 0x1FF, "dir/nested.txt");
            Fs.Fs.Root.Items.Add(Link);
            string LongTarget = "dir/" + new string('a', 300) + "/nested.txt";
            Fs.Fs.Root.Items.Add(new FsLink("longlink", 0, 0, 0x1FF, LongTarget));

            Fs.Fs.Root.Items.Add(new FsFifo("pipe", 0, 0, 0x1A4));

            var Dir = new FsDir("dir", 7, 8, 0x1ED)
            {
                Created = FixedTime,
                Modified = FixedTime
            };
            Dir.Items.Add(new FsFile("dir/nested.txt", 7, 8, 0x1A4,
                Encoding.UTF8.GetBytes("nested file\n")));
            var Sub = new FsDir("dir/sub", 7, 8, 0x1ED);
            Sub.Items.Add(new FsFile("dir/sub/deep.txt", 7, 8, 0x1A4,
                Encoding.UTF8.GetBytes("deep file\n")));
            Dir.Items.Add(Sub);
            Fs.Fs.Root.Items.Add(Dir);

            Fs.Fs.Root.Items.Add(new FsDir("empty", 0, 0, 0x1ED));
            Fs.Fs.Root.Items.Add(new FsFile("caf\u00e9-\u043f\u0440\u0438\u0432\u0435\u0442.txt",
                0, 0, 0x1A4, Encoding.UTF8.GetBytes("utf8 name\n")));
            return Fs;
        }

        [Fact]
        public void Writer_RoundTripsTreeWithDirectoriesFilesSymlinksAndXattrs()
        {
            var Fs = SampleTree();
            var Plugin = new AfsFilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.Equal(4096 * 1024, Image.Length);
            Assert.Equal(0x31, Image[1024 + 32]);
            Assert.Equal(0x53, Image[1024 + 33]);
            Assert.True(AfsReader.IsAfs(Image));
            Assert.True(AfsSuperBlock.TryRead(Image, out var Sb));
            Assert.Equal("TESTAFS", Sb.VolumeName);
            Assert.Equal(1024, Sb.BlockSize);
            Assert.Equal(4096, Sb.NumBlocks);
            Assert.Equal(1024, Sb.SuperBlockOffset);
            Assert.False(Sb.BigEndian);
            Assert.Equal(34, Sb.BitmapStart);
            Assert.Equal(35, Sb.LogStart);
            Assert.Equal(2083, Sb.RunToBlock(Sb.RootDir));
            Assert.Equal(2084, Sb.RunToBlock(Sb.IndexDir));
            Assert.Equal(2085, Sb.RunToBlock(Sb.DeletedFiles));

            var Reader = new AfsReader(Image, "written.afs");
            Assert.True(Reader.IsComplete);
            Assert.Equal("TESTAFS", Reader.VolumeName);
            Assert.Equal(4096, Reader.TotalBlocks);
            Assert.Equal(Reader.UsedBlocks, Reader.BitmapUsedBlocks);
            Assert.Equal(Reader.TotalBlocks - Reader.UsedBlocks, Reader.FreeBlocks);
            Assert.True(Reader.TryGetRootFsItem(out uint RootU, out uint RootG, out uint RootM));
            Assert.Equal(10u, RootU);
            Assert.Equal(20u, RootG);
            Assert.Equal(0x1EDu, RootM);
            var RootXattrs = Reader.GetRootXattrs();
            Assert.NotNull(RootXattrs);
            Assert.Equal("root-value", Encoding.UTF8.GetString(RootXattrs["user.root"]));

            var Root = Reader.ReadDir("/");
            Assert.Equal(11, Root.Length);
            Assert.Contains(Root, E => E.ShortName == "hello.txt");
            Assert.Contains(Root, E => E.ShortName == "empty.bin");
            Assert.Contains(Root, E => E.ShortName == "big.bin");
            Assert.Contains(Root, E => E.ShortName == "smallattr.txt");
            Assert.Contains(Root, E => E.ShortName == "bigattr.bin");
            Assert.Contains(Root, E => E.ShortName == "link");
            Assert.Contains(Root, E => E.ShortName == "longlink");
            Assert.Contains(Root, E => E.ShortName == "pipe");
            Assert.Contains(Root, E => E.ShortName == "dir");
            Assert.Contains(Root, E => E.ShortName == "empty");
            Assert.Contains(Root, E => E.ShortName == "caf\u00e9-\u043f\u0440\u0438\u0432\u0435\u0442.txt");

            var Hello = Find(Reader, "/hello.txt");
            Assert.Equal(FilesystemItemType.File, Hello.NodeType);
            Assert.Equal(100u, Hello.User);
            Assert.Equal(200u, Hello.Group);
            Assert.Equal(0x1A4u, Hello.Mode);
            Assert.Equal(10u, Hello.Size);
            Assert.Equal(FixedTime, Hello.Created);
            Assert.Equal(FixedTime.AddMinutes(5), Hello.Modified);
            Assert.Equal("hello afs\n", Encoding.UTF8.GetString(Reader.Read("/hello.txt")));

            Assert.Empty(Reader.Read("/empty.bin"));
            Assert.Equal(Pattern(300000, 13, 7), Reader.Read("/big.bin"));
            Assert.Equal(300000u, Find(Reader, "/big.bin").Size);

            var SmallEntry = Find(Reader, "/smallattr.txt");
            Assert.Equal("one", Encoding.ASCII.GetString(Xattr(SmallEntry, "user.one")));
            Assert.Equal(new byte[] { 0, 1, 2, 255 }, Xattr(SmallEntry, "user.two"));
            Assert.Equal("small attrs\n", Encoding.UTF8.GetString(Reader.Read("/smallattr.txt")));
            var BigEntry = Find(Reader, "/bigattr.bin");
            Assert.Equal(Pattern(2000, 7, 3), Xattr(BigEntry, "user.big"));
            Assert.Equal("other", Encoding.UTF8.GetString(Xattr(BigEntry, "user.other")));
            Assert.Equal("big attrs\n", Encoding.UTF8.GetString(Reader.Read("/bigattr.bin")));

            Assert.Equal(FilesystemItemType.SymLink, Find(Reader, "/link").NodeType);
            Assert.Equal("dir/nested.txt", Reader.ReadLink("/link"));
            Assert.Equal("dir/" + new string('a', 300) + "/nested.txt",
                Reader.ReadLink("/longlink"));
            Assert.Null(Reader.Read("/link"));
            Assert.Null(Reader.ReadLink("/hello.txt"));

            Assert.Equal(FilesystemItemType.Fifo, Find(Reader, "/pipe").NodeType);
            Assert.Null(Reader.ReadDevice("/pipe"));
            Assert.Equal(FilesystemItemType.Directory, Find(Reader, "/empty").NodeType);
            Assert.Empty(Reader.ReadDir("/empty"));
            Assert.Equal("nested file\n",
                Encoding.UTF8.GetString(Reader.Read("/dir/nested.txt")));
            Assert.Equal("deep file\n",
                Encoding.UTF8.GetString(Reader.Read("/dir/sub/deep.txt")));
            Assert.Equal("utf8 name\n",
                Encoding.UTF8.GetString(Reader.Read("/caf\u00e9-\u043f\u0440\u0438\u0432\u0435\u0442.txt")));
            Assert.Equal("afs:" + Find(Reader, "/dir").InodeId,
                Reader.GetDirectoryIdentity("/dir"));
            Assert.NotEqual(Reader.GetDirectoryIdentity("/"), Reader.GetDirectoryIdentity("/dir"));
            Assert.Null(Reader.GetDirectoryIdentity("/hello.txt"));

            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(11, Imported.Fs.Root.Items.Count);
            var ImportedHello = (FsFile)Imported.Fs.Root.Items.Single(
                I => I.ShortFilename == "hello.txt");
            Assert.Equal("hello afs\n", Encoding.UTF8.GetString(ImportedHello.Content));
            Assert.Equal(100u, ImportedHello.User);
            Assert.Equal(200u, ImportedHello.Group);
            var ImportedBig = (FsFile)Imported.Fs.Root.Items.Single(
                I => I.ShortFilename == "bigattr.bin");
            Assert.Equal(Pattern(2000, 7, 3), ImportedBig.Xattrs["user.big"]);
            Assert.Equal("dir/nested.txt",
                ((FsLink)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "link")).Target);
            Assert.Equal(Pattern(300000, 13, 7),
                ((FsFile)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "big.bin")).Content);
        }

        [Fact]
        public void Reader_ReadsSampleFixture()
        {
            byte[] Data = GzFixture("afs-sample.img.gz");
            Assert.Equal(4096 * 1024, Data.Length);
            Assert.True(AfsReader.IsAfs(Data));
            var Reader = new AfsReader(Data, "afs-sample.img");
            Assert.True(Reader.IsComplete);
            Assert.Equal("ORACLEAFS", Reader.VolumeName);
            Assert.Equal(4096, Reader.TotalBlocks);
            Assert.Equal(2415, Reader.UsedBlocks);
            Assert.Equal(2415, Reader.BitmapUsedBlocks);
            Assert.Equal(4096 - 2415, Reader.FreeBlocks);
            var Root = Reader.ReadDir("/");
            Assert.Equal(11, Root.Length);
            Assert.Equal("ad4ceb3730813ce540ab852a706a19675d6975a9b4a11fb81dadc0da95b108c1",
                Sha256Hex(Reader.Read("/big.bin")));
            Assert.Equal("5edb2e6e68e1f22484f5280d10c6e6e75a2befbc27cdc5f9358a0a49e93e17f0",
                Sha256Hex(Reader.Read("/hello.txt")));
            Assert.Equal("1ba1400a517aae0cadf48f53da32da2dfed3d885e4fd7d34cde9275009ac43c6",
                Sha256Hex(Reader.Read("/smallattr.txt")));
            Assert.Equal("414f8e9fd34ff68f66cbdab5ec63a5e738aa107f3454fa7edb51f49528abf9c6",
                Sha256Hex(Reader.Read("/dir/nested.txt")));
            Assert.Equal("30cf6f2de471343739bcc1dde393c0c0771814ac3ad798f68c8a74495174521a",
                Sha256Hex(Reader.Read("/dir/sub/deep.txt")));
            Assert.Equal("e93dde2b57b4a7353132d0c7fd600ea96e774bb6a0670ce0b4db3884b5536c92",
                Sha256Hex(Reader.Read("/caf\u00e9-\u043f\u0440\u0438\u0432\u0435\u0442.txt")));
            Assert.Equal("dir/nested.txt", Reader.ReadLink("/link"));
            Assert.Equal(FilesystemItemType.Fifo, Find(Reader, "/pipe").NodeType);
            Assert.Empty(Reader.ReadDir("/empty"));
            Assert.Empty(Reader.Read("/empty.bin"));
            Assert.Equal("root-value", Encoding.UTF8.GetString(
                Reader.GetRootXattrs()["user.root"]));
            var BigAttr = Find(Reader, "/bigattr.bin");
            Assert.Equal("125282f6f95ac691d3c7bcbad682fba56f43302283037780c5de3bcab68ed0ff",
                Sha256Hex(Xattr(BigAttr, "user.big")));
            Assert.Equal("other", Encoding.UTF8.GetString(Xattr(BigAttr, "user.other")));
            var SmallAttr = Find(Reader, "/smallattr.txt");
            Assert.Equal(new byte[] { 0, 1, 2, 255 }, Xattr(SmallAttr, "user.two"));
        }

        [Fact]
        public void Reader_ReplaysPendingJournalInMemory()
        {
            byte[] Original = GzFixture("afs-blank.img.gz");
            byte[] Data = (byte[])Original.Clone();
            // Root inode at block 2083: make a pending transaction that changes UID.
            long RootBlock = 2083;
            const int LogStart = 35;
            byte[] Index = new byte[1024];
            AfsFormat.WriteI64(Index, 0, RootBlock);
            byte[] ModifiedRoot = new byte[1024];
            Array.Copy(Data, RootBlock * 1024, ModifiedRoot, 0, 1024);
            AfsFormat.WriteI32(ModifiedRoot, 12, 777);
            Array.Copy(Index, 0, Data, LogStart * 1024, 1024);
            Array.Copy(ModifiedRoot, 0, Data, (LogStart + 1) * 1024, 1024);
            AfsFormat.WriteI32(Data, 1024 + 104, 2); // valid log blocks
            Assert.Equal(0, AfsFormat.ReadI32(Original, 1024 + 12, false));
            var Reader = new AfsReader(Data, "journal.afs");
            Assert.True(Reader.IsComplete);
            Assert.True(Reader.JournalReplayed);
            Assert.True(Reader.TryGetRootFsItem(out uint U, out _, out _));
            Assert.Equal(777u, U);
            // Source buffer is never modified by the in-memory replay.
            Assert.Equal(0, AfsFormat.ReadI32(Data, (int)RootBlock * 1024 + 12, false));
        }

        private static long FindOnlyRootFileInode(byte[] Image, out AfsSuperBlock Sb)
        {
            Assert.True(AfsSuperBlock.TryRead(Image, out Sb));
            int BlockSize = Sb.BlockSize;
            long RootBlock = Sb.RunToBlock(Sb.RootDir);
            byte[] RootRaw = new byte[BlockSize];
            Array.Copy(Image, RootBlock * BlockSize, RootRaw, 0, BlockSize);
            var RootInode = AfsInode.Parse(RootRaw, BlockSize, false);
            Assert.NotNull(RootInode);
            var Tree = ReadSimpleStream(Image, Sb, RootInode.Data);
            const int LeafOff = 1024;
            int KeyCount = AfsFormat.ReadI32(Tree, LeafOff + 24, false);
            int TotKey = AfsFormat.ReadI32(Tree, LeafOff + 28, false);
            Assert.Equal(1, KeyCount);
            int IndexOff = (32 + TotKey + 3) & ~3;
            int ValueOff = LeafOff + IndexOff + KeyCount * 2;
            long InodeBlock = AfsFormat.ReadI64(Tree, ValueOff, false);
            Assert.InRange(InodeBlock, 0, Sb.NumBlocks - 1);
            return InodeBlock;
        }

        private static byte[] ReadSimpleStream(byte[] Image, AfsSuperBlock Sb, AfsDataStream Stream)
        {
            Assert.Equal(0, Stream.MaxIndirectRange);
            Assert.Equal(0, Stream.MaxDoubleIndirectRange);
            var Result = new byte[Stream.Size];
            int Written = 0;
            for (int I = 0; I < AfsDataStream.DirectCount; I++)
            {
                var Run = Stream.Direct[I];
                long Start = Sb.RunToBlock(Run);
                for (int J = 0; J < Run.Len; J++)
                {
                    int Count = Math.Min(Sb.BlockSize, Result.Length - Written);
                    if (Count <= 0)
                        return Result;
                    Array.Copy(Image, (Start + J) * Sb.BlockSize, Result, Written, Count);
                    Written += Count;
                }
            }
            return Result;
        }

        private static AfsInode ReadInode(byte[] Image, int BlockSize, long Block)
        {
            byte[] Raw = new byte[BlockSize];
            Array.Copy(Image, Block * BlockSize, Raw, 0, BlockSize);
            var Inode = AfsInode.Parse(Raw, BlockSize, false);
            Assert.NotNull(Inode);
            return Inode;
        }

        private static void WriteInode(byte[] Image, int BlockSize, long Block, AfsInode Inode)
        {
            byte[] Raw = new byte[BlockSize];
            Inode.Write(Raw, BlockSize, false);
            Array.Copy(Raw, 0, Image, Block * BlockSize, BlockSize);
        }

        private static int[] DirectBlocks(AfsSuperBlock Sb, AfsDataStream Stream, int Count)
        {
            var Blocks = new List<int>();
            for (int I = 0; I < AfsDataStream.DirectCount && Blocks.Count < Count; I++)
            {
                var Run = Stream.Direct[I];
                long Start = Sb.RunToBlock(Run);
                for (int J = 0; J < Run.Len && Blocks.Count < Count; J++)
                    Blocks.Add((int)(Start + J));
            }
            Assert.Equal(Count, Blocks.Count);
            return Blocks.ToArray();
        }

        private static void WriteRun(byte[] Image, int BlockSize, int Block, int Index,
            int StartBlock, int Len)
        {
            AfsFormat.WriteRun(Image, Block * BlockSize + Index * 8,
                new AfsBlockRun(0, StartBlock, Len), false);
        }

        [Fact]
        public void Reader_MapsIndirectAndDoubleIndirectStreams()
        {
            var Fs = new LinuxFilesystem();
            Fs.SetFilesystemOption("afs", "name", "CHAINAFS");
            byte[] Content = Pattern(8 * 1024, 17, 5);
            Fs.Fs.Root.Items.Add(new FsFile("data.bin", 0, 0, 0x1A4, Content));
            var Writer = new AfsWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            byte[] BaseImage = Writer.RawStream;
            long InodeBlock = FindOnlyRootFileInode(BaseImage, out var Sb);
            var BaseInode = ReadInode(BaseImage, Sb.BlockSize, InodeBlock);
            Assert.Equal(8 * 1024, BaseInode.Data.Size);
            int[] DataBlocks = DirectBlocks(Sb, BaseInode.Data, 8);
            Assert.Equal(Content, new AfsReader(BaseImage).Read("/data.bin"));

            // Indirect stream: a pointer block with eight 1-block runs, mixed
            // with one direct block in the same stream.
            byte[] IndirectImage = (byte[])BaseImage.Clone();
            const int PtrBlock = 3900;
            byte[] Ptr = new byte[Sb.BlockSize];
            for (int I = 0; I < 7; I++)
                AfsFormat.WriteRun(Ptr, I * 8, new AfsBlockRun(0, DataBlocks[I + 1], 1));
            Array.Copy(Ptr, 0, IndirectImage, PtrBlock * Sb.BlockSize, Sb.BlockSize);
            var IndirectInode = ReadInode(IndirectImage, Sb.BlockSize, InodeBlock);
            var IndirectStream = new AfsDataStream
            {
                Size = 8 * 1024,
                MaxDirectRange = 1,
                MaxIndirectRange = 8,
                Indirect = new AfsBlockRun(0, PtrBlock, 1)
            };
            IndirectStream.Direct[0] = new AfsBlockRun(0, DataBlocks[0], 1);
            IndirectInode.Data = IndirectStream;
            WriteInode(IndirectImage, Sb.BlockSize, InodeBlock, IndirectInode);
            var IndirectReader = new AfsReader(IndirectImage);
            Assert.True(IndirectReader.IsComplete);
            Assert.Equal(Content, IndirectReader.Read("/data.bin"));

            // Double-indirect stream according to the kernel layout:
            // 4 first-level blocks -> 4 direct pointer blocks -> runs of 4 blocks.
            byte[] DoubleImage = (byte[])BaseImage.Clone();
            const int FirstLevelBase = 3920;
            const int DirectPtrBase = 3924;
            Assert.Equal(DataBlocks[0] + 4, DataBlocks[4]);
            Array.Clear(DoubleImage, FirstLevelBase * Sb.BlockSize, 4 * Sb.BlockSize);
            Array.Clear(DoubleImage, DirectPtrBase * Sb.BlockSize, 4 * Sb.BlockSize);
            // First-level block 3920 entry 0 points to direct pointer run 3924..3927.
            WriteRun(DoubleImage, Sb.BlockSize, FirstLevelBase, 0, DirectPtrBase, 4);
            // Direct pointer block 3924 entries point to two 4-block data runs.
            WriteRun(DoubleImage, Sb.BlockSize, DirectPtrBase, 0, DataBlocks[0], 4);
            WriteRun(DoubleImage, Sb.BlockSize, DirectPtrBase, 1, DataBlocks[4], 4);
            var DoubleInode = ReadInode(DoubleImage, Sb.BlockSize, InodeBlock);
            DoubleInode.Data = new AfsDataStream
            {
                Size = 8 * 1024,
                MaxDirectRange = 0,
                MaxIndirectRange = 0,
                MaxDoubleIndirectRange = 8,
                DoubleIndirect = new AfsBlockRun(0, FirstLevelBase, 4)
            };
            WriteInode(DoubleImage, Sb.BlockSize, InodeBlock, DoubleInode);
            var DoubleReader = new AfsReader(DoubleImage);
            Assert.True(DoubleReader.IsComplete);
            Assert.Equal(Content, DoubleReader.Read("/data.bin"));
        }

        [Fact]
        public void Writer_BuildsDeepDirectoryBTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.SetFilesystemOption("afs", "name", "MANYFILES");
            var Many = new FsDir("many", 0, 0, 0x1ED);
            for (int I = 0; I < 3300; I++)
                Many.Items.Add(new FsFile($"many/f{I:D4}.txt", 0, 0, 0x1A4,
                    Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(Many);
            var Plugin = new AfsFilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            Fs.FsSize = 4096L * 1024;
            Assert.False(Plugin.CheckFilesystem(Fs));
            Fs.FsSize = 0;
            var Writer = new AfsWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.Equal(8192 * 1024, Image.Length);
            var Reader = new AfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(8192, Reader.TotalBlocks);
            var Entries = Reader.ReadDir("/many");
            Assert.Equal(3300, Entries.Length);
            Assert.Equal("f0000.txt", Entries[0].ShortName);
            Assert.Equal("f3299.txt", Entries[3299].ShortName);
            Assert.All(Entries, E => Assert.Equal(FilesystemItemType.File, E.NodeType));
            Assert.All(Entries, E => Assert.Equal(0u, E.Size));
            Assert.Empty(Reader.Read("/many/f1234.txt"));
            Assert.Equal(3300u, (uint)Reader.ReadDir("/many").Length);
            Assert.Null(Reader.Read("/many/f3300.txt"));
        }

        [Fact]
        public void Writer_RootBigXattrAndExplicitSizes()
        {
            var EmptyFs = new LinuxFilesystem();
            EmptyFs.SetFilesystemOption("afs", "name", "EMPTYAFS");
            EmptyFs.Fs.Root.Xattrs["user.rootbig"] = Pattern(2000, 11, 5);
            EmptyFs.FsSize = 3000L * 1024;
            var Plugin = new AfsFilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(EmptyFs));
            var Writer = new AfsWriter();
            Writer.WriteFs(EmptyFs);
            byte[] Image = Writer.RawStream;
            Assert.Equal(3000 * 1024, Image.Length);
            var Reader = new AfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal("EMPTYAFS", Reader.VolumeName);
            Assert.Equal(3000, Reader.TotalBlocks);
            Assert.Empty(Reader.ReadDir("/"));
            Assert.Equal(Reader.UsedBlocks, Reader.BitmapUsedBlocks);
            var RootXattrs = Reader.GetRootXattrs();
            Assert.NotNull(RootXattrs);
            Assert.Equal(Pattern(2000, 11, 5), RootXattrs["user.rootbig"]);
            Assert.True(Plugin.DetectFilesystem(new ImageData(Image, "empty.afs")));

            var DefaultFs = new LinuxFilesystem();
            DefaultFs.Fs.Root.Items.Add(new FsFile("a.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("a")));
            Writer = new AfsWriter();
            Assert.True(Writer.CheckFilesystem(DefaultFs));
            Writer.WriteFs(DefaultFs);
            Assert.Equal(4096 * 1024, Writer.RawStream.Length);
            var DefaultReader = new AfsReader(Writer.RawStream);
            Assert.Equal("NYAAFS", DefaultReader.VolumeName);
            Assert.Equal("a", Encoding.ASCII.GetString(DefaultReader.Read("/a.txt")));
        }

        [Fact]
        public void Writer_SplitsDirectRunsAcrossGroups()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 16L * 1024 * 1024;
            Fs.SetFilesystemOption("afs", "name", "SPLITAFS");
            byte[] Content = Pattern(6400000, 29, 17);
            Fs.Fs.Root.Items.Add(new FsFile("big.dat", 0, 0, 0x1A4, Content));
            var Writer = new AfsWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.Equal(16 * 1024 * 1024, Image.Length);
            var Reader = new AfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(16384, Reader.TotalBlocks);
            Assert.Equal(Reader.UsedBlocks, Reader.BitmapUsedBlocks);
            Assert.Equal(Content, Reader.Read("/big.dat"));
            long InodeBlock = FindOnlyRootFileInode(Image, out var Sb);
            var Inode = ReadInode(Image, Sb.BlockSize, InodeBlock);
            int Runs = Inode.Data.Direct.Count(R => R.Len > 0);
            Assert.True(Runs >= 2, "file should span at least two direct runs across groups");
            Assert.Equal(6250, Inode.Data.MaxDirectRange);
        }

        [Fact]
        public void Writer_LargeVolumeUsesGroup8SpecialInodes()
        {
            var Fs = new LinuxFilesystem();
            Fs.SetFilesystemOption("afs", "name", "LARGEAFS");
            Fs.SetFilesystemOption("afs", "blocks", "65540");
            Fs.Fs.Root.Items.Add(new FsFile("small.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("large volume\n")));
            var Writer = new AfsWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.Equal(65540 * 1024, Image.Length);
            Assert.True(AfsSuperBlock.TryRead(Image, out var Sb));
            Assert.Equal(8, Sb.RootDir.Group);
            Assert.Equal(0, Sb.RootDir.Start);
            Assert.Equal(8, Sb.IndexDir.Group);
            Assert.Equal(1, Sb.IndexDir.Start);
            Assert.Equal(8, Sb.DeletedFiles.Group);
            Assert.Equal(2, Sb.DeletedFiles.Start);
            var Reader = new AfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(65540, Reader.TotalBlocks);
            Assert.Equal("large volume\n",
                Encoding.ASCII.GetString(Reader.Read("/small.txt")));
            Assert.Equal(Reader.UsedBlocks, Reader.BitmapUsedBlocks);
        }

        [Fact]
        public void Writer_RejectsInvalidInput()
        {
            var Plugin = new AfsFilesystemPlugin();

            Func<LinuxFilesystem, bool> Check = Fs => Plugin.CheckFilesystem(Fs);

            var Char = new LinuxFilesystem();
            Char.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Char("c", 0, 0, 0x1B0));
            Assert.False(Check(Char));

            var Block = new LinuxFilesystem();
            Block.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Block("b", 0, 0, 0x1B0));
            Assert.False(Check(Block));

            var Sock = new LinuxFilesystem();
            Sock.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Socket("s", 0, 0, 0x1C0));
            Assert.False(Check(Sock));

            foreach (string BadName in new[] { "", ".", "..", new string('a', 256) })
            {
                var Bad = new LinuxFilesystem();
                Bad.Fs.Root.Items.Add(new FsFile(BadName, 0, 0, 0x1A4, new byte[] { 1 }));
                Assert.False(Check(Bad));
            }

            var Dup = new LinuxFilesystem();
            Dup.Fs.Root.Items.Add(new FsFile("same.txt", 0, 0, 0x1A4, new byte[] { 1 }));
            Dup.Fs.Root.Items.Add(new FsFile("same.txt", 0, 0, 0x1A4, new byte[] { 2 }));
            Assert.False(Check(Dup));

            var CaseDiff = new LinuxFilesystem();
            CaseDiff.Fs.Root.Items.Add(new FsFile("case.txt", 0, 0, 0x1A4, new byte[] { 1 }));
            CaseDiff.Fs.Root.Items.Add(new FsFile("CASE.txt", 0, 0, 0x1A4, new byte[] { 2 }));
            Assert.True(Check(CaseDiff));

            foreach (string BadXattr in new[] { "", "bad\0name", new string('x', 256) })
            {
                var Bad = new LinuxFilesystem();
                var File = new FsFile("a.txt", 0, 0, 0x1A4, new byte[] { 1 });
                File.Xattrs[BadXattr] = new byte[] { 2 };
                Bad.Fs.Root.Items.Add(File);
                Assert.False(Check(Bad));
            }

            var BigOwner = new LinuxFilesystem();
            BigOwner.Fs.Root.Items.Add(new FsFile("a.txt",
                (uint)Int32.MaxValue + 1u, 0, 0x1A4, new byte[] { 1 }));
            Assert.False(Check(BigOwner));

            foreach (string BadBlocks in new[] { "2999", "98305", "abc" })
            {
                var Bad = new LinuxFilesystem();
                Bad.SetFilesystemOption("afs", "blocks", BadBlocks);
                Bad.Fs.Root.Items.Add(new FsFile("a.txt", 0, 0, 0x1A4, new byte[] { 1 }));
                Assert.False(Check(Bad));
            }

            foreach (long BadSize in new[]
            {
                1024L, 2999L * 1024, 3000L * 1024 + 1, 98305L * 1024
            })
            {
                var Bad = new LinuxFilesystem();
                Bad.FsSize = BadSize;
                Bad.Fs.Root.Items.Add(new FsFile("a.txt", 0, 0, 0x1A4, new byte[] { 1 }));
                Assert.False(Check(Bad));
            }

            var TooSmall = new LinuxFilesystem();
            TooSmall.FsSize = 3000L * 1024;
            TooSmall.Fs.Root.Items.Add(new FsFile("big.bin", 0, 0, 0x1A4,
                new byte[1024 * 1024]));
            Assert.False(Check(TooSmall));

            var TooLongName = new LinuxFilesystem();
            TooLongName.SetFilesystemOption("afs", "name", new string('n', 32));
            TooLongName.Fs.Root.Items.Add(new FsFile("a.txt", 0, 0, 0x1A4, new byte[] { 1 }));
            Assert.False(Check(TooLongName));

            var Deep = new LinuxFilesystem();
            FsDir Top = new FsDir("d0", 0, 0, 0x1ED);
            FsDir Cur = Top;
            for (int I = 1; I <= 65; I++)
            {
                var Child = new FsDir("d" + I, 0, 0, 0x1ED);
                Cur.Items.Add(Child);
                Cur = Child;
            }
            Cur.Items.Add(new FsFile("d65/leaf.txt", 0, 0, 0x1A4, new byte[] { 1 }));
            Deep.Fs.Root.Items.Add(Top);
            Assert.False(Check(Deep));

            var BadWrite = new LinuxFilesystem();
            BadWrite.Fs.Root.Items.Add(new FsFile("bad.bin", 0, 0, 0x1A4,
                Array.Empty<byte>()));
            // Empty files are allowed; use an unsupported item for WriteFs failure.
            Assert.True(Check(BadWrite));
            var Unsupported = new LinuxFilesystem();
            Unsupported.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Char("c", 0, 0, 0x1B0));
            var Writer = new AfsWriter();
            Assert.Throws<InvalidOperationException>(() => Writer.WriteFs(Unsupported));
        }

        [Fact]
        public void Reader_SupportsLegacyAndBigEndianSuperblocks()
        {
            byte[] Blank = GzFixture("afs-blank.img.gz");

            byte[] Legacy = (byte[])Blank.Clone();
            Array.Copy(Legacy, 1024, Legacy, 0, 1024);
            Array.Clear(Legacy, 1024, 1024);
            Assert.True(AfsReader.IsAfs(Legacy));
            Assert.True(AfsSuperBlock.TryRead(Legacy, out var LegacySb));
            Assert.Equal(0, LegacySb.SuperBlockOffset);
            Assert.False(LegacySb.BigEndian);
            var LegacyReader = new AfsReader(Legacy);
            Assert.Equal(0, LegacyReader.SuperBlockOffset);
            Assert.Equal(1, LegacyReader.BitmapStart);
            Assert.Equal("BLANKAFS", LegacyReader.VolumeName);
            Assert.True(LegacyReader.IsComplete);
            Assert.True(LegacyReader.TryGetRootFsItem(out _, out _, out uint LegacyMode));
            Assert.Equal(0x1FFu, LegacyMode);

            byte[] Big = (byte[])Blank.Clone();
            Assert.True(AfsSuperBlock.TryRead(Blank, out var Sb));
            Sb.ByteOrder = 1;
            byte[] SbBlock = new byte[1024];
            Sb.Write(SbBlock, true);
            Array.Copy(SbBlock, 0, Big, 1024, 1024);
            foreach (int Block in new[] { 2083, 2084, 2085 })
            {
                byte[] Raw = new byte[1024];
                Array.Copy(Blank, Block * 1024, Raw, 0, 1024);
                var Inode = AfsInode.Parse(Raw, 1024, false);
                Assert.NotNull(Inode);
                byte[] Be = new byte[1024];
                Inode.Write(Be, 1024, true);
                Array.Copy(Be, 0, Big, Block * 1024, 1024);
            }
            byte[] Bitmap = new byte[1024];
            Array.Copy(Blank, 34 * 1024, Bitmap, 0, 1024);
            for (int I = 0; I < 1024; I += 4)
            {
                uint Word = AfsFormat.ReadU32(Bitmap, I, false);
                AfsFormat.WriteU32(Big, 34 * 1024 + I, Word, true);
            }
            Assert.True(AfsReader.IsAfs(Big));
            Assert.True(AfsSuperBlock.TryRead(Big, out var BeSb));
            Assert.True(BeSb.BigEndian);
            var BeReader = new AfsReader(Big);
            Assert.True(BeReader.IsComplete);
            Assert.True(BeReader.BigEndianOrder);
            Assert.Equal("BLANKAFS", BeReader.VolumeName);
            Assert.Equal(2086, BeReader.BitmapUsedBlocks);
            Assert.True(BeReader.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0u, U);
            Assert.Equal(0u, G);
            Assert.Equal(0x1FFu, M);
        }

        [Fact]
        public void Plugin_LoadsAndStoresViaPipeline()
        {
            string Input = Path.Combine(Path.GetTempPath(), "nyafs_afs_input.afs");
            string Output = Path.Combine(Path.GetTempPath(), "nyafs_afs_output.afs");
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            try
            {
                var Fs = new LinuxFilesystem();
                Fs.SetFilesystemOption("afs", "name", "PIPEAFS");
                Fs.Fs.Root.Xattrs["user.root"] = Encoding.UTF8.GetBytes("root-pipe");
                var FileItem = new FsFile("file.txt", 5, 6, 0x1A4,
                    Encoding.UTF8.GetBytes("pipeline file\n"));
                FileItem.Xattrs["user.tag"] = Encoding.ASCII.GetBytes("pipe");
                Fs.Fs.Root.Items.Add(FileItem);
                var Dir = new FsDir("dir", 0, 0, 0x1ED);
                Dir.Items.Add(new FsFile("dir/inner.txt", 0, 0, 0x1A4,
                    Encoding.ASCII.GetBytes("inner\n")));
                Fs.Fs.Root.Items.Add(Dir);
                Fs.Fs.Root.Items.Add(new FsLink("sym", 0, 0, 0x1FF, "dir/inner.txt"));
                var Writer = new AfsWriter();
                Assert.True(Writer.CheckFilesystem(Fs));
                Writer.WriteFs(Fs);
                File.WriteAllBytes(Input, Writer.RawStream);

                var Parser = new NyaFs.Processor.Scripting.ScriptParser(
                    new NyaFs.Processor.Scripting.ScriptBaseAll());
                var Proc = new NyaFs.Processor.ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new AfsFilesystemPlugin());
                Proc.Process(Parser.ParseScript("load-afs", new[]
                {
                    "load \"" + Input + "\""
                }));
                var Loaded = Proc.GetFs();
                Assert.NotNull(Loaded);
                Assert.True(Loaded.Loaded);
                Assert.Equal("afs", Loaded.FilesystemFormat);
                Assert.Equal(3, Loaded.Fs.Root.Items.Count);
                var LoadedFile = (FsFile)Loaded.Fs.Root.Items.Single(
                    I => I.ShortFilename == "file.txt");
                Assert.Equal("pipeline file\n", Encoding.UTF8.GetString(LoadedFile.Content));
                Assert.Equal(5u, LoadedFile.User);
                Assert.Equal(6u, LoadedFile.Group);
                Assert.Equal("pipe", Encoding.ASCII.GetString(LoadedFile.Xattrs["user.tag"]));
                Assert.Equal("root-pipe", Encoding.ASCII.GetString(Loaded.Fs.Root.Xattrs["user.root"]));

                Loaded.SetFilesystemOption("afs", "name", "STOREDAFS");
                Loaded.FsSize = 8192L * 1024;
                Proc.Process(Parser.ParseScript("store-afs", new[]
                {
                    "set ramfs afs.name STOREDAFS",
                    "set ramfs afs.blocks 8192",
                    "store \"" + Output + "\" ramfs afs"
                }));
                Assert.True(File.Exists(Output));
                byte[] Stored = File.ReadAllBytes(Output);
                Assert.Equal(8192 * 1024, Stored.Length);
                var Reader = new AfsReader(Stored);
                Assert.True(Reader.IsComplete);
                Assert.Equal("STOREDAFS", Reader.VolumeName);
                Assert.Equal(3, Reader.ReadDir("/").Length);
                Assert.Equal("pipeline file\n", Encoding.UTF8.GetString(Reader.Read("/file.txt")));
                Assert.Equal("inner\n", Encoding.UTF8.GetString(Reader.Read("/dir/inner.txt")));
                Assert.Equal("dir/inner.txt", Reader.ReadLink("/sym"));
                Assert.Equal("pipe",
                    Encoding.ASCII.GetString(Reader.ReadDir("/").Single(
                        E => E.ShortName == "file.txt").Xattrs["user.tag"]));
                Assert.Equal("root-pipe", Encoding.ASCII.GetString(
                    Reader.GetRootXattrs()["user.root"]));
            }
            finally
            {
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
                if (File.Exists(Input))
                    File.Delete(Input);
                if (File.Exists(Output))
                    File.Delete(Output);
            }
        }

        [Fact]
        public void Reader_RejectsInvalidImages()
        {
            Assert.False(AfsReader.IsAfs(null));
            Assert.False(AfsReader.IsAfs(Array.Empty<byte>()));
            Assert.False(AfsReader.IsAfs(new byte[4096]));
            Assert.False(AfsReader.IsAfs(Encoding.ASCII.GetBytes("not a filesystem")));
            Assert.Throws<InvalidOperationException>(() => new AfsReader(new byte[4096]));

            byte[] Blank = GzFixture("afs-blank.img.gz");
            byte[] BadMagic = (byte[])Blank.Clone();
            AfsFormat.WriteU32(BadMagic, 1024 + 32, 0);
            Assert.False(AfsReader.IsAfs(BadMagic));

            byte[] BadMagic2 = (byte[])Blank.Clone();
            AfsFormat.WriteU32(BadMagic2, 1024 + 68, 0);
            Assert.False(AfsReader.IsAfs(BadMagic2));

            byte[] BadShift = (byte[])Blank.Clone();
            AfsFormat.WriteU32(BadShift, 1024 + 44, 9);
            Assert.False(AfsReader.IsAfs(BadShift));

            byte[] Truncated = Blank.Take(Blank.Length - 1024).ToArray();
            Assert.False(AfsReader.IsAfs(Truncated));

            byte[] BadRoot = (byte[])Blank.Clone();
            AfsFormat.WriteU32(BadRoot, 2083 * 1024, 0);
            Assert.True(AfsReader.IsAfs(BadRoot));
            var BadRootReader = new AfsReader(BadRoot);
            Assert.False(BadRootReader.IsComplete);
            Assert.Empty(BadRootReader.ReadDir("/"));
        }
    }
}
