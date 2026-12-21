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
    public class FossilTests
    {
        private static readonly DateTime FixedTime =
            new DateTime(2022, 6, 7, 8, 9, 10, DateTimeKind.Utc);

        private static byte[] GzFixture(string Name)
        {
            string FilePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "fossil", Name);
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

        private static FilesystemEntry Find(FossilReader Reader, string Path)
        {
            string Norm = Path.Trim('/');
            int Slash = Norm.LastIndexOf('/');
            string Dir = Slash < 0 ? "/" : "/" + Norm.Substring(0, Slash);
            string Name = Slash < 0 ? Norm : Norm.Substring(Slash + 1);
            return Reader.ReadDir(Dir).Single(E => E.ShortName == Name);
        }

        private static DateTime Unix(uint Seconds) =>
            DateTimeOffset.FromUnixTimeSeconds(Seconds).UtcDateTime;

        private static int FindBytes(byte[] Data, int Start, byte[] Pattern)
        {
            for (int I = Start; I <= Data.Length - Pattern.Length; I++)
            {
                int J = 0;
                while ((J < Pattern.Length) && (Data[I + J] == Pattern[J]))
                    J++;
                if (J == Pattern.Length)
                    return I;
            }
            return -1;
        }

        private static long LabelOffset(FossilHeader H, uint Addr)
        {
            int Lpb = H.BlockSize / FossilFormat.LabelSize;
            return ((long)H.Label + Addr / (uint)Lpb) * H.BlockSize +
                (long)(Addr % (uint)Lpb) * FossilFormat.LabelSize;
        }

        private static void CorruptLabelTag(byte[] Image, FossilHeader H, uint Addr)
        {
            long Off = LabelOffset(H, Addr);
            FossilFormat.WriteU32(Image, (int)Off + 10, 0xDEADBEEF);
        }

        private static byte[] ReadSuperBlock(byte[] Data, FossilHeader H)
        {
            var Buf = new byte[FossilFormat.SuperSize];
            Array.Copy(Data, (long)H.Super * H.BlockSize, Buf, 0, Buf.Length);
            return Buf;
        }

        [Fact]
        public void Reader_ReadsIndependentFixture()
        {
            byte[] Data = GzFixture("fossil-sample.img.gz");
            Assert.Equal(400 * 4096, Data.Length);
            Assert.True(FossilReader.IsFossil(Data));

            var Reader = new FossilReader(Data, "fossil-sample.img");
            Assert.True(Reader.IsComplete);
            Assert.Equal(4096, Reader.BlockSizeBytes);
            Assert.Equal(400, Reader.TotalDiskBlocks);
            Assert.Equal(34u, Reader.SuperBlockIndex);
            Assert.Equal(35u, Reader.LabelStart);
            Assert.Equal(37u, Reader.DataStart);
            Assert.Equal(400u, Reader.DataEnd);
            Assert.Equal(363, Reader.DataBlocksCount);
            Assert.Equal(2, Reader.LabelBlocks);
            Assert.Equal(1u, Reader.EpochLow);
            Assert.Equal(1u, Reader.EpochHigh);
            Assert.Equal(9UL, Reader.QidNext);
            Assert.Equal("FOSSIL_TEST", Reader.VolumeName);
            Assert.True(Reader.TryGetRootFsItem(out uint RootU, out uint RootG,
                out uint RootM));
            Assert.Equal(0u, RootU);
            Assert.Equal(0u, RootG);
            Assert.Equal(0x1EDu, RootM);
            Assert.Equal("fossil:1", Reader.GetDirectoryIdentity("/"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(new[] { "BIG.BIN", "DEEP", "EMPTY.DAT", "README.TXT" },
                Root.Select(E => E.ShortName).ToArray());
            Assert.Equal(FilesystemItemType.File, Root[0].NodeType);
            Assert.Equal(900000u, Root[0].Size);
            Assert.Equal(500u, Root[0].User);
            Assert.Equal(600u, Root[0].Group);
            Assert.Equal(0x1A0u, Root[0].Mode);
            Assert.Equal(2UL, Root[0].InodeId);
            Assert.Equal(Unix(1600000009), Root[0].Created);
            Assert.Equal(Unix(1600000010), Root[0].Modified);
            Assert.Equal(FilesystemItemType.Directory, Root[1].NodeType);
            Assert.Equal(5UL, Root[1].InodeId);
            Assert.Equal(0x1EDu, Root[1].Mode);
            Assert.Equal(0u, Root[1].Size);
            Assert.Equal(4UL, Root[2].InodeId);
            Assert.Equal(0u, Root[2].Size);
            Assert.Equal(3UL, Root[3].InodeId);
            Assert.Equal(100u, Root[3].User);
            Assert.Equal(200u, Root[3].Group);
            Assert.Equal(29u, Root[3].Size);

            Assert.Equal("Plan 9 Fossil sample volume\r\n",
                Encoding.UTF8.GetString(Reader.Read("/README.TXT")));
            Assert.Empty(Reader.Read("/EMPTY.DAT"));
            byte[] Big = Reader.Read("/BIG.BIN");
            Assert.Equal(900000, Big.Length);
            Assert.Equal("616a3d6dca5131f335884ec371291a5b224a5b82611c8ebe7830de7f8e7dabdb",
                Sha256Hex(Big));
            Assert.Equal(Pattern(900000, 13, 7), Big);

            var Deep = Reader.ReadDir("/DEEP");
            Assert.Equal(new[] { "NOTE.TXT", "RO.DAT", "SUB" },
                Deep.Select(E => E.ShortName).ToArray());
            Assert.Equal(0x1E8u, Deep[2].Mode);
            Assert.Equal(FilesystemItemType.Directory, Deep[2].NodeType);
            Assert.Equal("fossil:8", Reader.GetDirectoryIdentity("/DEEP/SUB"));
            Assert.Equal("nested fossil note\n",
                Encoding.UTF8.GetString(Reader.Read("/DEEP/NOTE.TXT")));
            Assert.Equal("read only fossil\n",
                Encoding.UTF8.GetString(Reader.Read("/DEEP/RO.DAT")));
            Assert.Equal(0x124u, Find(Reader, "/DEEP/RO.DAT").Mode);
            Assert.Empty(Reader.ReadDir("/DEEP/SUB"));
            Assert.Null(Reader.Read("/DEEP"));
            Assert.Null(Reader.Read("/missing"));
            Assert.Null(Reader.ReadLink("/README.TXT"));
            Assert.Null(Reader.ReadDevice("/README.TXT"));
            Assert.Empty(Reader.ReadDir("/README.TXT"));
            Assert.Empty(Reader.ReadDir("/missing"));
            Assert.Null(Reader.GetDirectoryIdentity("/README.TXT"));

            var Plugin = new FossilFilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data, "fossil-sample.img")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[4096], "bad.fossil")));
        }

        private static LinuxFilesystem SampleTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.SetFilesystemOption("fossil", "label", "TESTFOSSIL");
            Fs.Fs.Root.User = 100;
            Fs.Fs.Root.Group = 200;
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Modified = FixedTime;
            Fs.Fs.Root.Created = FixedTime.AddSeconds(-10);

            var Hello = new FsFile("hello.txt", 100, 200, 0x1A4,
                Encoding.UTF8.GetBytes("hello fossil\n"))
            {
                Created = FixedTime.AddSeconds(1),
                Modified = FixedTime.AddSeconds(5)
            };
            Fs.Fs.Root.Items.Add(Hello);

            var Big = new FsFile("big.bin", 500, 600, 0x1A0,
                Pattern(300000, 13, 7))
            {
                Created = FixedTime.AddMinutes(1),
                Modified = FixedTime.AddMinutes(3)
            };
            Fs.Fs.Root.Items.Add(Big);

            Fs.Fs.Root.Items.Add(new FsFile("empty.bin", 0, 0, 0x1A4,
                Array.Empty<byte>()) { Modified = FixedTime.AddSeconds(8) });
            Fs.Fs.Root.Items.Add(new FsFile("caf\u00e9-\u043f\u0440\u0438\u0432\u0435\u0442.txt",
                10, 20, 0x1A4, Encoding.UTF8.GetBytes("utf8 fossil\n"))
            { Modified = FixedTime.AddSeconds(11) });
            Fs.Fs.Root.Items.Add(new FsFile("with space.txt", 3, 4, 0x1A4,
                Encoding.ASCII.GetBytes("space")) { Modified = FixedTime.AddSeconds(12) });

            var Dir = new FsDir("dir", 7, 8, 0x1ED)
            {
                Created = FixedTime.AddSeconds(19),
                Modified = FixedTime.AddSeconds(20)
            };
            Dir.Items.Add(new FsFile("nested.txt", 7, 8, 0x1A4,
                Encoding.UTF8.GetBytes("nested fossil\n")) { Modified = FixedTime.AddSeconds(21) });
            var Sub = new FsDir("sub", 9, 10, 0x1E8)
            {
                Modified = FixedTime.AddSeconds(22)
            };
            Sub.Items.Add(new FsFile("deep.txt", 9, 10, 0x1A4,
                Encoding.UTF8.GetBytes("deep fossil\n")) { Modified = FixedTime.AddSeconds(23) });
            Dir.Items.Add(Sub);
            Fs.Fs.Root.Items.Add(Dir);
            Fs.Fs.Root.Items.Add(new FsDir("empty", 0, 0, 0x1ED)
            {
                Modified = FixedTime.AddSeconds(30)
            });
            return Fs;
        }

        [Fact]
        public void Writer_RoundTripsTree()
        {
            var Fs = SampleTree();
            var Plugin = new FossilFilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.Equal(160 * 8192, Image.Length);
            Assert.True(FossilReader.IsFossil(Image));
            Assert.True(FossilFormat.TryReadHeader(Image, out FossilHeader H));
            Assert.Equal(8192, H.BlockSize);
            Assert.Equal(18u, H.Super);
            Assert.Equal(19u, H.Label);
            Assert.Equal(20u, H.Data);
            Assert.Equal(160u, H.End);
            Assert.Equal(140L, H.DataBlocks);
            Assert.True(FossilFormat.TryReadSuper(ReadSuperBlock(Image, H),
                out FossilSuper S));
            Assert.Equal("TESTFOSSIL", S.Label);
            Assert.Equal(1u, S.EpochLow);
            Assert.Equal(1u, S.EpochHigh);
            Assert.Equal(FossilFormat.NilBlock, S.Next);
            Assert.Equal(FossilFormat.NilBlock, S.Current);
            Assert.Equal(FossilFormat.ZeroScore, S.Last);
            Assert.Equal(12UL, S.Qid);

            var Reader = new FossilReader(Image, "written.fossil");
            Assert.True(Reader.IsComplete);
            Assert.Equal(8192, Reader.BlockSizeBytes);
            Assert.Equal(160, Reader.TotalDiskBlocks);
            Assert.Equal(140, Reader.DataBlocksCount);
            Assert.Equal("TESTFOSSIL", Reader.VolumeName);
            Assert.Equal(12UL, Reader.QidNext);
            Assert.True(Reader.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(100u, U);
            Assert.Equal(200u, G);
            Assert.Equal(0x1EDu, M);
            Assert.Equal("fossil:1", Reader.GetDirectoryIdentity("/"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(new[]
            {
                "big.bin", "caf\u00e9-\u043f\u0440\u0438\u0432\u0435\u0442.txt", "dir",
                "empty", "empty.bin", "hello.txt", "with space.txt"
            }, Root.Select(E => E.ShortName).ToArray());
            Assert.Equal(7, Root.Select(E => E.InodeId).Distinct().Count());

            var Hello = Find(Reader, "/hello.txt");
            Assert.Equal(FilesystemItemType.File, Hello.NodeType);
            Assert.Equal(100u, Hello.User);
            Assert.Equal(200u, Hello.Group);
            Assert.Equal(0x1A4u, Hello.Mode);
            Assert.Equal(13u, Hello.Size);
            Assert.Equal(FixedTime.AddSeconds(1), Hello.Created);
            Assert.Equal(FixedTime.AddSeconds(5), Hello.Modified);
            Assert.Equal("hello fossil\n",
                Encoding.UTF8.GetString(Reader.Read("/hello.txt")));

            var Big = Find(Reader, "/big.bin");
            Assert.Equal(300000u, Big.Size);
            Assert.Equal(500u, Big.User);
            Assert.Equal(600u, Big.Group);
            Assert.Equal(FixedTime.AddMinutes(1), Big.Created);
            Assert.Equal(FixedTime.AddMinutes(3), Big.Modified);
            Assert.Equal(Pattern(300000, 13, 7), Reader.Read("/big.bin"));
            Assert.Empty(Reader.Read("/empty.bin"));
            Assert.Equal("utf8 fossil\n", Encoding.UTF8.GetString(
                Reader.Read("/caf\u00e9-\u043f\u0440\u0438\u0432\u0435\u0442.txt")));
            Assert.Equal("space", Encoding.ASCII.GetString(
                Reader.Read("/with space.txt")));

            var DirEntry = Find(Reader, "/dir");
            Assert.Equal(FilesystemItemType.Directory, DirEntry.NodeType);
            Assert.Equal(0x1EDu, DirEntry.Mode);
            Assert.Equal(0u, DirEntry.Size);
            Assert.Equal(FixedTime.AddSeconds(19), DirEntry.Created);
            Assert.Equal(FixedTime.AddSeconds(20), DirEntry.Modified);
            Assert.Equal("fossil:" + DirEntry.InodeId,
                Reader.GetDirectoryIdentity("/dir"));
            Assert.NotEqual(Reader.GetDirectoryIdentity("/"),
                Reader.GetDirectoryIdentity("/dir"));
            Assert.NotEqual(Reader.GetDirectoryIdentity("/dir"),
                Reader.GetDirectoryIdentity("/dir/sub"));
            Assert.Equal("nested fossil\n",
                Encoding.UTF8.GetString(Reader.Read("/dir/nested.txt")));
            Assert.Equal("deep fossil\n",
                Encoding.UTF8.GetString(Reader.Read("/dir/sub/deep.txt")));
            Assert.Empty(Reader.ReadDir("/empty"));
            Assert.Empty(Reader.ReadDir("/dir/sub/missing"));
            Assert.Null(Reader.Read("/dir"));
            Assert.Null(Reader.Read("/missing"));
            Assert.Null(Reader.ReadLink("/hello.txt"));
            Assert.Null(Reader.ReadDevice("/hello.txt"));

            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(7, Imported.Fs.Root.Items.Count);
            var ImportedHello = (FsFile)Imported.Fs.Root.Items.Single(
                I => I.ShortFilename == "hello.txt");
            Assert.Equal("hello fossil\n", Encoding.UTF8.GetString(ImportedHello.Content));
            var ImportedBig = (FsFile)Imported.Fs.Root.Items.Single(
                I => I.ShortFilename == "big.bin");
            Assert.Equal(Pattern(300000, 13, 7), ImportedBig.Content);
        }

        [Fact]
        public void Writer_UsesDepthTwoTreesAndMultipleMetaBlocks()
        {
            var Fs = new LinuxFilesystem();
            Fs.SetFilesystemOption("fossil", "blocksize", "4096");
            Fs.SetFilesystemOption("fossil", "blocks", "400");
            Fs.Fs.Root.Mode = 0x1ED;
            byte[] BigContent = Pattern(900000, 17, 23);
            Fs.Fs.Root.Items.Add(new FsFile("big.bin", 1, 2, 0x1A4, BigContent)
            {
                Modified = FixedTime
            });
            var Many = new FsDir("many", 3, 4, 0x1ED)
            {
                Modified = FixedTime.AddSeconds(1)
            };
            for (int I = 0; I < 500; I++)
                Many.Items.Add(new FsFile($"many/f{I:D4}.txt", 0, 0, 0x1A4,
                    Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(Many);

            var Plugin = new FossilFilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = new FossilWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.Equal(400 * 4096, Image.Length);
            Assert.True(FossilReader.IsFossil(Image));

            var Reader = new FossilReader(Image, "depth2.fossil");
            Assert.True(Reader.IsComplete);
            Assert.Equal(4096, Reader.BlockSizeBytes);
            Assert.Equal(400, Reader.TotalDiskBlocks);
            Assert.Equal(363, Reader.DataBlocksCount);
            Assert.Equal(2, Reader.ReadDir("/").Length);
            Assert.Equal(BigContent, Reader.Read("/big.bin"));

            var ManyEntries = Reader.ReadDir("/many");
            Assert.Equal(500, ManyEntries.Length);
            Assert.Equal("f0000.txt", ManyEntries[0].ShortName);
            Assert.Equal("f0499.txt", ManyEntries[499].ShortName);
            Assert.All(ManyEntries, E => Assert.Equal(FilesystemItemType.File, E.NodeType));
            Assert.All(ManyEntries, E => Assert.Equal(0u, E.Size));
            Assert.Empty(Reader.Read("/many/f0000.txt"));
            Assert.Empty(Reader.Read("/many/f0499.txt"));
            Assert.Null(Reader.Read("/many/f0500.txt"));
        }

        [Fact]
        public void Writer_HandlesBlockSizesSizesAndEmptyVolumes()
        {
            foreach (int BlockSize in new[] { 512, 1024, 2048, 4096, 8192, 16384 })
            {
                long MinBlocks = Math.Max(4L, (FossilFormat.HeaderOffset * 10L) / BlockSize);
                var Fs = new LinuxFilesystem();
                Fs.SetFilesystemOption("fossil", "blocksize", BlockSize.ToString());
                Fs.SetFilesystemOption("fossil", "blocks", MinBlocks.ToString());
                Fs.SetFilesystemOption("fossil", "label", "BLK" + BlockSize);
                byte[] Content = Pattern(5000, 31, 7);
                Fs.Fs.Root.Items.Add(new FsFile("a.bin", 0, 0, 0x1A4, Content)
                {
                    Modified = FixedTime
                });
                var Writer = new FossilWriter();
                Assert.True(Writer.CheckFilesystem(Fs));
                Writer.WriteFs(Fs);
                byte[] Image = Writer.RawStream;
                Assert.Equal(MinBlocks * BlockSize, Image.Length);
                Assert.True(FossilReader.IsFossil(Image));
                var Reader = new FossilReader(Image);
                Assert.True(Reader.IsComplete);
                Assert.Equal(BlockSize, Reader.BlockSizeBytes);
                Assert.Equal((int)MinBlocks, Reader.TotalDiskBlocks);
                Assert.Equal("BLK" + BlockSize, Reader.VolumeName);
                Assert.Equal(Content, Reader.Read("/a.bin"));
            }

            var Sized = new LinuxFilesystem();
            Sized.FsSize = 400 * 4096;
            Sized.SetFilesystemOption("fossil", "blocksize", "4096");
            Sized.SetFilesystemOption("fossil", "label", "SIZEDFOSSIL");
            Sized.Fs.Root.Items.Add(new FsFile("s.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("sized")));
            var SizedWriter = new FossilWriter();
            Assert.True(SizedWriter.CheckFilesystem(Sized));
            SizedWriter.WriteFs(Sized);
            Assert.Equal(400 * 4096, SizedWriter.RawStream.Length);
            var SizedReader = new FossilReader(SizedWriter.RawStream);
            Assert.True(SizedReader.IsComplete);
            Assert.Equal(400, SizedReader.TotalDiskBlocks);
            Assert.Equal("SIZEDFOSSIL", SizedReader.VolumeName);
            Assert.Equal("sized", Encoding.ASCII.GetString(SizedReader.Read("/s.txt")));

            foreach (int Bs in new[] { 4096, 8192, 16384 })
            {
                long MinBlocks = Math.Max(4L, (FossilFormat.HeaderOffset * 10L) / Bs);
                var Empty = new LinuxFilesystem();
                Empty.SetFilesystemOption("fossil", "blocksize", Bs.ToString());
                Empty.SetFilesystemOption("fossil", "blocks", MinBlocks.ToString());
                Empty.Fs.Root.Mode = 0x1ED;
                Empty.Fs.Root.User = 10;
                Empty.Fs.Root.Group = 20;
                var EmptyWriter = new FossilWriter();
                Assert.True(EmptyWriter.CheckFilesystem(Empty));
                EmptyWriter.WriteFs(Empty);
                byte[] EmptyImage = EmptyWriter.RawStream;
                Assert.Equal(MinBlocks * Bs, EmptyImage.Length);
                Assert.True(FossilReader.IsFossil(EmptyImage));
                var EmptyReader = new FossilReader(EmptyImage);
                Assert.True(EmptyReader.IsComplete);
                Assert.Empty(EmptyReader.ReadDir("/"));
                Assert.Equal("vfs", EmptyReader.VolumeName);
                Assert.True(EmptyReader.TryGetRootFsItem(out uint EU, out uint EG,
                    out uint EM));
                Assert.Equal(10u, EU);
                Assert.Equal(20u, EG);
                Assert.Equal(0x1EDu, EM);
            }
        }

        [Fact]
        public void Writer_RejectsInvalidInput()
        {
            var Plugin = new FossilFilesystemPlugin();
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
                "", ".", "..", "bad\0name", new string('x', 4097)
            })
            {
                var Bad = new LinuxFilesystem();
                Bad.Fs.Root.Items.Add(new FsFile(BadName, 0, 0, 0x1A4, new byte[] { 1 }));
                Assert.False(Check(Bad), "name should be rejected: " + BadName);
            }

            var SpaceName = new LinuxFilesystem();
            SpaceName.Fs.Root.Items.Add(new FsFile("space name.txt", 0, 0, 0x1A4,
                new byte[] { 1 }));
            Assert.True(Check(SpaceName));

            var Long255 = new LinuxFilesystem();
            Long255.Fs.Root.Items.Add(new FsFile(new string('n', 255), 0, 0, 0x1A4,
                new byte[] { 1 }));
            Assert.True(Check(Long255));

            var CaseDiff = new LinuxFilesystem();
            CaseDiff.Fs.Root.Items.Add(new FsFile("File.txt", 0, 0, 0x1A4, new byte[] { 1 }));
            CaseDiff.Fs.Root.Items.Add(new FsFile("file.txt", 0, 0, 0x1A4, new byte[] { 2 }));
            Assert.True(Check(CaseDiff));

            var Dup = new LinuxFilesystem();
            Dup.Fs.Root.Items.Add(new FsFile("same", 0, 0, 0x1A4, new byte[] { 1 }));
            Dup.Fs.Root.Items.Add(new FsFile("same", 0, 0, 0x1A4, new byte[] { 2 }));
            Assert.False(Check(Dup));

            foreach (string BadBs in new[] { "256", "600", "1000", "65536", "abc", "" })
            {
                var Bad = new LinuxFilesystem();
                Bad.SetFilesystemOption("fossil", "blocksize", BadBs);
                Bad.Fs.Root.Items.Add(new FsFile("a", 0, 0, 0x1A4, new byte[] { 1 }));
                Assert.False(Check(Bad), "blocksize should be rejected: " + BadBs);
            }

            foreach (string BadBlocks in new[] { "-1", "abc", "3" })
            {
                var Bad = new LinuxFilesystem();
                Bad.SetFilesystemOption("fossil", "blocks", BadBlocks);
                Bad.Fs.Root.Items.Add(new FsFile("a", 0, 0, 0x1A4, new byte[] { 1 }));
                Assert.False(Check(Bad), "blocks should be rejected: " + BadBlocks);
            }

            foreach (string BadLabel in new[] { "bad\0label", new string('x', 128) })
            {
                var Bad = new LinuxFilesystem();
                Bad.SetFilesystemOption("fossil", "label", BadLabel);
                Bad.Fs.Root.Items.Add(new FsFile("a", 0, 0, 0x1A4, new byte[] { 1 }));
                Assert.False(Check(Bad));
            }

            var TooSmall = new LinuxFilesystem();
            TooSmall.SetFilesystemOption("fossil", "blocksize", "4096");
            TooSmall.SetFilesystemOption("fossil", "blocks", "320");
            TooSmall.Fs.Root.Items.Add(new FsFile("huge.bin", 0, 0, 0x1A4,
                new byte[2000000]));
            Assert.False(Check(TooSmall));

            var BadFsSize = new LinuxFilesystem();
            BadFsSize.FsSize = 4096 + 1;
            BadFsSize.SetFilesystemOption("fossil", "blocksize", "4096");
            Assert.False(Check(BadFsSize));

            var SmallFsSize = new LinuxFilesystem();
            SmallFsSize.FsSize = 4 * 4096;
            SmallFsSize.SetFilesystemOption("fossil", "blocksize", "4096");
            Assert.False(Check(SmallFsSize));

            var Mismatch = new LinuxFilesystem();
            Mismatch.FsSize = 400 * 4096;
            Mismatch.SetFilesystemOption("fossil", "blocksize", "4096");
            Mismatch.SetFilesystemOption("fossil", "blocks", "200");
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
            Assert.False(FossilReader.IsFossil(null));
            Assert.False(FossilReader.IsFossil(new byte[4096]));
            byte[] Fixture = GzFixture("fossil-sample.img.gz");
            Assert.False(FossilReader.IsFossil(Fixture.Take(Fixture.Length - 1).ToArray()));
            Assert.Throws<InvalidOperationException>(() => new FossilReader(new byte[4096]));

            var Fs = new LinuxFilesystem();
            Fs.SetFilesystemOption("fossil", "blocksize", "4096");
            Fs.SetFilesystemOption("fossil", "blocks", "320");
            byte[] Unique = Encoding.ASCII.GetBytes("UNIQUE-FOSSIL-DAMAGE-CONTENT");
            Fs.Fs.Root.Items.Add(new FsFile("a.txt", 0, 0, 0x1A4, Unique));
            Fs.Fs.Root.Items.Add(new FsFile("big.bin", 0, 0, 0x1A4,
                Pattern(30000, 7, 3)));
            var Writer = new FossilWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.True(FossilFormat.TryReadHeader(Image, out FossilHeader H));
            Assert.True(FossilReader.IsFossil(Image));

            byte[] BadHeader = (byte[])Image.Clone();
            BadHeader[FossilFormat.HeaderOffset] ^= 0xFF;
            Assert.False(FossilReader.IsFossil(BadHeader));
            Assert.Throws<InvalidOperationException>(() => new FossilReader(BadHeader));

            byte[] BadSuper = (byte[])Image.Clone();
            BadSuper[(int)H.Super * H.BlockSize] ^= 0xFF;
            Assert.False(FossilReader.IsFossil(BadSuper));
            Assert.Throws<InvalidOperationException>(() => new FossilReader(BadSuper));

            var GoodReader = new FossilReader(Image);
            Assert.True(GoodReader.IsComplete);
            Assert.Equal("UNIQUE-FOSSIL-DAMAGE-CONTENT",
                Encoding.ASCII.GetString(GoodReader.Read("/a.txt")));

            byte[] BadRootLabel = (byte[])Image.Clone();
            byte[] SuperRaw = ReadSuperBlock(Image, H);
            Assert.True(FossilFormat.TryReadSuper(SuperRaw, out FossilSuper Super));
            CorruptLabelTag(BadRootLabel, H, Super.Active);
            Assert.False(FossilReader.IsFossil(BadRootLabel));

            // Damage the data block of /a.txt by locating its unique content.
            int Pos = FindBytes(Image, (int)(H.Data * H.BlockSize), Unique);
            Assert.True(Pos > 0);
            uint AAddr = (uint)(Pos / H.BlockSize - (int)H.Data);
            byte[] BadDataLabel = (byte[])Image.Clone();
            CorruptLabelTag(BadDataLabel, H, AAddr);
            Assert.True(FossilReader.IsFossil(BadDataLabel));
            var DataReader = new FossilReader(BadDataLabel);
            Assert.Null(DataReader.Read("/a.txt"));
            Assert.False(DataReader.IsComplete);

            // Damage the root metadata block (contains the "a.txt" DirEntry).
            int MetaPos = FindBytes(Image, (int)(H.Data * H.BlockSize),
                Encoding.ASCII.GetBytes("a.txt"));
            Assert.True(MetaPos > 0);
            uint MetaAddr = (uint)(MetaPos / H.BlockSize - (int)H.Data);
            byte[] BadMetaLabel = (byte[])Image.Clone();
            CorruptLabelTag(BadMetaLabel, H, MetaAddr);
            Assert.True(FossilReader.IsFossil(BadMetaLabel));
            var MetaReader = new FossilReader(BadMetaLabel);
            Assert.False(MetaReader.IsComplete);
            Assert.Empty(MetaReader.ReadDir("/"));

            // Damage the depth-1 pointer block of /big.bin (the only type-1 label).
            int Lpb = H.BlockSize / FossilFormat.LabelSize;
            uint PointerAddr = UInt32.MaxValue;
            for (uint A = 0; A < H.DataBlocks; A++)
            {
                var Block = new byte[H.BlockSize];
                long LabBlockOff = ((long)H.Label + A / (uint)Lpb) * H.BlockSize;
                Array.Copy(Image, LabBlockOff + (long)(A % (uint)Lpb) * 14,
                    Block, 0, 14);
                if (!FossilFormat.TryReadLabel(Block, 0, out FossilLabel Lab))
                    continue;
                if ((Lab.State == FossilFormat.BsAlloc) && (Lab.Type == 1))
                {
                    PointerAddr = A;
                    break;
                }
            }
            Assert.NotEqual(UInt32.MaxValue, PointerAddr);
            byte[] BadPointerLabel = (byte[])Image.Clone();
            CorruptLabelTag(BadPointerLabel, H, PointerAddr);
            var PointerReader = new FossilReader(BadPointerLabel);
            Assert.Null(PointerReader.Read("/big.bin"));
            Assert.False(PointerReader.IsComplete);
            Assert.Equal(Pattern(30000, 7, 3), GoodReader.Read("/big.bin"));
        }

        [Fact]
        public void Plugin_LoadsAndStoresViaPipeline()
        {
            byte[] Fixture = GzFixture("fossil-sample.img.gz");
            string Input = Path.Combine(Path.GetTempPath(), "nyafs_fossil_input.fossil");
            string Output = Path.Combine(Path.GetTempPath(), "nyafs_fossil_output.fossil");
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            try
            {
                File.WriteAllBytes(Input, Fixture);
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new FossilFilesystemPlugin());

                Proc.Process(Parser.ParseScript("load-fossil",
                    new[] { "load \"" + Input + "\"" }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("fossil", Fs.FilesystemFormat);
                Assert.Equal(4, Fs.Fs.Root.Items.Count);

                Proc.Process(Parser.ParseScript("store-fossil", new[]
                {
                    "store \"" + Output + "\" ramfs fossil"
                }));
                Assert.True(File.Exists(Output));
                byte[] Stored = File.ReadAllBytes(Output);
                Assert.True(FossilReader.IsFossil(Stored));
                var Reader = new FossilReader(Stored, Output);
                Assert.True(Reader.IsComplete);
                Assert.Equal("Plan 9 Fossil sample volume\r\n",
                    Encoding.UTF8.GetString(Reader.Read("/README.TXT")));
                Assert.Equal("616a3d6dca5131f335884ec371291a5b224a5b82611c8ebe7830de7f8e7dabdb",
                    Sha256Hex(Reader.Read("/BIG.BIN")));
                Assert.Equal("nested fossil note\n",
                    Encoding.UTF8.GetString(Reader.Read("/DEEP/NOTE.TXT")));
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
