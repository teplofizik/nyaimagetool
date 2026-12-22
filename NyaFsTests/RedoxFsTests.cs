using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAncientFs;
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
    public class RedoxFsTests
    {
        private static byte[] Fixture(string Name)
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "redoxfs", Name);
            Assert.True(System.IO.File.Exists(Path), "Missing fixture " + Path);
            using var Stream = System.IO.File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static byte[] Pattern(int Length, int Mul = 37, int Add = 11) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * Mul + Add) & 0xFF)).ToArray();

        private static readonly byte[] FixedUuid = new byte[]
        {
            0x00, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77,
            0x88, 0x99, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF
        };

        private static readonly DateTime RootTime = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        private static readonly DateTime HelloTime = new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc);

        private static uint U32(byte[] Data, int Offset) =>
            (uint)Data[Offset] | ((uint)Data[Offset + 1] << 8) |
            ((uint)Data[Offset + 2] << 16) | ((uint)Data[Offset + 3] << 24);

        private static ulong U64(byte[] Data, int Offset) =>
            (ulong)U32(Data, Offset) | ((ulong)U32(Data, Offset + 4) << 32);

        private static byte[] Block(byte[] Data, ulong BlockIndex)
        {
            int Off = checked((int)BlockIndex * 4096);
            byte[] Result = new byte[4096];
            Buffer.BlockCopy(Data, Off, Result, 0, 4096);
            return Result;
        }

        private static uint TreeIndex(ulong PtrAddr) => (uint)(PtrAddr >> 8);

        private static ulong RootTreeBlock(byte[] Data)
        {
            // Fixture helper: the highest valid header is at block 1 (generation 1).
            return TreeIndex(U64(Data, 4096 + 48));
        }

        private static uint NodeBlockIndex(byte[] Data, uint TreeId)
        {
            byte[] L3 = Block(Data, RootTreeBlock(Data));
            ulong L2Idx = TreeIndex(U64(L3, 0));
            byte[] L2 = Block(Data, L2Idx);
            ulong L1Idx = TreeIndex(U64(L2, 0));
            byte[] L1 = Block(Data, L1Idx);
            ulong L0Idx = TreeIndex(U64(L1, 0));
            byte[] L0 = Block(Data, L0Idx);
            uint I0 = TreeId & 0xFF;
            return TreeIndex(U64(L0, checked((int)I0 * 16)));
        }

        private static byte[] NodeBlock(byte[] Data, uint TreeId) =>
            Block(Data, NodeBlockIndex(Data, TreeId));

        private static uint FindDirListBlock(byte[] Data, uint DirTreeId)
        {
            byte[] Node = NodeBlock(Data, DirTreeId);
            return TreeIndex(U64(Node, 144));
        }

        private static uint FindChildNodeId(byte[] Data, uint DirTreeId, string Name)
        {
            byte[] Dir = Block(Data, FindDirListBlock(Data, DirTreeId));
            int Count = Dir[4092] | (Dir[4093] << 8);
            int Pos = 0;
            byte[] Wanted = Encoding.UTF8.GetBytes(Name);
            for (int I = 0; I < Count; I++)
            {
                uint Id = U32(Dir, Pos);
                int Len = Dir[Pos + 4];
                if (Len == Wanted.Length && Dir.AsSpan(Pos + 5, Len).SequenceEqual(Wanted))
                    return Id;
                Pos += 5 + Len;
            }
            throw new InvalidOperationException("Directory entry not found: " + Name);
        }

        [Fact]
        public void Reader_ReadsIndependentFixture_WithInlineRecordsTreeLinksAndHardlinks()
        {
            byte[] Data = Fixture("redoxfs-sample.img.gz");
            Assert.Equal(4 * 1024 * 1024, Data.Length);
            var Plugin = new RedoxFsFilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));
            Assert.True(RedoxFsReader.IsRedoxFs(Data));
            Assert.False(RedoxFsReader.IsRedoxFs(new byte[4096]));

            var Reader = new RedoxFsReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal(4 * 1024 * 1024L, Reader.VolumeBytes);
            Assert.Equal(1024uL, Reader.TotalBlocks);
            Assert.Equal(1uL, Reader.Generation);
            Assert.Equal(FixedUuid, Reader.Uuid);
            Assert.Equal("", Reader.VolumeName);
            Assert.True(Reader.TryGetRootFsItem(out uint RootU, out uint RootG, out uint RootMode));
            Assert.Equal(10u, RootU);
            Assert.Equal(20u, RootG);
            Assert.Equal(0x1EDu, RootMode);
            Assert.Equal("redoxfs:1", Reader.GetDirectoryIdentity("/"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(11, Root.Length);
            Assert.DoesNotContain(Root, E => E.ShortName == "." || E.ShortName == "..");

            var Hello = Root.Single(E => E.ShortName == "hello.txt");
            Assert.Equal(1234u, Hello.User);
            Assert.Equal(56u, Hello.Group);
            Assert.Equal(0x1A4u, Hello.Mode); // 0644
            Assert.Equal((uint)Encoding.UTF8.GetByteCount("Hello from independent RedoxFS fixture!\n"), Hello.Size);
            Assert.Equal(HelloTime, Hello.Modified);
            Assert.Equal(HelloTime, Hello.Created);
            Assert.Equal("Hello from independent RedoxFS fixture!\n",
                Encoding.UTF8.GetString(Reader.Read("hello.txt")));

            Assert.Empty(Reader.Read("empty.bin"));
            Assert.Equal(Pattern(3967), Reader.Read("inline-max.bin"));
            Assert.Equal(Pattern(3968), Reader.Read("record-min.bin"));
            Assert.Equal(Pattern(300000), Reader.Read("big.bin"));
            Assert.Equal("latin1/utf8\n", Encoding.UTF8.GetString(Reader.Read("caf\u00E9.txt")));
            Assert.Equal("sub/nested.txt", Reader.ReadLink("link"));
            Assert.Equal("nested\n", Encoding.UTF8.GetString(Reader.Read("sub/nested.txt")));
            Assert.Equal(Enumerable.Range(0, 768).Select(I => (byte)(I & 0xFF)).ToArray(),
                Reader.Read("sub/deep/deep.bin"));
            var Sub = Reader.ReadDir("/sub");
            Assert.Equal(2, Sub.Length);
            Assert.Contains(Sub, E => E.ShortName == "nested.txt");
            Assert.Contains(Sub, E => E.ShortName == "deep" && E.NodeType == FilesystemItemType.Directory);
            Assert.Equal("redoxfs:1", Reader.GetDirectoryIdentity("/"));
            Assert.NotEqual("redoxfs:1", Reader.GetDirectoryIdentity("/sub"));

            var Many = Reader.ReadDir("many");
            Assert.Equal(80, Many.Length);
            for (int I = 0; I < 80; I += 13)
            {
                string Name = "many/" + "long-name-" + I.ToString("D3") + "-" + new string('x', 70);
                Assert.Equal(new byte[] { (byte)I }, Reader.Read(Name));
            }
            string LastName = "many/long-name-079-" + new string('x', 70);
            Assert.Equal(new byte[] { 79 }, Reader.Read(LastName));

            var Hard1 = Root.Single(E => E.ShortName == "hard1.txt");
            var Hard2 = Root.Single(E => E.ShortName == "hard2.txt");
            Assert.Equal(Hard1.InodeId, Hard2.InodeId);
            Assert.Equal(2u, Hard1.LinkCount);
            Assert.Equal(2u, Hard2.LinkCount);
            Assert.Equal("hardlink content\n", Encoding.UTF8.GetString(Reader.Read("hard1.txt")));
            Assert.Equal("hardlink content\n", Encoding.UTF8.GetString(Reader.Read("hard2.txt")));
            Assert.Null(Reader.Read("sub"));
            Assert.Null(Reader.ReadLink("hello.txt"));
            Assert.Null(Reader.ReadDevice("hello.txt"));
            Assert.True(Reader.IsComplete);

            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Data).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            var ImpHello = (FFile)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "hello.txt");
            Assert.Equal("Hello from independent RedoxFS fixture!\n", Encoding.UTF8.GetString(ImpHello.Content));
            Assert.Equal(1234u, ImpHello.User);
            Assert.Equal(56u, ImpHello.Group);
            Assert.Equal(new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc), ImpHello.Modified);
            var ImpHard1 = Imported.Fs.Root.Items.Single(I => I.ShortFilename == "hard1.txt");
            var ImpHard2 = Imported.Fs.Root.Items.Single(I => I.ShortFilename == "hard2.txt");
            Assert.NotNull(ImpHard1.HardlinkId);
            Assert.Equal(ImpHard1.HardlinkId, ImpHard2.HardlinkId);
            Assert.Equal("hardlink content\n", Encoding.UTF8.GetString(((FFile)ImpHard2).Content));
        }

        [Fact]
        public void Reader_ReadsOfficialRedoxFsArFixture_WithCompressedRecordsAndHTree()
        {
            byte[] Data = Fixture("redoxfs-real.img.gz");
            Assert.Equal(4 * 1024 * 1024, Data.Length);
            var Plugin = new RedoxFsFilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));
            var Reader = new RedoxFsReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal(4 * 1024 * 1024L, Reader.VolumeBytes);
            Assert.Equal(1024uL, Reader.TotalBlocks);
            Assert.True(Reader.Generation >= 1);
            Assert.Equal(16, Reader.Uuid.Length);
            Assert.True(Reader.TryGetRootFsItem(out uint RootU, out uint RootG, out uint RootMode));
            Assert.Equal(0u, RootU);
            Assert.Equal(0u, RootG);
            Assert.Equal(0x1EDu, RootMode);

            var Root = Reader.ReadDir("/");
            Assert.Equal(9, Root.Length);
            var Names = Root.Select(E => E.ShortName).OrderBy(N => N, StringComparer.Ordinal).ToArray();
            Assert.Equal(new[]
            {
                "big.bin", "caf\u00E9.txt", "empty.bin", "hello.txt",
                "inline-max.bin", "link", "longdir", "record-min.bin", "sub"
            }, Names);
            Assert.Equal("Hello from official RedoxFS fixture!\n",
                Encoding.UTF8.GetString(Reader.Read("hello.txt")));
            Assert.Empty(Reader.Read("empty.bin"));
            var BigPattern = RepeatBytes(Enumerable.Range(0, 256).Select(I => (byte)I).ToArray(), 1172);
            Assert.Equal(300032, BigPattern.Length);
            Assert.Equal(BigPattern, Reader.Read("big.bin"));
            Assert.Equal(Pattern(3967), Reader.Read("inline-max.bin"));
            Assert.Equal(Pattern(3968), Reader.Read("record-min.bin"));
            Assert.Equal("latin1/utf8\n", Encoding.UTF8.GetString(Reader.Read("caf\u00E9.txt")));
            Assert.Equal("nested\n", Encoding.UTF8.GetString(Reader.Read("sub/nested.txt")));
            Assert.Equal("sub/nested.txt", Reader.ReadLink("link"));
            var LongDir = Reader.ReadDir("longdir");
            Assert.Equal(80, LongDir.Length);
            string FirstLong = "longdir/long-name-000-" + new string('x', 60);
            string LastLong = "longdir/long-name-079-" + new string('x', 60);
            Assert.Equal(new byte[] { 0 }, Reader.Read(FirstLong));
            Assert.Equal(new byte[] { 79 }, Reader.Read(LastLong));
            Assert.Equal(new byte[] { 42 }, Reader.Read("longdir/long-name-042-" + new string('x', 60)));
            Assert.True(Reader.IsComplete);
        }

        private static byte[] RepeatBytes(byte[] Pattern, int Times)
        {
            byte[] Result = new byte[Pattern.Length * Times];
            for (int I = 0; I < Times; I++)
                Buffer.BlockCopy(Pattern, 0, Result, I * Pattern.Length, Pattern.Length);
            return Result;
        }

        private static LinuxFilesystem WriterTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 4L * 1024 * 1024;
            Fs.SetFilesystemOption("redoxfs", "uuid", "00112233-4455-6677-8899-aabbccddeeff");
            Fs.Fs.Root.User = 1;
            Fs.Fs.Root.Group = 2;
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Modified = RootTime;

            var Hello = new FFile("hello.txt", 123, 456, 0x1A4, Encoding.UTF8.GetBytes("hello redoxfs\n"));
            Hello.Modified = HelloTime;
            Fs.Fs.Root.Items.Add(Hello);
            Fs.Fs.Root.Items.Add(new FFile("empty.bin", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("inline-max.bin", 0, 0, 0x1A4, Pattern(3967)));
            Fs.Fs.Root.Items.Add(new FFile("record-min.bin", 0, 0, 0x1A4, Pattern(3968)));
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, Pattern(300000)));
            Fs.Fs.Root.Items.Add(new FFile("caf\u00E9.txt", 0, 0, 0x1A4, Encoding.UTF8.GetBytes("utf8\n")));
            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "sub/nested.txt"));
            var Sub = new FDir("sub", 3, 4, 0x1ED);
            Sub.Items.Add(new FFile("sub/nested.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("nested\n")));
            var Deep = new FDir("sub/deep", 0, 0, 0x1ED);
            Deep.Items.Add(new FFile("sub/deep/deep.bin", 0, 0, 0x1A4, Pattern(1000, 13, 5)));
            Sub.Items.Add(Deep);
            Fs.Fs.Root.Items.Add(Sub);
            var Many = new FDir("many", 0, 0, 0x1ED);
            for (int I = 0; I < 80; I++)
                Many.Items.Add(new FFile("many/long-name-" + I.ToString("D3") + "-" + new string('x', 70),
                    0, 0, 0x1A4, new byte[] { (byte)I }));
            Fs.Fs.Root.Items.Add(Many);
            Fs.Fs.Root.Items.Add(new FFile("hard1.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("hardlink\n")) { HardlinkId = 42 });
            Fs.Fs.Root.Items.Add(new FFile("hard2.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("ignored\n")) { HardlinkId = 42 });
            return Fs;
        }

        [Fact]
        public void Writer_RoundtripsFullTree_WithHTreeInlineRecordsSymlinksAndHardlinks()
        {
            var Fs = WriterTree();
            var Plugin = new RedoxFsFilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.Equal(4 * 1024 * 1024, Image.Length);
            Assert.True(RedoxFsReader.IsRedoxFs(Image));
            Assert.True(Plugin.DetectFilesystem(new ImageData(Image)));

            var Reader = new RedoxFsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(4 * 1024 * 1024L, Reader.VolumeBytes);
            Assert.Equal(1024uL, Reader.TotalBlocks);
            Assert.Equal(FixedUuid, Reader.Uuid);
            Assert.True(Reader.TryGetRootFsItem(out uint RootU, out uint RootG, out uint RootMode));
            Assert.Equal(1u, RootU);
            Assert.Equal(2u, RootG);
            Assert.Equal(0x1EDu, RootMode);
            var Root = Reader.ReadDir("/");
            Assert.Equal(11, Root.Length);
            var Hello = Root.Single(E => E.ShortName == "hello.txt");
            Assert.Equal(123u, Hello.User);
            Assert.Equal(456u, Hello.Group);
            Assert.Equal(0x1A4u, Hello.Mode);
            Assert.Equal(HelloTime, Hello.Modified);
            Assert.Equal("hello redoxfs\n", Encoding.UTF8.GetString(Reader.Read("hello.txt")));
            Assert.Empty(Reader.Read("empty.bin"));
            Assert.Equal(Pattern(3967), Reader.Read("inline-max.bin"));
            Assert.Equal(Pattern(3968), Reader.Read("record-min.bin"));
            Assert.Equal(Pattern(300000), Reader.Read("big.bin"));
            Assert.Equal("utf8\n", Encoding.UTF8.GetString(Reader.Read("caf\u00E9.txt")));
            Assert.Equal("sub/nested.txt", Reader.ReadLink("link"));
            Assert.Equal("nested\n", Encoding.UTF8.GetString(Reader.Read("sub/nested.txt")));
            Assert.Equal(Pattern(1000, 13, 5), Reader.Read("sub/deep/deep.bin"));
            Assert.Equal(80, Reader.ReadDir("many").Length);
            for (int I = 0; I < 80; I += 17)
            {
                string Name = "many/long-name-" + I.ToString("D3") + "-" + new string('x', 70);
                Assert.Equal(new byte[] { (byte)I }, Reader.Read(Name));
            }
            Assert.Equal(new byte[] { 79 }, Reader.Read("many/long-name-079-" + new string('x', 70)));
            var Hard1 = Root.Single(E => E.ShortName == "hard1.txt");
            var Hard2 = Root.Single(E => E.ShortName == "hard2.txt");
            Assert.Equal(Hard1.InodeId, Hard2.InodeId);
            Assert.Equal(2u, Hard1.LinkCount);
            Assert.Equal("hardlink\n", Encoding.UTF8.GetString(Reader.Read("hard1.txt")));
            Assert.Equal("hardlink\n", Encoding.UTF8.GetString(Reader.Read("hard2.txt")));
            Assert.True(Reader.IsComplete);

            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(Pattern(300000),
                ((FFile)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "big.bin")).Content);
            var ImpHard1 = Imported.Fs.Root.Items.Single(I => I.ShortFilename == "hard1.txt");
            var ImpHard2 = Imported.Fs.Root.Items.Single(I => I.ShortFilename == "hard2.txt");
            Assert.NotNull(ImpHard1.HardlinkId);
            Assert.Equal(ImpHard1.HardlinkId, ImpHard2.HardlinkId);
        }

        [Fact]
        public void Writer_SupportsLargeFileAcrossLevel1RecordTable()
        {
            const int Length = 128 * 131072 + 1;
            byte[] Content = new byte[Length];
            for (int I = 0; I < Length; I++)
                Content[I] = (byte)((I * 37 + 11) & 0xFF);
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FFile("huge.bin", 0, 0, 0x1A4, Content));
            var Plugin = new RedoxFsFilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.True(Image.Length >= 20 * 1024 * 1024);
            var Reader = new RedoxFsReader(Image);
            Assert.True(Reader.IsComplete);
            byte[] Read = Reader.Read("huge.bin");
            Assert.Equal(Length, Read.Length);
            Assert.Equal(Content, Read);
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Writer_Options_AutoSize_ExplicitBlocks_EmptyVolume_AndCaseSensitiveNames()
        {
            var Plugin = new RedoxFsFilesystemPlugin();

            // Auto sizing produces at least 4 MiB aligned to 4 MiB.
            var Auto = new LinuxFilesystem();
            Auto.Fs.Root.Items.Add(new FFile("auto.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("auto\n")));
            Assert.True(Plugin.CheckFilesystem(Auto));
            var AutoWriter = Plugin.GetFilesystemWriter(Auto);
            AutoWriter.WriteFs(Auto);
            Assert.True(AutoWriter.RawStream.Length >= 4 * 1024 * 1024);
            Assert.Equal(0, AutoWriter.RawStream.Length % (4 * 1024 * 1024));
            var AutoReader = new RedoxFsReader(AutoWriter.RawStream);
            Assert.Equal("auto\n", Encoding.ASCII.GetString(AutoReader.Read("auto.txt")));
            Assert.Equal(16, AutoReader.Uuid.Length);

            // Explicit block count and deterministic UUID.
            var Explicit = new LinuxFilesystem();
            Explicit.SetFilesystemOption("redoxfs", "blocks", "2048");
            Explicit.SetFilesystemOption("redoxfs", "uuid", "ffeeddccbbaa99887766554433221100");
            Explicit.Fs.Root.Items.Add(new FFile("x.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("x\n")));
            Assert.True(Plugin.CheckFilesystem(Explicit));
            var ExplicitWriter = Plugin.GetFilesystemWriter(Explicit);
            ExplicitWriter.WriteFs(Explicit);
            Assert.Equal(8 * 1024 * 1024, ExplicitWriter.RawStream.Length);
            var ExpReader = new RedoxFsReader(ExplicitWriter.RawStream);
            Assert.Equal(2048uL, ExpReader.TotalBlocks);
            Assert.Equal("x\n", Encoding.ASCII.GetString(ExpReader.Read("x.txt")));
            Assert.Equal(new byte[] { 0xFF, 0xEE, 0xDD, 0xCC, 0xBB, 0xAA, 0x99, 0x88,
                0x77, 0x66, 0x55, 0x44, 0x33, 0x22, 0x11, 0x00 }, ExpReader.Uuid);

            // Empty volume.
            var Empty = new LinuxFilesystem();
            Empty.FsSize = 4L * 1024 * 1024;
            Assert.True(Plugin.CheckFilesystem(Empty));
            var EmptyWriter = Plugin.GetFilesystemWriter(Empty);
            EmptyWriter.WriteFs(Empty);
            var EmptyReader = new RedoxFsReader(EmptyWriter.RawStream);
            Assert.Empty(EmptyReader.ReadDir("/"));
            Assert.True(EmptyReader.IsComplete);

            // RedoxFS is case-sensitive: names differing only by case are distinct files.
            var Case = new LinuxFilesystem();
            Case.FsSize = 4L * 1024 * 1024;
            Case.Fs.Root.Items.Add(new FFile("Readme.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("upper\n")));
            Case.Fs.Root.Items.Add(new FFile("README.TXT", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("other\n")));
            Assert.True(Plugin.CheckFilesystem(Case));
            var CaseWriter = Plugin.GetFilesystemWriter(Case);
            CaseWriter.WriteFs(Case);
            var CaseReader = new RedoxFsReader(CaseWriter.RawStream);
            Assert.Equal("upper\n", Encoding.ASCII.GetString(CaseReader.Read("Readme.txt")));
            Assert.Equal("other\n", Encoding.ASCII.GetString(CaseReader.Read("README.TXT")));
        }

        [Fact]
        public void Writer_RejectsInvalidInputNamesTypesUuidAndSizes()
        {
            var Plugin = new RedoxFsFilesystemPlugin();
            LinuxFilesystem Fs;

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.Fs.Root.Items.Add(new FFile("same", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("same", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Plugin.CheckFilesystem(Fs));

            foreach (string Bad in new[] { "bad:name", ".", "..", "bad\0name" })
            {
                Fs = new LinuxFilesystem();
                Fs.FsSize = 4 * 1024 * 1024;
                Fs.Fs.Root.Items.Add(new FFile(Bad, 0, 0, 0x1A4, Array.Empty<byte>()));
                Assert.False(Plugin.CheckFilesystem(Fs));
            }

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.Fs.Root.Items.Add(new FFile(new string('a', 253), 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Plugin.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Char("dev", 0, 0, 0x1A4));
            Assert.False(Plugin.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Fifo("pipe", 0, 0, 0x1A4));
            Assert.False(Plugin.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, ""));
            Assert.False(Plugin.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, new string('t', 512 * 1024 + 1)));
            Assert.False(Plugin.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.SetFilesystemOption("redoxfs", "uuid", "not-a-uuid");
            Assert.False(Plugin.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 1001;
            Assert.False(Plugin.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 512 * 1024;
            Fs.Fs.Root.Items.Add(new FFile("x", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Plugin.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.SetFilesystemOption("redoxfs", "blocks", "100");
            Fs.Fs.Root.Items.Add(new FFile("x", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Plugin.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.SetFilesystemOption("redoxfs", "blocks", "-5");
            Assert.False(Plugin.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.SetFilesystemOption("redoxfs", "blocks", "abc");
            Assert.False(Plugin.CheckFilesystem(Fs));
        }

        [Fact]
        public void Reader_HandlesHeaderFallback_InvalidImagesAndCorruptStructures()
        {
            byte[] Good = Fixture("redoxfs-sample.img.gz");
            Assert.Throws<InvalidOperationException>(() => new RedoxFsReader(Array.Empty<byte>()));
            Assert.Throws<InvalidOperationException>(() => new RedoxFsReader(new byte[8192]));
            Assert.False(RedoxFsReader.IsRedoxFs(new byte[4096]));

            // Corrupt the newest header copy (block 1, generation 1): header 0 still yields the same tree.
            byte[] OldHeader = (byte[])Good.Clone();
            OldHeader[4096 + 4088] ^= 0x5A;
            Assert.True(RedoxFsReader.IsRedoxFs(OldHeader));
            var Fallback = new RedoxFsReader(OldHeader);
            Assert.Equal(0uL, Fallback.Generation);
            Assert.Equal("Hello from independent RedoxFS fixture!\n",
                Encoding.UTF8.GetString(Fallback.Read("hello.txt")));

            // Both headers invalid: the image is no longer recognized.
            byte[] NoHeaders = (byte[])Good.Clone();
            NoHeaders[4088] ^= 0x5A;
            NoHeaders[4096 + 4088] ^= 0x5A;
            Assert.False(RedoxFsReader.IsRedoxFs(NoHeaders));
            Assert.Throws<InvalidOperationException>(() => new RedoxFsReader(NoHeaders));

            // Truncated volume.
            byte[] Truncated = Good.Take(Good.Length - 4096).ToArray();
            Assert.False(RedoxFsReader.IsRedoxFs(Truncated));
            Assert.Throws<InvalidOperationException>(() => new RedoxFsReader(Truncated));

            // Corrupt the root DirList block (hash mismatch): constructor still succeeds, root is empty.
            byte[] DirBad = (byte[])Good.Clone();
            uint RootDirListBlock = FindDirListBlock(DirBad, 1);
            DirBad[checked((int)RootDirListBlock * 4096)] ^= 0xFF;
            var BadDirReader = new RedoxFsReader(DirBad);
            Assert.False(BadDirReader.IsComplete);
            Assert.Empty(BadDirReader.ReadDir("/"));

            // Corrupt one data record of big.bin: file read stops and reports incomplete.
            byte[] RecordBad = (byte[])Good.Clone();
            uint BigId = FindChildNodeId(RecordBad, 1, "big.bin");
            byte[] BigNode = NodeBlock(RecordBad, BigId);
            ulong RecordPtr = U64(BigNode, 128);
            uint RecordBlock = TreeIndex(RecordPtr);
            Assert.True(RecordBlock > 260);
            RecordBad[checked((int)RecordBlock * 4096)] ^= 0xFF;
            var BadRecordReader = new RedoxFsReader(RecordBad);
            Assert.True(BadRecordReader.IsComplete);
            Assert.Empty(BadRecordReader.Read("big.bin"));
            Assert.False(BadRecordReader.IsComplete);
            Assert.Equal("Hello from independent RedoxFS fixture!\n",
                Encoding.UTF8.GetString(BadRecordReader.Read("hello.txt")));

            // Corrupt the global tree root pointer block: constructor refuses the tree.
            byte[] TreeBad = (byte[])Good.Clone();
            ulong TreeBlock = RootTreeBlock(TreeBad);
            TreeBad[checked((int)TreeBlock * 4096)] ^= 0xFF;
            Assert.False(RedoxFsReader.IsRedoxFs(TreeBad));
        }

        [Fact]
        public void Pipeline_InspectsAndLoadsRedoxFs()
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new RedoxFsFilesystemPlugin());

            byte[] Data = Fixture("redoxfs-sample.img.gz");
            var Root = new ImageInspector(Proc.Plugins).Inspect("redoxfs.img", Data, "redoxfs.img");
            Assert.Equal("redoxfs", Root.Format);
            var Blob = new BaseImageBlob();
            Assert.True(new ImagePipeline(Proc.Plugins, Blob).Load(Data, "redoxfs.img"));
            var Fs = Blob.GetFilesystem();
            Assert.NotNull(Fs);
            Assert.Equal("redoxfs", Fs.FilesystemFormat);
            Assert.Equal("Hello from independent RedoxFS fixture!\n",
                Encoding.UTF8.GetString(((FFile)Fs.GetElement("hello.txt")).Content));
            Assert.Equal("sub/nested.txt", ((FLink)Fs.GetElement("link")).Target);
        }
    }
}
