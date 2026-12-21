using FsDir = NyaFs.Filesystem.Universal.Items.Dir;
using FsFile = NyaFs.Filesystem.Universal.Items.File;
using FsFifo = NyaFs.Filesystem.Universal.Items.Fifo;
using FsLink = NyaFs.Filesystem.Universal.Items.SymLink;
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
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class KfsTests
    {
        private static readonly DateTime FixedTime =
            new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc);

        private static byte[] GzFixture(string Name)
        {
            string FilePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "kfs", Name);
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

        private static FilesystemEntry Find(KfsReader Reader, string Path)
        {
            string Norm = Path.Trim('/');
            int Slash = Norm.LastIndexOf('/');
            string Dir = Slash < 0 ? "/" : "/" + Norm.Substring(0, Slash);
            string Name = Slash < 0 ? Norm : Norm.Substring(Slash + 1);
            return Reader.ReadDir(Dir).Single(E => E.ShortName == Name);
        }

        private static DateTime Unix(uint Seconds) =>
            DateTimeOffset.FromUnixTimeSeconds(Seconds).UtcDateTime;

        private static int FindTagBlock(byte[] Image, int BlockSize, int Tag,
            uint Path, int MinBlock = 1, int MaxBlock = -1)
        {
            int BufSize = BlockSize - 8;
            int Total = Image.Length / BlockSize;
            if (MaxBlock < 0)
                MaxBlock = Total - 1;
            for (int B = MinBlock; B <= MaxBlock; B++)
            {
                int O = B * BlockSize + BufSize;
                int ActualTag = Image[O + 2] | (Image[O + 3] << 8);
                uint ActualPath = (uint)(Image[O + 4] | (Image[O + 5] << 8) |
                    (Image[O + 6] << 16) | (Image[O + 7] << 24));
                if ((ActualTag == Tag) &&
                    ((ActualPath & 0x7FFFFFFF) == (Path & 0x7FFFFFFF)))
                    return B;
            }
            return -1;
        }

        private static bool HasTag(byte[] Image, int BlockSize, int Tag, uint Path) =>
            FindTagBlock(Image, BlockSize, Tag, Path) >= 0;

        private static int CountTag(byte[] Image, int BlockSize, int Tag, uint Path)
        {
            int Count = 0;
            int Total = Image.Length / BlockSize;
            for (int B = 1; B < Total; B++)
                if (FindTagBlock(Image, BlockSize, Tag, Path, B, B) >= 0)
                    Count++;
            return Count;
        }

        [Fact]
        public void Reader_ReadsIndependentFixture()
        {
            byte[] Data = GzFixture("kfs-sample.img.gz");
            Assert.Equal(1024 * 1024, Data.Length);
            Assert.True(KfsReader.IsKfs(Data));

            var Reader = new KfsReader(Data, "kfs-sample.img");
            Assert.True(Reader.IsComplete);
            Assert.True(Reader.IsClean);
            Assert.Equal(1024, Reader.BlockSizeBytes);
            Assert.Equal(1016, Reader.BufferBytes);
            Assert.Equal(11, Reader.DirectoryEntriesPerBlock);
            Assert.Equal(254, Reader.IndirectEntriesPerBlock);
            Assert.Equal(1024L, Reader.TotalBlocks);
            Assert.Equal(307L, Reader.UsedBlocks);
            Assert.Equal(716L, Reader.FreeBlocks);
            Assert.Equal(17u, Reader.QidGenerator);
            Assert.Equal(1024, Reader.SuperBlockOffset);
            Assert.True(Reader.TryGetRootFsItem(out uint RootU, out uint RootG,
                out uint RootM));
            Assert.Equal(UInt32.MaxValue, RootU);
            Assert.Equal(UInt32.MaxValue, RootG);
            Assert.Equal(0x1FFu, RootM);
            Assert.Equal("kfs:1", Reader.GetDirectoryIdentity("/"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(4, Root.Length);
            Assert.Equal(new[] { "README.TXT", "EMPTY.DAT", "BIG.BIN", "DEEP" },
                Root.Select(E => E.ShortName).ToArray());
            Assert.Equal(FilesystemItemType.File, Root[0].NodeType);
            Assert.Equal(100u, Root[0].User);
            Assert.Equal(200u, Root[0].Group);
            Assert.Equal(0x1A4u, Root[0].Mode);
            Assert.Equal(26u, Root[0].Size);
            Assert.Equal(11UL, Root[0].InodeId);
            Assert.Equal(Unix(1600000002), Root[0].Modified);
            Assert.Equal(Unix(1600000002), Root[0].Created);
            Assert.Equal("Plan 9 kfs sample volume\r\n",
                Encoding.UTF8.GetString(Reader.Read("/README.TXT")));
            Assert.Equal(0x1A0u, Root[2].Mode);
            Assert.Equal(300000u, Root[2].Size);
            Assert.Equal(FilesystemItemType.Directory, Root[3].NodeType);
            Assert.Equal(0u, Root[3].Size);
            Assert.Equal("kfs:14", Reader.GetDirectoryIdentity("/DEEP"));
            Assert.Equal("kfs:15", Reader.GetDirectoryIdentity("/DEEP/SUB"));
            Assert.Null(Reader.GetDirectoryIdentity("/README.TXT"));

            Assert.Empty(Reader.Read("/EMPTY.DAT"));
            Assert.Equal(0u, Find(Reader, "/EMPTY.DAT").Size);
            byte[] Big = Reader.Read("/BIG.BIN");
            Assert.Equal(300000, Big.Length);
            Assert.Equal("393c3c6065791b3928f83d09038cc8972d16a4acfeb5774e4a704805b245d71a",
                Sha256Hex(Big));
            Assert.Equal(Pattern(300000), Big);

            var Deep = Reader.ReadDir("/DEEP");
            Assert.Equal(new[] { "SUB", "RO.DAT" }, Deep.Select(E => E.ShortName).ToArray());
            Assert.Equal(FilesystemItemType.Directory, Deep[0].NodeType);
            Assert.Equal(10u, Deep[0].User);
            Assert.Equal(20u, Deep[0].Group);
            Assert.Equal(0x1E8u, Deep[0].Mode);
            Assert.Equal(Unix(1600000030), Deep[0].Modified);
            Assert.Equal(0x124u, Deep[1].Mode);
            Assert.Equal("read only content\n",
                Encoding.UTF8.GetString(Reader.Read("/DEEP/RO.DAT")));

            var Sub = Reader.ReadDir("/DEEP/SUB");
            Assert.Equal("NOTE.TXT", Sub.Single().ShortName);
            Assert.Equal("nested note\n",
                Encoding.UTF8.GetString(Reader.Read("/DEEP/SUB/NOTE.TXT")));
            Assert.Equal(Unix(1600000040), Sub.Single().Modified);

            Assert.Null(Reader.Read("/DEEP"));
            Assert.Null(Reader.Read("/missing"));
            Assert.Null(Reader.ReadLink("/README.TXT"));
            Assert.Null(Reader.ReadDevice("/README.TXT"));
            Assert.Empty(Reader.ReadDir("/README.TXT"));
            Assert.Empty(Reader.ReadDir("/missing"));

            var Plugin = new KfsFilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data, "kfs-sample.img")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[4096], "bad.kfs")));
        }

        private static LinuxFilesystem SampleTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.SetFilesystemOption("kfs", "bufsize", "4096");
            Fs.Fs.Root.User = UInt32.MaxValue;
            Fs.Fs.Root.Group = UInt32.MaxValue;
            Fs.Fs.Root.Mode = 0x1FF;
            Fs.Fs.Root.Modified = FixedTime;

            var Hello = new FsFile("hello.txt", 100, 200, 0x1A4,
                Encoding.UTF8.GetBytes("hello kfs\n"))
            {
                Modified = FixedTime.AddSeconds(5)
            };
            Fs.Fs.Root.Items.Add(Hello);

            var Big = new FsFile("big.bin", 500, 600, 0x1A0,
                Pattern(300000, 13, 7))
            {
                Modified = FixedTime.AddMinutes(3)
            };
            Fs.Fs.Root.Items.Add(Big);

            Fs.Fs.Root.Items.Add(new FsFile(new string('x', 27), 0, 0, 0x1A4,
                new byte[] { 1, 2, 3 }) { Modified = FixedTime.AddSeconds(10) });
            Fs.Fs.Root.Items.Add(new FsFile("caf\u00e9-\u043f\u0440\u0438\u0432\u0435\u0442.txt",
                10, 20, 0x1A4, Encoding.UTF8.GetBytes("utf8 name\n"))
            { Modified = FixedTime.AddSeconds(11) });

            var Dir = new FsDir("dir", 7, 8, 0x1ED)
            {
                Modified = FixedTime.AddSeconds(20)
            };
            Dir.Items.Add(new FsFile("nested.txt", 7, 8, 0x1A4,
                Encoding.UTF8.GetBytes("nested file\n")) { Modified = FixedTime.AddSeconds(21) });
            var Sub = new FsDir("sub", 9, 10, 0x1E8)
            {
                Modified = FixedTime.AddSeconds(22)
            };
            Sub.Items.Add(new FsFile("deep.txt", 9, 10, 0x1A4,
                Encoding.UTF8.GetBytes("deep file\n")) { Modified = FixedTime.AddSeconds(23) });
            Dir.Items.Add(Sub);
            Fs.Fs.Root.Items.Add(Dir);
            Fs.Fs.Root.Items.Add(new FsDir("empty", 0, 0, 0x1ED)
            {
                Modified = FixedTime.AddSeconds(30)
            });
            return Fs;
        }

        [Fact]
        public void Writer_RoundTripsTreeAndUsesSingleIndirect()
        {
            var Fs = SampleTree();
            var Plugin = new KfsFilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.Equal(1024 * 1024, Image.Length);
            Assert.Equal((byte)'k', Image[256]);
            Assert.Equal("kfs wren device\n4096\n",
                Encoding.ASCII.GetString(Image, 256, 21));
            Assert.True(KfsReader.IsKfs(Image));

            var Reader = new KfsReader(Image, "written.kfs");
            Assert.True(Reader.IsComplete);
            Assert.True(Reader.IsClean);
            Assert.Equal(4096, Reader.BlockSizeBytes);
            Assert.Equal(4088, Reader.BufferBytes);
            Assert.Equal(46, Reader.DirectoryEntriesPerBlock);
            Assert.Equal(1022, Reader.IndirectEntriesPerBlock);
            Assert.Equal(256L, Reader.TotalBlocks);
            Assert.Equal(Reader.TotalBlocks - 1L, Reader.UsedBlocks + Reader.FreeBlocks);
            Assert.True(Reader.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(UInt32.MaxValue, U);
            Assert.Equal(UInt32.MaxValue, G);
            Assert.Equal(0x1FFu, M);
            Assert.Equal("kfs:1", Reader.GetDirectoryIdentity("/"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(6, Root.Length);
            Assert.Equal("hello.txt", Root[0].ShortName);
            Assert.Equal("big.bin", Root[1].ShortName);
            Assert.Equal(new string('x', 27), Root[2].ShortName);
            Assert.Equal("caf\u00e9-\u043f\u0440\u0438\u0432\u0435\u0442.txt",
                Root[3].ShortName);
            Assert.Equal("dir", Root[4].ShortName);
            Assert.Equal("empty", Root[5].ShortName);
            Assert.Equal(6, Root.Select(E => E.InodeId).Distinct().Count());
            Assert.All(Root, E => Assert.InRange(E.InodeId.Value, 11UL, 20UL));

            var Hello = Find(Reader, "/hello.txt");
            Assert.Equal(FilesystemItemType.File, Hello.NodeType);
            Assert.Equal(100u, Hello.User);
            Assert.Equal(200u, Hello.Group);
            Assert.Equal(0x1A4u, Hello.Mode);
            Assert.Equal(10u, Hello.Size);
            Assert.Equal(FixedTime.AddSeconds(5), Hello.Modified);
            Assert.Equal(FixedTime.AddSeconds(5), Hello.Created);
            Assert.Equal(1UL, Hello.LinkCount);
            Assert.Equal("hello kfs\n", Encoding.UTF8.GetString(Reader.Read("/hello.txt")));

            var Big = Find(Reader, "/big.bin");
            Assert.Equal(300000u, Big.Size);
            Assert.Equal(500u, Big.User);
            Assert.Equal(600u, Big.Group);
            Assert.Equal(0x1A0u, Big.Mode);
            Assert.Equal(Pattern(300000, 13, 7), Reader.Read("/big.bin"));
            Assert.True(HasTag(Image, 4096, KfsFormat.TagInd1, (uint)Big.InodeId));
            Assert.False(HasTag(Image, 4096, KfsFormat.TagInd2, (uint)Big.InodeId));
            Assert.Equal(1, CountTag(Image, 4096, KfsFormat.TagInd1, (uint)Big.InodeId));
            Assert.Equal(74, CountTag(Image, 4096, KfsFormat.TagFile, (uint)Big.InodeId));

            Assert.Equal(new byte[] { 1, 2, 3 },
                Reader.Read("/" + new string('x', 27)));
            Assert.Equal("utf8 name\n", Encoding.UTF8.GetString(
                Reader.Read("/caf\u00e9-\u043f\u0440\u0438\u0432\u0435\u0442.txt")));

            var DirEntry = Find(Reader, "/dir");
            Assert.Equal(FilesystemItemType.Directory, DirEntry.NodeType);
            Assert.Equal(0x1EDu, DirEntry.Mode);
            Assert.Equal(0u, DirEntry.Size);
            Assert.Equal("kfs:" + DirEntry.InodeId, Reader.GetDirectoryIdentity("/dir"));
            Assert.NotEqual(Reader.GetDirectoryIdentity("/"),
                Reader.GetDirectoryIdentity("/dir"));
            Assert.Equal("nested file\n",
                Encoding.UTF8.GetString(Reader.Read("/dir/nested.txt")));
            Assert.Equal("deep file\n",
                Encoding.UTF8.GetString(Reader.Read("/dir/sub/deep.txt")));
            Assert.Empty(Reader.ReadDir("/empty"));
            Assert.Empty(Reader.ReadDir("/dir/sub/empty"));
            Assert.Empty(Reader.ReadDir("/missing"));
            Assert.Null(Reader.Read("/dir"));
            Assert.Null(Reader.Read("/dir/missing"));
            Assert.Null(Reader.ReadLink("/hello.txt"));
            Assert.Null(Reader.ReadDevice("/hello.txt"));

            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(6, Imported.Fs.Root.Items.Count);
            var ImportedHello = (FsFile)Imported.Fs.Root.Items.Single(
                I => I.ShortFilename == "hello.txt");
            Assert.Equal("hello kfs\n", Encoding.UTF8.GetString(ImportedHello.Content));
            var ImportedBig = (FsFile)Imported.Fs.Root.Items.Single(
                I => I.ShortFilename == "big.bin");
            Assert.Equal(Pattern(300000, 13, 7), ImportedBig.Content);
        }

        [Fact]
        public void Writer_UsesDoubleIndirectForFilesAndDirectories()
        {
            var Fs = new LinuxFilesystem();
            Fs.SetFilesystemOption("kfs", "bufsize", "512");
            Fs.SetFilesystemOption("kfs", "blocks", "1024");
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.User = UInt32.MaxValue;
            Fs.Fs.Root.Group = UInt32.MaxValue;

            byte[] BigContent = Pattern(300000, 17, 23);
            Fs.Fs.Root.Items.Add(new FsFile("big.bin", 1, 2, 0x1A4, BigContent)
            {
                Modified = FixedTime
            });
            var Many = new FsDir("many", 3, 4, 0x1ED)
            {
                Modified = FixedTime.AddSeconds(1)
            };
            for (int I = 0; I < 700; I++)
                Many.Items.Add(new FsFile($"many/f{I:D4}.txt", 0, 0, 0x1A4,
                    Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(Many);

            var Plugin = new KfsFilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = new KfsWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.Equal(1024 * 512, Image.Length);
            Assert.True(KfsReader.IsKfs(Image));

            var Reader = new KfsReader(Image, "double.kfs");
            Assert.True(Reader.IsComplete);
            Assert.Equal(512, Reader.BlockSizeBytes);
            Assert.Equal(504, Reader.BufferBytes);
            Assert.Equal(1024L, Reader.TotalBlocks);
            Assert.Equal(748L, Reader.UsedBlocks);
            Assert.Equal(275L, Reader.FreeBlocks);
            Assert.Equal(Reader.UsedBlocks + Reader.FreeBlocks,
                Reader.TotalBlocks - 1);

            var Root = Reader.ReadDir("/");
            Assert.Equal(2, Root.Length);
            uint BigId = (uint)Root.Single(E => E.ShortName == "big.bin").InodeId;
            uint ManyId = (uint)Root.Single(E => E.ShortName == "many").InodeId;
            Assert.True(HasTag(Image, 512, KfsFormat.TagInd2, BigId));
            Assert.True(HasTag(Image, 512, KfsFormat.TagInd1, BigId));
            Assert.Equal(1, CountTag(Image, 512, KfsFormat.TagInd2, BigId));
            Assert.Equal(5, CountTag(Image, 512, KfsFormat.TagInd1, BigId));
            Assert.Equal(596, CountTag(Image, 512, KfsFormat.TagFile, BigId));
            Assert.Equal(BigContent, Reader.Read("/big.bin"));

            Assert.True(HasTag(Image, 512, KfsFormat.TagInd2, ManyId));
            Assert.Equal(1, CountTag(Image, 512, KfsFormat.TagInd2, ManyId));
            Assert.Equal(2, CountTag(Image, 512, KfsFormat.TagInd1, ManyId));
            Assert.Equal(140, CountTag(Image, 512, KfsFormat.TagDir, ManyId));

            var ManyEntries = Reader.ReadDir("/many");
            Assert.Equal(700, ManyEntries.Length);
            Assert.Equal("f0000.txt", ManyEntries[0].ShortName);
            Assert.Equal("f0699.txt", ManyEntries[699].ShortName);
            Assert.All(ManyEntries, E => Assert.Equal(FilesystemItemType.File, E.NodeType));
            Assert.All(ManyEntries, E => Assert.Equal(0u, E.Size));
            Assert.Empty(Reader.Read("/many/f0000.txt"));
            Assert.Empty(Reader.Read("/many/f0659.txt"));
            Assert.Empty(Reader.Read("/many/f0660.txt"));
            Assert.Empty(Reader.Read("/many/f0699.txt"));
            Assert.Null(Reader.Read("/many/f0700.txt"));
        }

        [Fact]
        public void Writer_HandlesBlockSizesAndEmptyVolumes()
        {
            foreach (int BlockSize in new[] { 512, 1024, 2048, 4096, 8192, 16384 })
            {
                var Fs = new LinuxFilesystem();
                Fs.SetFilesystemOption("kfs", "bufsize", BlockSize.ToString());
                Fs.SetFilesystemOption("kfs", "blocks", "64");
                byte[] Content = Pattern(5000, 31, 7);
                Fs.Fs.Root.Items.Add(new FsFile("a.bin", 0, 0, 0x1A4, Content)
                {
                    Modified = FixedTime
                });
                var Writer = new KfsWriter();
                Assert.True(Writer.CheckFilesystem(Fs));
                Writer.WriteFs(Fs);
                byte[] Image = Writer.RawStream;
                Assert.Equal(64 * BlockSize, Image.Length);
                Assert.Equal("kfs wren device\n" + BlockSize + "\n",
                    Encoding.ASCII.GetString(Image, 256,
                        "kfs wren device\n".Length + BlockSize.ToString().Length + 1));
                Assert.True(KfsReader.IsKfs(Image));
                var Reader = new KfsReader(Image);
                Assert.True(Reader.IsComplete);
                Assert.Equal(BlockSize, Reader.BlockSizeBytes);
                Assert.Equal(64L, Reader.TotalBlocks);
                Assert.Equal(BlockSize - 8, Reader.BufferBytes);
                Assert.Equal((BlockSize - 8) / 88, Reader.DirectoryEntriesPerBlock);
                Assert.Equal((BlockSize - 8) / 4, Reader.IndirectEntriesPerBlock);
                Assert.Equal(Content, Reader.Read("/a.bin"));
            }

            var Sized = new LinuxFilesystem();
            Sized.FsSize = 128 * 1024;
            Sized.SetFilesystemOption("kfs", "bufsize", "1024");
            Sized.Fs.Root.Items.Add(new FsFile("s.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("sized")));
            var SizedWriter = new KfsWriter();
            Assert.True(SizedWriter.CheckFilesystem(Sized));
            SizedWriter.WriteFs(Sized);
            Assert.Equal(128 * 1024, SizedWriter.RawStream.Length);
            var SizedReader = new KfsReader(SizedWriter.RawStream);
            Assert.Equal(128L, SizedReader.TotalBlocks);
            Assert.Equal("sized", Encoding.ASCII.GetString(SizedReader.Read("/s.txt")));

            var Empty = new LinuxFilesystem();
            Empty.SetFilesystemOption("kfs", "bufsize", "1024");
            Empty.SetFilesystemOption("kfs", "blocks", "32");
            Empty.Fs.Root.User = UInt32.MaxValue;
            Empty.Fs.Root.Group = UInt32.MaxValue;
            Empty.Fs.Root.Mode = 0x1FF;
            var EmptyWriter = new KfsWriter();
            Assert.True(EmptyWriter.CheckFilesystem(Empty));
            EmptyWriter.WriteFs(Empty);
            byte[] EmptyImage = EmptyWriter.RawStream;
            Assert.Equal(32 * 1024, EmptyImage.Length);
            Assert.True(KfsReader.IsKfs(EmptyImage));
            var EmptyReader = new KfsReader(EmptyImage);
            Assert.True(EmptyReader.IsComplete);
            Assert.Empty(EmptyReader.ReadDir("/"));
            Assert.Equal(2L, EmptyReader.UsedBlocks);
            Assert.Equal(29L, EmptyReader.FreeBlocks);
            Assert.Equal(32L, EmptyReader.TotalBlocks);
            Assert.True(EmptyReader.TryGetRootFsItem(out uint EU, out uint EG, out uint EM));
            Assert.Equal(UInt32.MaxValue, EU);
            Assert.Equal(UInt32.MaxValue, EG);
            Assert.Equal(0x1FFu, EM);
        }

        [Fact]
        public void Writer_RejectsInvalidInput()
        {
            var Plugin = new KfsFilesystemPlugin();
            Func<LinuxFilesystem, bool> Check = Fs => Plugin.CheckFilesystem(Fs);

            var Link = new LinuxFilesystem();
            Link.Fs.Root.Items.Add(new FsLink("link", 0, 0, 0x1FF, "target"));
            Assert.False(Check(Link));

            var Fifo = new LinuxFilesystem();
            Fifo.Fs.Root.Items.Add(new FsFifo("pipe", 0, 0, 0x1A4));
            Assert.False(Check(Fifo));

            var Char = new LinuxFilesystem();
            Char.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Char("c", 0, 0, 0x1B0));
            Assert.False(Check(Char));

            var Block = new LinuxFilesystem();
            Block.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Block("b", 0, 0, 0x1B0));
            Assert.False(Check(Block));

            var Sock = new LinuxFilesystem();
            Sock.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Socket("s", 0, 0, 0x1C0));
            Assert.False(Check(Sock));

            foreach (string BadName in new[]
            {
                "", ".", "..", "has space", "line\nbreak",
                new string('a', 28), new string('\u0436', 14)
            })
            {
                var Bad = new LinuxFilesystem();
                Bad.Fs.Root.Items.Add(new FsFile(BadName, 0, 0, 0x1A4, new byte[] { 1 }));
                Assert.False(Check(Bad), "name should be rejected: " + BadName);
            }

            var Long27 = new LinuxFilesystem();
            Long27.Fs.Root.Items.Add(new FsFile(new string('a', 27), 0, 0, 0x1A4,
                new byte[] { 1 }));
            Assert.True(Check(Long27));

            var CaseDiff = new LinuxFilesystem();
            CaseDiff.Fs.Root.Items.Add(new FsFile("File.txt", 0, 0, 0x1A4, new byte[] { 1 }));
            CaseDiff.Fs.Root.Items.Add(new FsFile("file.txt", 0, 0, 0x1A4, new byte[] { 2 }));
            Assert.True(Check(CaseDiff));

            var Dup = new LinuxFilesystem();
            Dup.Fs.Root.Items.Add(new FsFile("same", 0, 0, 0x1A4, new byte[] { 1 }));
            Dup.Fs.Root.Items.Add(new FsFile("same", 0, 0, 0x1A4, new byte[] { 2 }));
            Assert.False(Check(Dup));

            var BadOwner = new LinuxFilesystem();
            BadOwner.Fs.Root.Items.Add(new FsFile("a", 0x10000, 0, 0x1A4, new byte[] { 1 }));
            Assert.False(Check(BadOwner));
            var ReservedOwner = new LinuxFilesystem();
            ReservedOwner.Fs.Root.Items.Add(new FsFile("a", 0xFFFF, 0, 0x1A4, new byte[] { 1 }));
            Assert.False(Check(ReservedOwner));
            var MaxOwner = new LinuxFilesystem();
            MaxOwner.Fs.Root.Items.Add(new FsFile("a", UInt32.MaxValue, 0xFFFE, 0x1A4,
                new byte[] { 1 }));
            Assert.True(Check(MaxOwner));

            foreach (string BadBuf in new[] { "511", "1000", "32768", "abc", "" })
            {
                var Bad = new LinuxFilesystem();
                Bad.SetFilesystemOption("kfs", "bufsize", BadBuf);
                Bad.Fs.Root.Items.Add(new FsFile("a", 0, 0, 0x1A4, new byte[] { 1 }));
                Assert.False(Check(Bad), "bufsize should be rejected: " + BadBuf);
            }

            foreach (string BadBlocks in new[] { "-1", "abc", "2" })
            {
                var Bad = new LinuxFilesystem();
                Bad.SetFilesystemOption("kfs", "blocks", BadBlocks);
                Bad.Fs.Root.Items.Add(new FsFile("a", 0, 0, 0x1A4, new byte[] { 1 }));
                Assert.False(Check(Bad), "blocks should be rejected: " + BadBlocks);
            }

            var TooSmall = new LinuxFilesystem();
            TooSmall.SetFilesystemOption("kfs", "bufsize", "1024");
            TooSmall.SetFilesystemOption("kfs", "blocks", "4");
            TooSmall.Fs.Root.Items.Add(new FsFile("a", 0, 0, 0x1A4, new byte[10000]));
            Assert.False(Check(TooSmall));

            var BadFsSize = new LinuxFilesystem();
            BadFsSize.FsSize = 3000;
            BadFsSize.SetFilesystemOption("kfs", "bufsize", "1024");
            Assert.False(Check(BadFsSize));

            var SmallFsSize = new LinuxFilesystem();
            SmallFsSize.FsSize = 4 * 1024;
            SmallFsSize.SetFilesystemOption("kfs", "bufsize", "1024");
            SmallFsSize.Fs.Root.Items.Add(new FsFile("a", 0, 0, 0x1A4, new byte[10000]));
            Assert.False(Check(SmallFsSize));

            var Mismatch = new LinuxFilesystem();
            Mismatch.FsSize = 20 * 1024;
            Mismatch.SetFilesystemOption("kfs", "bufsize", "1024");
            Mismatch.SetFilesystemOption("kfs", "blocks", "10");
            Assert.False(Check(Mismatch));

            var Deep = new LinuxFilesystem();
            FsDir Current = Deep.Fs.Root;
            for (int I = 0; I < 65; I++)
            {
                var Next = new FsDir("d" + I, 0, 0, 0x1ED);
                Current.Items.Add(Next);
                Current = Next;
            }
            Assert.False(Check(Deep));
        }

        [Fact]
        public void Reader_DetectsAndHandlesDamage()
        {
            Assert.False(KfsReader.IsKfs(null));
            Assert.False(KfsReader.IsKfs(new byte[4096]));
            byte[] Fixture = GzFixture("kfs-sample.img.gz");
            Assert.False(KfsReader.IsKfs(Fixture.Take(Fixture.Length - 1).ToArray()));
            Assert.Throws<InvalidOperationException>(() => new KfsReader(new byte[4096]));

            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("a.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("hello")));
            Fs.Fs.Root.Items.Add(new FsFile("big.bin", 0, 0, 0x1A4,
                Pattern(30000, 7, 3)));
            var Writer = new KfsWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            var GoodReader = new KfsReader(Image);
            var AId = (uint)Find(GoodReader, "/a.txt").InodeId;
            var BigId = (uint)Find(GoodReader, "/big.bin").InodeId;

            byte[] BadHeader = (byte[])Image.Clone();
            BadHeader[256] = (byte)'X';
            Assert.False(KfsReader.IsKfs(BadHeader));
            Assert.Throws<InvalidOperationException>(() => new KfsReader(BadHeader));

            byte[] BadSuperTag = (byte[])Image.Clone();
            int SuperOff = 4096 + 4088 + 2;
            BadSuperTag[SuperOff] = 0;
            Assert.False(KfsReader.IsKfs(BadSuperTag));

            byte[] BadRootTag = (byte[])Image.Clone();
            int RootOff = 2 * 4096 + 4088 + 2;
            BadRootTag[RootOff] = 0;
            Assert.False(KfsReader.IsKfs(BadRootTag));

            byte[] BadRootMode = (byte[])Image.Clone();
            BadRootMode[2 * 4096 + 32] = 0;
            BadRootMode[2 * 4096 + 33] = 0;
            Assert.False(KfsReader.IsKfs(BadRootMode));

            int ABlock = FindTagBlock(Image, 4096, KfsFormat.TagFile, AId);
            Assert.True(ABlock > 2);
            byte[] BadFileTag = (byte[])Image.Clone();
            BadFileTag[ABlock * 4096 + 4088 + 2] = 0;
            var FileReader = new KfsReader(BadFileTag);
            Assert.Null(FileReader.Read("/a.txt"));
            Assert.False(FileReader.IsComplete);
            Assert.Equal("hello", Encoding.ASCII.GetString(new KfsReader(Image).Read("/a.txt")));

            int DirBlock = FindTagBlock(Image, 4096, KfsFormat.TagDir,
                KfsFormat.QpRoot, 3);
            Assert.True(DirBlock > 2);
            byte[] BadDirTag = (byte[])Image.Clone();
            BadDirTag[DirBlock * 4096 + 4088 + 2] = 0;
            var DirReader = new KfsReader(BadDirTag);
            Assert.False(DirReader.IsComplete);
            Assert.Empty(DirReader.ReadDir("/"));

            int IndBlock = FindTagBlock(Image, 4096, KfsFormat.TagInd1, BigId);
            Assert.True(IndBlock > 2);
            byte[] BadIndTag = (byte[])Image.Clone();
            BadIndTag[IndBlock * 4096 + 4088 + 2] = 0;
            var IndReader = new KfsReader(BadIndTag);
            Assert.Null(IndReader.Read("/big.bin"));
            Assert.False(IndReader.IsComplete);
            Assert.Equal(Pattern(30000, 7, 3), new KfsReader(Image).Read("/big.bin"));
        }

        [Fact]
        public void Plugin_LoadsAndStoresViaPipeline()
        {
            byte[] Fixture = GzFixture("kfs-sample.img.gz");
            string Input = Path.Combine(Path.GetTempPath(), "nyafs_kfs_input.kfs");
            string Output = Path.Combine(Path.GetTempPath(), "nyafs_kfs_output.kfs");
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            try
            {
                File.WriteAllBytes(Input, Fixture);
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new KfsFilesystemPlugin());

                Proc.Process(Parser.ParseScript("load-kfs",
                    new[] { "load \"" + Input + "\"" }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("kfs", Fs.FilesystemFormat);
                Assert.Equal(4, Fs.Fs.Root.Items.Count);

                Proc.Process(Parser.ParseScript("store-kfs", new[]
                {
                    "store \"" + Output + "\" ramfs kfs"
                }));
                Assert.True(File.Exists(Output));
                byte[] Stored = File.ReadAllBytes(Output);
                Assert.True(KfsReader.IsKfs(Stored));
                var Reader = new KfsReader(Stored, Output);
                Assert.True(Reader.IsComplete);
                Assert.Equal("Plan 9 kfs sample volume\r\n",
                    Encoding.UTF8.GetString(Reader.Read("/README.TXT")));
                Assert.Equal("393c3c6065791b3928f83d09038cc8972d16a4acfeb5774e4a704805b245d71a",
                    Sha256Hex(Reader.Read("/BIG.BIN")));
                Assert.Equal("nested note\n",
                    Encoding.UTF8.GetString(Reader.Read("/DEEP/SUB/NOTE.TXT")));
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
    }
}
