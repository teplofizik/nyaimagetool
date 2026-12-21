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
    public class Ods1Tests
    {
        private static readonly DateTime FixedTime =
            new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc);

        private static byte[] GzFixture(string Name)
        {
            string FilePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ods1", Name);
            Assert.True(File.Exists(FilePath), "Missing fixture " + FilePath);
            using var Stream = File.OpenRead(FilePath);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static byte[] Pattern(int Length, int Mul = 17, int Add = 3) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * Mul + Add) & 0xFF)).ToArray();

        private static string Sha256Hex(byte[] Data) =>
            Convert.ToHexString(SHA256.HashData(Data)).ToLowerInvariant();

        private static FilesystemEntry Find(Ods1Reader Reader, string Path)
        {
            string Norm = Path.Trim('/');
            int Slash = Norm.LastIndexOf('/');
            string Dir = Slash < 0 ? "/" : "/" + Norm.Substring(0, Slash);
            string Name = Slash < 0 ? Norm : Norm.Substring(Slash + 1);
            return Reader.ReadDir(Dir).Single(E => E.ShortName == Name);
        }

        private static DateTime Utc(int Y, int Mo, int D, int H, int Mi, int S) =>
            new DateTime(Y, Mo, D, H, Mi, S, DateTimeKind.Utc);

        [Fact]
        public void Reader_ReadsIndependentFixture()
        {
            byte[] Data = GzFixture("ods1-sample.img.gz");
            Assert.Equal(1024 * 512, Data.Length);
            Assert.True(Ods1Reader.IsOds1(Data));

            var Reader = new Ods1Reader(Data, "ods1-sample.img");
            Assert.True(Reader.IsComplete);
            Assert.Equal("ODS1TEST", Reader.VolumeName);
            Assert.Equal(524288L, Reader.VolumeBytes);
            Assert.Equal(512, Reader.BlockSizeBytes);
            Assert.Equal(1024L, Reader.TotalBlocksValue);
            Assert.Equal(1024, Reader.TotalBlocksCount);
            Assert.Equal((ushort)64, Reader.MaxFiles);
            Assert.Equal(2u, Reader.IndexBitmapLbn);
            Assert.Equal((ushort)1, Reader.IndexBitmapBlocks);
            Assert.Equal((ushort)0x0101, Reader.StructureLevel);
            Assert.Equal((ushort)1, Reader.ClusterFactor);
            Assert.True(Reader.TryGetRootFsItem(out uint RootU, out uint RootG,
                out uint RootM));
            Assert.Equal(1u, RootU);
            Assert.Equal(1u, RootG);
            Assert.Equal(0x1EDu, RootM);
            Assert.Equal("ods1:4", Reader.GetDirectoryIdentity("/"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(new[] { "001001", "200200", "ROOT.TXT" },
                Root.Select(E => E.ShortName).ToArray());
            Assert.Equal(FilesystemItemType.Directory, Root[0].NodeType);
            Assert.Equal(1u, Root[0].User);
            Assert.Equal(1u, Root[0].Group);
            Assert.Equal(0x1EDu, Root[0].Mode);
            Assert.Equal(0u, Root[0].Size);
            Assert.Equal(11u, Root[0].InodeId);
            Assert.Equal(FilesystemItemType.Directory, Root[1].NodeType);
            Assert.Equal(128u, Root[1].User);
            Assert.Equal(128u, Root[1].Group);
            Assert.Equal(13u, Root[1].InodeId);
            Assert.Equal(FilesystemItemType.File, Root[2].NodeType);
            Assert.Equal(14u, Root[2].InodeId);
            Assert.Equal(10u, Root[2].Size);
            Assert.Equal(Utc(2021, 5, 6, 11, 1, 0), Root[2].Modified);
            Assert.Equal("root file\n",
                Encoding.ASCII.GetString(Reader.Read("/ROOT.TXT")));
            Assert.Equal("ods1:11", Reader.GetDirectoryIdentity("/001001"));
            Assert.Equal("ods1:13", Reader.GetDirectoryIdentity("/200200"));

            var Ufd = Reader.ReadDir("/001001");
            Assert.Equal(new[] { "BIG.BIN", "EMPTY.DAT", "HELLO.TXT", "SUB" },
                Ufd.Select(E => E.ShortName).ToArray());
            Assert.Equal(FilesystemItemType.File, Ufd[0].NodeType);
            Assert.Equal(300000u, Ufd[0].Size);
            Assert.Equal(1u, Ufd[0].User);
            Assert.Equal(1u, Ufd[0].Group);
            Assert.Equal(0x1A4u, Ufd[0].Mode);
            Assert.Equal(7u, Ufd[0].InodeId);
            Assert.Equal(Utc(2021, 5, 6, 7, 8, 9), Ufd[0].Created);
            Assert.Equal(Utc(2021, 5, 6, 10, 0, 0), Ufd[0].Modified);
            Assert.Equal(0u, Ufd[1].Size);
            Assert.Equal(0x1A4u, Ufd[1].Mode);
            Assert.Equal(8u, Ufd[1].InodeId);
            Assert.Equal(19u, Ufd[2].Size);
            Assert.Equal(6u, Ufd[2].InodeId);
            Assert.Equal(Utc(2021, 5, 6, 7, 9, 9), Ufd[2].Modified);
            Assert.Equal(FilesystemItemType.Directory, Ufd[3].NodeType);
            Assert.Equal(10u, Ufd[3].InodeId);
            Assert.Equal(0x1EDu, Ufd[3].Mode);
            byte[] Big = Reader.Read("/001001/BIG.BIN");
            Assert.Equal(300000, Big.Length);
            Assert.Equal(Pattern(300000), Big);
            Assert.Equal("89035d52c1661a1e1bf9f7829dd72201b93891ecb325b5975b7de29abd46fa2f",
                Sha256Hex(Big));
            Assert.Equal("Hello ODS-1 sample\n",
                Encoding.ASCII.GetString(Reader.Read("/001001/HELLO.TXT")));
            Assert.Empty(Reader.Read("/001001/EMPTY.DAT"));
            Assert.Equal("ods1:10", Reader.GetDirectoryIdentity("/001001/SUB"));

            var Sub = Reader.ReadDir("/001001/SUB");
            var Note = Assert.Single(Sub);
            Assert.Equal("NOTE.TXT", Note.ShortName);
            Assert.Equal(9u, Note.InodeId);
            Assert.Equal(12u, Note.Size);
            Assert.Equal(Utc(2021, 5, 6, 10, 2, 0), Note.Modified);
            Assert.Equal("nested note\n",
                Encoding.ASCII.GetString(Reader.Read("/001001/SUB/NOTE.TXT")));

            var Ufd2 = Reader.ReadDir("/200200");
            var Log = Assert.Single(Ufd2);
            Assert.Equal("LOG.TXT", Log.ShortName);
            Assert.Equal(128u, Log.User);
            Assert.Equal(128u, Log.Group);
            Assert.Equal(12u, Log.InodeId);
            Assert.Equal(10u, Log.Size);
            Assert.Equal("log entry\n",
                Encoding.ASCII.GetString(Reader.Read("/200200/LOG.TXT")));

            Assert.Null(Reader.GetDirectoryIdentity("/ROOT.TXT"));
            Assert.Empty(Reader.ReadDir("/missing"));
            Assert.Empty(Reader.ReadDir("/001001/EMPTY.DAT"));
            Assert.Null(Reader.Read("/001001"));
            Assert.Null(Reader.Read("/missing"));
            Assert.Null(Reader.ReadLink("/ROOT.TXT"));
            Assert.Null(Reader.ReadDevice("/ROOT.TXT"));

            var Plugin = new Ods1FilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data, "ods1-sample.img")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[4096], "bad.ods1")));
        }

        private static LinuxFilesystem SampleTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.SetFilesystemOption("ods1", "name", "TESTRT");
            Fs.SetFilesystemOption("ods1", "blocks", "1024");
            Fs.SetFilesystemOption("ods1", "maxfiles", "64");
            Fs.FsSize = 1024 * 512;
            Fs.Fs.Root.User = 1;
            Fs.Fs.Root.Group = 1;
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Created = FixedTime;
            Fs.Fs.Root.Modified = FixedTime.AddSeconds(10);

            var Ufd = new FsDir("001001", 1, 1, 0x1ED)
            {
                Created = FixedTime.AddSeconds(1),
                Modified = FixedTime.AddSeconds(2)
            };
            Ufd.Items.Add(new FsFile("001001/HELLO.TXT", 1, 1, 0x1A4,
                Encoding.ASCII.GetBytes("Hello ODS-1 writer\n"))
            {
                Created = FixedTime.AddSeconds(3),
                Modified = FixedTime.AddSeconds(4)
            });
            Ufd.Items.Add(new FsFile("001001/BIG.BIN", 2, 3, 0x180,
                Pattern(300000))
            {
                Created = FixedTime.AddSeconds(5),
                Modified = FixedTime.AddSeconds(6)
            });
            Ufd.Items.Add(new FsFile("001001/EMPTY.DAT", 100, 200, 0x124,
                Array.Empty<byte>())
            {
                Created = FixedTime.AddSeconds(7),
                Modified = FixedTime.AddSeconds(8)
            });
            var Sub = new FsDir("001001/SUB", 10, 20, 0x1E8)
            {
                Created = FixedTime.AddSeconds(9),
                Modified = FixedTime.AddSeconds(10)
            };
            Sub.Items.Add(new FsFile("001001/SUB/NOTE.TXT", 10, 20, 0x1A4,
                Encoding.ASCII.GetBytes("nested writer\n"))
            {
                Created = FixedTime.AddSeconds(11),
                Modified = FixedTime.AddSeconds(12)
            });
            Ufd.Items.Add(Sub);
            Fs.Fs.Root.Items.Add(Ufd);

            var Ufd2 = new FsDir("200200", 128, 128, 0x1ED)
            {
                Created = FixedTime.AddSeconds(13),
                Modified = FixedTime.AddSeconds(14)
            };
            Ufd2.Items.Add(new FsFile("200200/LOG.TXT", 128, 128, 0x1A4,
                Encoding.ASCII.GetBytes("log entry\n"))
            {
                Created = FixedTime.AddSeconds(15),
                Modified = FixedTime.AddSeconds(16)
            });
            Fs.Fs.Root.Items.Add(Ufd2);
            Fs.Fs.Root.Items.Add(new FsFile("ROOT.TXT", 5, 6, 0x1A4,
                Encoding.ASCII.GetBytes("root file\n"))
            {
                Created = FixedTime.AddSeconds(17),
                Modified = FixedTime.AddSeconds(18)
            });
            Fs.Fs.Root.Items.Add(new FsFile("ABCDEFGHI.TXT", 7, 8, 0x1A4,
                Encoding.ASCII.GetBytes("rad50 max name"))
            {
                Created = FixedTime.AddSeconds(19),
                Modified = FixedTime.AddSeconds(20)
            });
            return Fs;
        }

        [Fact]
        public void Writer_RoundTripsTreeAndVolumeMetadata()
        {
            var Fs = SampleTree();
            var Plugin = new Ods1FilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.Equal(1024 * 512, Image.Length);
            Assert.True(Ods1Reader.IsOds1(Image));

            var Reader = new Ods1Reader(Image, "written.ods1");
            Assert.True(Reader.IsComplete);
            Assert.Equal("TESTRT", Reader.VolumeName);
            Assert.Equal(524288L, Reader.VolumeBytes);
            Assert.Equal(1024L, Reader.TotalBlocksValue);
            Assert.Equal((ushort)64, Reader.MaxFiles);
            Assert.Equal((ushort)0x0101, Reader.StructureLevel);
            Assert.True(Reader.TryGetRootFsItem(out uint RootU, out uint RootG,
                out uint RootM));
            Assert.Equal(1u, RootU);
            Assert.Equal(1u, RootG);
            Assert.Equal(0x1EDu, RootM);
            Assert.Equal("ods1:4", Reader.GetDirectoryIdentity("/"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(new[] { "001001", "200200", "ABCDEFGHI.TXT", "ROOT.TXT" },
                Root.Select(E => E.ShortName).ToArray());
            Assert.Equal(4, Root.Select(E => E.InodeId).Distinct().Count());
            Assert.Equal(FilesystemItemType.Directory, Root[0].NodeType);
            Assert.Equal(FilesystemItemType.Directory, Root[1].NodeType);
            Assert.Equal(0x1EDu, Root[0].Mode);
            Assert.Equal(0x1EDu, Root[1].Mode);
            Assert.Equal(5u, Root[3].User);
            Assert.Equal(6u, Root[3].Group);
            Assert.Equal(0x1A4u, Root[3].Mode);
            Assert.Equal("root file\n",
                Encoding.ASCII.GetString(Reader.Read("/ROOT.TXT")));
            Assert.Equal("rad50 max name",
                Encoding.ASCII.GetString(Reader.Read("/ABCDEFGHI.TXT")));

            var Ufd = Reader.ReadDir("/001001");
            Assert.Equal(new[] { "BIG.BIN", "EMPTY.DAT", "HELLO.TXT", "SUB" },
                Ufd.Select(E => E.ShortName).ToArray());
            var Big = Find(Reader, "/001001/BIG.BIN");
            Assert.Equal(FilesystemItemType.File, Big.NodeType);
            Assert.Equal(2u, Big.User);
            Assert.Equal(3u, Big.Group);
            Assert.Equal(0x1A4u, Big.Mode); // ODS-1 stores default protection
            Assert.Equal(300000u, Big.Size);
            Assert.Equal(Pattern(300000), Reader.Read("/001001/BIG.BIN"));
            Assert.Equal("Hello ODS-1 writer\n",
                Encoding.ASCII.GetString(Reader.Read("/001001/HELLO.TXT")));
            Assert.Empty(Reader.Read("/001001/EMPTY.DAT"));
            Assert.Equal(0u, Find(Reader, "/001001/EMPTY.DAT").Size);

            var Hello = Find(Reader, "/001001/HELLO.TXT");
            Assert.Equal(Utc(2021, 5, 6, 7, 8, 12), Hello.Created);
            Assert.Equal(Utc(2021, 5, 6, 7, 8, 13), Hello.Modified);
            Assert.Equal("nested writer\n",
                Encoding.ASCII.GetString(Reader.Read("/001001/SUB/NOTE.TXT")));
            Assert.Equal(10u, Find(Reader, "/001001/SUB/NOTE.TXT").User);
            Assert.Equal(20u, Find(Reader, "/001001/SUB/NOTE.TXT").Group);
            Assert.Equal("log entry\n",
                Encoding.ASCII.GetString(Reader.Read("/200200/LOG.TXT")));
            Assert.Equal(128u, Find(Reader, "/200200/LOG.TXT").User);
            Assert.Equal(128u, Find(Reader, "/200200/LOG.TXT").Group);
            Assert.Null(Reader.Read("/001001"));
            Assert.Null(Reader.Read("/001001/missing"));
            Assert.Equal("ods1:" + Find(Reader, "/001001/SUB").InodeId,
                Reader.GetDirectoryIdentity("/001001/SUB"));

            // Verify UFAT and multi-pointer retrieval map of the 300000-byte file.
            var BigHeaderEntry = Find(Reader, "/001001/BIG.BIN");
            byte[] Blk = new byte[512];
            long HdrLbn = 3 + (long)BigHeaderEntry.InodeId.Value - 1;
            Array.Copy(Image, HdrLbn * 512, Blk, 0, 512);
            Assert.True(Ods1FileHeader.TryParse(Blk, out Ods1FileHeader Header));
            Assert.Equal("BIG", Header.Name);
            Assert.Equal("BIN", Header.Type);
            Assert.Equal((ushort)586, Header.EndBlock);
            Assert.Equal((ushort)586, Header.HiBlock);
            Assert.Equal((ushort)480, Header.FirstFree);
            Assert.Equal(300000L, Header.FileSize);
            Assert.Equal(3, Header.Extents.Count);
            Assert.Equal(new uint[] { 256, 256, 74 },
                Header.Extents.Select(E => E.BlockCount).ToArray());

            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(4, Imported.Fs.Root.Items.Count);
            var ImportedBig = (FsFile)Imported.Fs.Root.Items
                .OfType<FsDir>().Single(D => D.ShortFilename == "001001")
                .Items.OfType<FsFile>().Single(F => F.ShortFilename == "BIG.BIN");
            Assert.Equal(Pattern(300000), ImportedBig.Content);
        }

        [Fact]
        public void Writer_UsesAutoSizeDefaultLabelAndNormalizesNames()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.User = 2;
            Fs.Fs.Root.Group = 3;
            Fs.Fs.Root.Items.Add(new FsFile("hello.txt", 4, 5, 0x1A4,
                Encoding.ASCII.GetBytes("hello")));
            var Writer = new Ods1Writer();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.Equal(0, Image.Length % 512);
            Assert.True(Image.Length >= 256 * 512);
            Assert.True(Ods1Reader.IsOds1(Image));
            var Reader = new Ods1Reader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal("NYAVMS", Reader.VolumeName);
            Assert.Equal((ushort)32, Reader.MaxFiles);
            Assert.Equal("HELLO.TXT", Reader.ReadDir("/").Single().ShortName);
            Assert.Equal("hello", Encoding.ASCII.GetString(Reader.Read("/HELLO.TXT")));
            Assert.Equal(4u, Reader.ReadDir("/").Single().User);
            Assert.Equal(5u, Reader.ReadDir("/").Single().Group);

            var Explicit = new LinuxFilesystem();
            Explicit.SetFilesystemOption("ods1", "blocks", "512");
            Explicit.SetFilesystemOption("ods1", "maxfiles", "128");
            Explicit.SetFilesystemOption("ods1", "name", "A$B%12345678");
            Explicit.Fs.Root.User = 0;
            Explicit.Fs.Root.Group = 0;
            Explicit.Fs.Root.Items.Add(new FsFile("A$B%9.T$1", 1, 2, 0x1A4,
                new byte[] { 65 }));
            var W2 = new Ods1Writer();
            Assert.True(W2.CheckFilesystem(Explicit));
            W2.WriteFs(Explicit);
            Assert.Equal(512 * 512, W2.RawStream.Length);
            var R2 = new Ods1Reader(W2.RawStream);
            Assert.Equal("A$B%12345678", R2.VolumeName);
            Assert.Equal((ushort)128, R2.MaxFiles);
            Assert.Equal(512L, R2.TotalBlocksValue);
            Assert.Equal("A$B%9.T$1", R2.ReadDir("/").Single().ShortName);
            Assert.Equal((byte)65, R2.Read("/A$B%9.T$1").Single());
        }

        [Fact]
        public void Writer_RejectsInvalidInput()
        {
            var Plugin = new Ods1FilesystemPlugin();
            Func<LinuxFilesystem, bool> Check = Fs => Plugin.CheckFilesystem(Fs);

            var Link = new LinuxFilesystem();
            Link.Fs.Root.Items.Add(new FsLink("LINK.TXT", 0, 0, 0x1FF, "target"));
            Assert.False(Check(Link));

            var Fifo = new LinuxFilesystem();
            Fifo.Fs.Root.Items.Add(new FsFifo("PIPE", 0, 0, 0x1A4));
            Assert.False(Check(Fifo));

            var Char = new LinuxFilesystem();
            Char.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Char("C", 0, 0, 0x1B0));
            Assert.False(Check(Char));

            var Block = new LinuxFilesystem();
            Block.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Block("B", 0, 0, 0x1B0));
            Assert.False(Check(Block));

            var Sock = new LinuxFilesystem();
            Sock.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Socket("S", 0, 0, 0x1C0));
            Assert.False(Check(Sock));

            foreach (string BadName in new[]
            {
                "", ".", "..", "has space", "bad:name", "line\nbreak",
                "a.b.c", "bad!name", "ABCDEFGHIJ.TXT", "ABC.TOOLONG",
                "caf\u00e9.TXT", "BAD_NAME.TXT", "BAD-NAME.TXT",
                new string('A', 10) + ".TXT"
            })
            {
                var Bad = new LinuxFilesystem();
                Bad.Fs.Root.Items.Add(new FsFile(BadName, 0, 0, 0x1A4,
                    new byte[] { 1 }));
                Assert.False(Check(Bad), "file name should be rejected: " + BadName);
            }

            foreach (string BadDir in new[]
            {
                "", ".", "..", "has.dot", "has space", "bad:name",
                "ABCDEFGHIJ", "bad_name", "caf\u00e9", "000000"
            })
            {
                var Bad = new LinuxFilesystem();
                Bad.Fs.Root.Items.Add(new FsDir(BadDir, 0, 0, 0x1ED));
                Assert.False(Check(Bad), "directory name should be rejected: " + BadDir);
            }

            foreach (string Reserved in new[]
            {
                "INDEXF.SYS", "BITMAP.SYS", "BADBLK.SYS", "CORIMG.SYS"
            })
            {
                var Bad = new LinuxFilesystem();
                Bad.Fs.Root.Items.Add(new FsFile(Reserved, 0, 0, 0x1A4,
                    new byte[] { 1 }));
                Assert.False(Check(Bad), "reserved name should be rejected: " + Reserved);
            }

            var Dup = new LinuxFilesystem();
            Dup.Fs.Root.Items.Add(new FsFile("SAME.TXT", 0, 0, 0x1A4,
                new byte[] { 1 }));
            Dup.Fs.Root.Items.Add(new FsFile("same.txt", 0, 0, 0x1A4,
                new byte[] { 2 }));
            Assert.False(Check(Dup));

            var Collision = new LinuxFilesystem();
            Collision.Fs.Root.Items.Add(new FsDir("FOO", 0, 0, 0x1ED));
            Collision.Fs.Root.Items.Add(new FsFile("FOO", 0, 0, 0x1A4,
                new byte[] { 1 }));
            Assert.False(Check(Collision));

            var BadOwner = new LinuxFilesystem();
            BadOwner.Fs.Root.Items.Add(new FsFile("A.TXT", 256, 0, 0x1A4,
                new byte[] { 1 }));
            Assert.False(Check(BadOwner));

            var BadGroup = new LinuxFilesystem();
            BadGroup.Fs.Root.User = 256;
            Assert.False(Check(BadGroup));

            foreach (string BadLabel in new[]
            {
                "", new string('A', 13), "BAD\nLABEL", "caf\u00e9"
            })
            {
                var Bad = new LinuxFilesystem();
                Bad.SetFilesystemOption("ods1", "name", BadLabel);
                Assert.False(Check(Bad), "label should be rejected: " + BadLabel);
            }

            foreach (string BadMax in new[] { "-1", "abc", "65536" })
            {
                var Bad = new LinuxFilesystem();
                Bad.SetFilesystemOption("ods1", "maxfiles", BadMax);
                Bad.Fs.Root.Items.Add(new FsFile("A.TXT", 0, 0, 0x1A4,
                    new byte[] { 1 }));
                Assert.False(Check(Bad), "maxfiles should be rejected: " + BadMax);
            }

            var MaxTooSmall = new LinuxFilesystem();
            MaxTooSmall.SetFilesystemOption("ods1", "maxfiles", "5");
            MaxTooSmall.Fs.Root.Items.Add(new FsFile("A.TXT", 0, 0, 0x1A4,
                new byte[] { 1 }));
            Assert.False(Check(MaxTooSmall));

            foreach (string BadBlocks in new[] { "-1", "abc", "65536" })
            {
                var Bad = new LinuxFilesystem();
                Bad.SetFilesystemOption("ods1", "blocks", BadBlocks);
                Bad.Fs.Root.Items.Add(new FsFile("A.TXT", 0, 0, 0x1A4,
                    new byte[] { 1 }));
                Assert.False(Check(Bad), "blocks should be rejected: " + BadBlocks);
            }

            var BadFsSize = new LinuxFilesystem();
            BadFsSize.FsSize = 3000;
            BadFsSize.Fs.Root.Items.Add(new FsFile("A.TXT", 0, 0, 0x1A4,
                new byte[] { 1 }));
            Assert.False(Check(BadFsSize));

            var SmallFsSize = new LinuxFilesystem();
            SmallFsSize.FsSize = 16 * 512;
            SmallFsSize.Fs.Root.Items.Add(new FsFile("A.TXT", 0, 0, 0x1A4,
                new byte[10000]));
            Assert.False(Check(SmallFsSize));

            var Mismatch = new LinuxFilesystem();
            Mismatch.FsSize = 256 * 512;
            Mismatch.SetFilesystemOption("ods1", "blocks", "257");
            Mismatch.Fs.Root.Items.Add(new FsFile("A.TXT", 0, 0, 0x1A4,
                new byte[] { 1 }));
            Assert.False(Check(Mismatch));

            var Deep = new LinuxFilesystem();
            FsDir Current = Deep.Fs.Root;
            for (int I = 0; I < 65; I++)
            {
                var Next = new FsDir("D" + I, 0, 0, 0x1ED);
                Current.Items.Add(Next);
                Current = Next;
            }
            Assert.False(Check(Deep));

            var TooBig = new LinuxFilesystem();
            TooBig.SetFilesystemOption("ods1", "blocks", "32");
            TooBig.Fs.Root.Items.Add(new FsFile("A.BIN", 0, 0, 0x1A4,
                new byte[20000]));
            Assert.False(Check(TooBig));
        }

        [Fact]
        public void Reader_DetectsAndHandlesDamage()
        {
            Assert.False(Ods1Reader.IsOds1(null));
            Assert.False(Ods1Reader.IsOds1(new byte[4096]));
            byte[] Fixture = GzFixture("ods1-sample.img.gz");
            Assert.False(Ods1Reader.IsOds1(Fixture.Take(Fixture.Length - 1).ToArray()));
            Assert.Throws<InvalidOperationException>(() => new Ods1Reader(new byte[4096]));

            byte[] BadHome2 = (byte[])Fixture.Clone();
            BadHome2[512 + 510] ^= 0x55;
            Assert.False(Ods1Reader.IsOds1(BadHome2));
            Assert.Throws<InvalidOperationException>(() => new Ods1Reader(BadHome2));

            byte[] BadHome1 = (byte[])Fixture.Clone();
            BadHome1[512 + 58] ^= 0x55;
            Assert.False(Ods1Reader.IsOds1(BadHome1));
            Assert.Throws<InvalidOperationException>(() => new Ods1Reader(BadHome1));

            byte[] BadFormat = (byte[])Fixture.Clone();
            BadFormat[512 + 496] = (byte)'X';
            byte[] Hb = new byte[512];
            Array.Copy(BadFormat, 512, Hb, 0, 512);
            Ods1Format.UpdateChecksum(Hb);
            Array.Copy(Hb, 0, BadFormat, 512, 512);
            Assert.False(Ods1Reader.IsOds1(BadFormat));

            byte[] BadLevel = (byte[])Fixture.Clone();
            Ods1Format.WriteU16(BadLevel, 512 + 12, 0x0201);
            byte[] Lb = new byte[512];
            Array.Copy(BadLevel, 512, Lb, 0, 512);
            Ods1Format.WriteU16(Lb, 58, Ods1Format.Checksum(Lb, 29));
            Ods1Format.UpdateChecksum(Lb);
            Array.Copy(Lb, 0, BadLevel, 512, 512);
            Assert.False(Ods1Reader.IsOds1(BadLevel));

            // MFD header is file #4 at LBN 3+4-1 = 6.
            byte[] BadMfd = (byte[])Fixture.Clone();
            BadMfd[6 * 512 + 510] ^= 0x55;
            Assert.False(Ods1Reader.IsOds1(BadMfd));
            Assert.Throws<InvalidOperationException>(() => new Ods1Reader(BadMfd));

            // A damaged child header makes the directory incomplete but keeps
            // the volume readable. HELLO.TXT is file #6 at LBN 3+6-1 = 8.
            byte[] BadChild = (byte[])Fixture.Clone();
            BadChild[8 * 512 + 510] ^= 0x55;
            Assert.True(Ods1Reader.IsOds1(BadChild));
            var Damaged = new Ods1Reader(BadChild);
            Assert.False(Damaged.IsComplete);
            Assert.DoesNotContain(Damaged.ReadDir("/001001"),
                E => E.ShortName == "HELLO.TXT");
            Assert.Equal("nested note\n",
                Encoding.ASCII.GetString(Damaged.Read("/001001/SUB/NOTE.TXT")));

            byte[] Truncated = Fixture.Take(4 * 512).ToArray();
            Assert.False(Ods1Reader.IsOds1(Truncated));
            Assert.Throws<InvalidOperationException>(() => new Ods1Reader(Truncated));

            // Out-of-range data pointer: Read reports failure/incomplete.
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("A.TXT", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("data")));
            var W = new Ods1Writer();
            Assert.True(W.CheckFilesystem(Fs));
            W.WriteFs(Fs);
            byte[] Good = W.RawStream;
            var GoodReader = new Ods1Reader(Good);
            Assert.True(GoodReader.IsComplete);
            Assert.Equal("data", Encoding.ASCII.GetString(GoodReader.Read("/A.TXT")));
            byte[] BadPtr = (byte[])Good.Clone();
            // Header #6 at LBN 8, map pointer at 92+10: count=0, set LBN high/mid bytes.
            int Map = 8 * 512 + 92 + 10;
            BadPtr[Map] = 0x7F;
            byte[] HdrBuf = new byte[512];
            Array.Copy(BadPtr, 8 * 512, HdrBuf, 0, 512);
            Ods1Format.UpdateChecksum(HdrBuf);
            Array.Copy(HdrBuf, 0, BadPtr, 8 * 512, 512);
            var BadPtrReader = new Ods1Reader(BadPtr);
            Assert.Null(BadPtrReader.Read("/A.TXT"));
            Assert.False(BadPtrReader.IsComplete);
        }

        [Fact]
        public void Plugin_LoadsAndStoresViaPipeline()
        {
            byte[] Fixture = GzFixture("ods1-sample.img.gz");
            string Input = Path.Combine(Path.GetTempPath(), "nyafs_ods1_input.ods1");
            string Output = Path.Combine(Path.GetTempPath(), "nyafs_ods1_output.ods1");
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            try
            {
                File.WriteAllBytes(Input, Fixture);
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new Ods1FilesystemPlugin());

                Proc.Process(Parser.ParseScript("load-ods1",
                    new[] { "load \"" + Input + "\"" }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("ods1", Fs.FilesystemFormat);
                Assert.Equal(3, Fs.Fs.Root.Items.Count);

                Proc.Process(Parser.ParseScript("store-ods1", new[]
                {
                    "store \"" + Output + "\" ramfs ods1"
                }));
                Assert.True(File.Exists(Output));
                byte[] Stored = File.ReadAllBytes(Output);
                Assert.True(Ods1Reader.IsOds1(Stored));
                var Reader = new Ods1Reader(Stored, Output);
                Assert.True(Reader.IsComplete);
                Assert.Equal("Hello ODS-1 sample\n",
                    Encoding.ASCII.GetString(Reader.Read("/001001/HELLO.TXT")));
                Assert.Equal(Pattern(300000), Reader.Read("/001001/BIG.BIN"));
                Assert.Equal("nested note\n",
                    Encoding.ASCII.GetString(Reader.Read("/001001/SUB/NOTE.TXT")));
                Assert.Equal("log entry\n",
                    Encoding.ASCII.GetString(Reader.Read("/200200/LOG.TXT")));
                Assert.Equal("root file\n",
                    Encoding.ASCII.GetString(Reader.Read("/ROOT.TXT")));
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
