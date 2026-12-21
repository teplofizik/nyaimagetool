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
    public class Ods2Tests
    {
        private static readonly DateTime FixedTime =
            new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc);

        private static byte[] GzFixture(string Name)
        {
            string FilePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ods2", Name);
            Assert.True(File.Exists(FilePath), "Missing fixture " + FilePath);
            using var Stream = File.OpenRead(FilePath);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static byte[] Pattern(int Length, int Mul = 13, int Add = 7) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * Mul + Add) & 0xFF)).ToArray();

        private static string Sha256Hex(byte[] Data) =>
            Convert.ToHexString(SHA256.HashData(Data)).ToLowerInvariant();

        private static FilesystemEntry Find(Ods2Reader Reader, string Path)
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
            byte[] Data = GzFixture("ods2-sample.img.gz");
            Assert.Equal(512 * 512, Data.Length);
            Assert.True(Ods2Reader.IsOds2(Data));

            var Reader = new Ods2Reader(Data, "ods2-sample.img");
            Assert.True(Reader.IsComplete);
            Assert.Equal("FOSSILODS", Reader.VolumeName);
            Assert.Equal(262144L, Reader.VolumeBytes);
            Assert.Equal(512, Reader.BlockSizeBytes);
            Assert.Equal(512L, Reader.TotalBlocksValue);
            Assert.Equal(512, Reader.TotalBlocksCount);
            Assert.Equal(64u, Reader.MaxFiles);
            Assert.Equal((ushort)5, Reader.ReservedFiles);
            Assert.Equal((ushort)0x0201, Reader.StructureLevel);
            Assert.Equal(1u, Reader.HomeBlockLbn);
            Assert.Equal(4u, Reader.IndexBitmapLbn);
            Assert.Equal((ushort)1, Reader.IndexBitmapBlocks);
            Assert.Equal((ushort)1, Reader.ClusterFactor);
            Assert.True(Reader.TryGetRootFsItem(out uint RootU, out uint RootG,
                out uint RootM));
            Assert.Equal(100u, RootU);
            Assert.Equal(200u, RootG);
            Assert.Equal(0x1EDu, RootM);
            Assert.Equal("ods2:4", Reader.GetDirectoryIdentity("/"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(new[] { "BIG.BIN", "DEEP", "EMPTY.DAT", "README.TXT" },
                Root.Select(E => E.ShortName).ToArray());
            Assert.Equal(FilesystemItemType.File, Root[0].NodeType);
            Assert.Equal(500u, Root[0].User);
            Assert.Equal(600u, Root[0].Group);
            Assert.Equal(0x1A0u, Root[0].Mode);
            Assert.Equal(100000u, Root[0].Size);
            Assert.Equal(8u, Root[0].InodeId);
            Assert.Equal(Utc(2021, 5, 6, 7, 8, 9), Root[0].Created);
            Assert.Equal(Utc(2021, 5, 6, 10, 0, 0), Root[0].Modified);
            Assert.Equal(FilesystemItemType.Directory, Root[1].NodeType);
            Assert.Equal(10u, Root[1].User);
            Assert.Equal(20u, Root[1].Group);
            Assert.Equal(0x1EDu, Root[1].Mode);
            Assert.Equal(0u, Root[1].Size);
            Assert.Equal(0u, Root[2].Size);
            Assert.Equal(0x1A4u, Root[2].Mode);
            Assert.Equal(100u, Root[3].User);
            Assert.Equal(200u, Root[3].Group);
            Assert.Equal(29u, Root[3].Size);
            Assert.Equal(Utc(2021, 5, 6, 7, 9, 9), Root[3].Modified);
            Assert.Equal("read only ods2\n",
                Encoding.ASCII.GetString(Reader.Read("/DEEP/RO.DAT")));
            Assert.Equal("nested ods2 note\n",
                Encoding.ASCII.GetString(Reader.Read("/DEEP/NOTE.TXT")));
            Assert.Equal("OpenVMS ODS-2 sample volume\r\n",
                Encoding.ASCII.GetString(Reader.Read("/README.TXT")));
            Assert.Empty(Reader.Read("/EMPTY.DAT"));
            byte[] Big = Reader.Read("/BIG.BIN");
            Assert.Equal(100000, Big.Length);
            Assert.Equal(Pattern(100000), Big);
            Assert.Equal("6d3cadb48a488fb8e111b51faee441f2603a80e81ef39f4ce31bb6ac52e0fa50",
                Sha256Hex(Big));

            var Deep = Reader.ReadDir("/DEEP");
            Assert.Equal(new[] { "NOTE.TXT", "RO.DAT", "SUB" },
                Deep.Select(E => E.ShortName).ToArray());
            Assert.Equal(FilesystemItemType.File, Deep[0].NodeType);
            Assert.Equal(10u, Deep[0].InodeId);
            Assert.Equal(FilesystemItemType.Directory, Deep[2].NodeType);
            Assert.Equal(FilesystemItemType.File, Deep[1].NodeType);
            Assert.Equal(0x124u, Deep[1].Mode);
            Assert.Equal(10u, Deep[1].User);
            Assert.Equal(20u, Deep[1].Group);
            Assert.Equal(Utc(2021, 5, 6, 13, 0, 0), Deep[1].Modified);
            Assert.Equal("ods2:9", Reader.GetDirectoryIdentity("/DEEP"));
            Assert.Equal("ods2:12", Reader.GetDirectoryIdentity("/DEEP/SUB"));
            Assert.Null(Reader.GetDirectoryIdentity("/README.TXT"));
            Assert.Empty(Reader.ReadDir("/DEEP/SUB"));
            Assert.Empty(Reader.ReadDir("/missing"));
            Assert.Null(Reader.Read("/DEEP"));
            Assert.Null(Reader.Read("/missing"));
            Assert.Null(Reader.ReadLink("/README.TXT"));
            Assert.Null(Reader.ReadDevice("/README.TXT"));

            var Plugin = new Ods2FilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data, "ods2-sample.img")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[4096], "bad.ods2")));
        }

        private static LinuxFilesystem SampleTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.SetFilesystemOption("ods2", "name", "TESTVMS");
            Fs.SetFilesystemOption("ods2", "maxfiles", "64");
            Fs.FsSize = 1024 * 512;
            Fs.Fs.Root.User = 100;
            Fs.Fs.Root.Group = 200;
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Created = FixedTime;
            Fs.Fs.Root.Modified = FixedTime.AddSeconds(10);

            Fs.Fs.Root.Items.Add(new FsFile("README.TXT", 100, 200, 0x1A4,
                Encoding.ASCII.GetBytes("OpenVMS ODS-2 roundtrip\r\n"))
            {
                Created = FixedTime.AddSeconds(1),
                Modified = FixedTime.AddSeconds(2)
            });
            Fs.Fs.Root.Items.Add(new FsFile("ABCDEFGHIJKLMNOPQRSTUVWXYZ.TXT",
                100, 200, 0x1A4, Encoding.ASCII.GetBytes("long name"))
            {
                Created = FixedTime.AddSeconds(3),
                Modified = FixedTime.AddSeconds(4)
            });
            Fs.Fs.Root.Items.Add(new FsFile("BIG.BIN", 500, 600, 0x1A0,
                Pattern(300000))
            {
                Created = FixedTime.AddMinutes(1),
                Modified = FixedTime.AddMinutes(2)
            });
            Fs.Fs.Root.Items.Add(new FsFile("EMPTY.DAT", 0, 0, 0x1A4,
                Array.Empty<byte>())
            {
                Created = FixedTime.AddSeconds(5),
                Modified = FixedTime.AddSeconds(6)
            });
            Fs.Fs.Root.Items.Add(new FsFile("README", 10, 20, 0x124,
                Encoding.ASCII.GetBytes("type-less"))
            {
                Created = FixedTime.AddSeconds(7),
                Modified = FixedTime.AddSeconds(8)
            });

            var Dir = new FsDir("DIR", 7, 8, 0x1ED)
            {
                Created = FixedTime.AddSeconds(20),
                Modified = FixedTime.AddSeconds(21)
            };
            Dir.Items.Add(new FsFile("DIR/NESTED.TXT", 7, 8, 0x1A4,
                Encoding.ASCII.GetBytes("nested file\n"))
            {
                Created = FixedTime.AddSeconds(22),
                Modified = FixedTime.AddSeconds(23)
            });
            var Sub = new FsDir("DIR/SUB", 9, 10, 0x1E8)
            {
                Created = FixedTime.AddSeconds(24),
                Modified = FixedTime.AddSeconds(25)
            };
            Sub.Items.Add(new FsFile("DIR/SUB/DEEP.DAT", 9, 10, 0x1A0,
                new byte[] { 1, 2, 3, 4, 5 })
            {
                Created = FixedTime.AddSeconds(26),
                Modified = FixedTime.AddSeconds(27)
            });
            Dir.Items.Add(Sub);
            Fs.Fs.Root.Items.Add(Dir);
            Fs.Fs.Root.Items.Add(new FsDir("EMPTYDIR", 0, 0, 0x1ED)
            {
                Created = FixedTime.AddSeconds(30),
                Modified = FixedTime.AddSeconds(31)
            });
            return Fs;
        }

        [Fact]
        public void Writer_RoundTripsTreeAndVolumeMetadata()
        {
            var Fs = SampleTree();
            var Plugin = new Ods2FilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.Equal(1024 * 512, Image.Length);
            Assert.True(Ods2Reader.IsOds2(Image));

            var Reader = new Ods2Reader(Image, "written.ods2");
            Assert.True(Reader.IsComplete);
            Assert.Equal("TESTVMS", Reader.VolumeName);
            Assert.Equal(524288L, Reader.VolumeBytes);
            Assert.Equal(1024L, Reader.TotalBlocksValue);
            Assert.Equal(64u, Reader.MaxFiles);
            Assert.Equal((ushort)5, Reader.ReservedFiles);
            Assert.Equal(0x0201, Reader.StructureLevel);
            Assert.Equal(1u, Reader.HomeBlockLbn);
            Assert.Equal(4u, Reader.IndexBitmapLbn);
            Assert.Equal((ushort)1, Reader.IndexBitmapBlocks);
            Assert.True(Reader.TryGetRootFsItem(out uint RootU, out uint RootG,
                out uint RootM));
            Assert.Equal(100u, RootU);
            Assert.Equal(200u, RootG);
            Assert.Equal(0x1EDu, RootM);
            Assert.Equal("ods2:4", Reader.GetDirectoryIdentity("/"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(new[]
            {
                "ABCDEFGHIJKLMNOPQRSTUVWXYZ.TXT", "BIG.BIN", "DIR",
                "EMPTY.DAT", "EMPTYDIR", "README", "README.TXT"
            }, Root.Select(E => E.ShortName).ToArray());
            Assert.Equal(7, Root.Select(E => E.InodeId).Distinct().Count());

            var Long = Find(Reader, "/ABCDEFGHIJKLMNOPQRSTUVWXYZ.TXT");
            Assert.Equal(FilesystemItemType.File, Long.NodeType);
            Assert.Equal(100u, Long.User);
            Assert.Equal(200u, Long.Group);
            Assert.Equal(0x1A4u, Long.Mode);
            Assert.Equal(9u, Long.Size);
            Assert.Equal(Utc(2021, 5, 6, 7, 8, 12), Long.Created);
            Assert.Equal(Utc(2021, 5, 6, 7, 8, 13), Long.Modified);
            Assert.Equal("long name", Encoding.ASCII.GetString(
                Reader.Read("/ABCDEFGHIJKLMNOPQRSTUVWXYZ.TXT")));

            var Big = Find(Reader, "/BIG.BIN");
            Assert.Equal(500u, Big.User);
            Assert.Equal(600u, Big.Group);
            Assert.Equal(0x1A0u, Big.Mode);
            Assert.Equal(300000u, Big.Size);
            Assert.Equal(Pattern(300000), Reader.Read("/BIG.BIN"));

            var Empty = Find(Reader, "/EMPTY.DAT");
            Assert.Equal(0u, Empty.Size);
            Assert.Empty(Reader.Read("/EMPTY.DAT"));
            Assert.Equal(0x1A4u, Empty.Mode);

            var NoType = Find(Reader, "/README");
            Assert.Equal(0x124u, NoType.Mode);
            Assert.Equal("type-less", Encoding.ASCII.GetString(Reader.Read("/README")));

            var Readme = Find(Reader, "/README.TXT");
            Assert.Equal(0x1A4u, Readme.Mode);
            Assert.Equal("OpenVMS ODS-2 roundtrip\r\n",
                Encoding.ASCII.GetString(Reader.Read("/README.TXT")));

            var DirEntry = Find(Reader, "/DIR");
            Assert.Equal(FilesystemItemType.Directory, DirEntry.NodeType);
            Assert.Equal(0x1EDu, DirEntry.Mode);
            Assert.Equal(7u, DirEntry.User);
            Assert.Equal(8u, DirEntry.Group);
            Assert.Equal("ods2:" + DirEntry.InodeId,
                Reader.GetDirectoryIdentity("/DIR"));
            Assert.Equal("nested file\n",
                Encoding.ASCII.GetString(Reader.Read("/DIR/NESTED.TXT")));
            Assert.Equal(new byte[] { 1, 2, 3, 4, 5 },
                Reader.Read("/DIR/SUB/DEEP.DAT"));
            Assert.Empty(Reader.ReadDir("/EMPTYDIR"));
            Assert.Empty(Reader.ReadDir("/DIR/SUB/EMPTY"));
            Assert.Null(Reader.Read("/DIR"));
            Assert.Null(Reader.Read("/DIR/missing"));

            // Long file names use the 66-byte extension field of the ident area.
            int HeaderLbn = 5 + 7 - 1; // file #7: long-named second user file
            byte[] HeaderBlock = new byte[512];
            Array.Copy(Image, HeaderLbn * 512, HeaderBlock, 0, 512);
            Assert.True(Ods2FileHeader.TryParse(HeaderBlock, out Ods2FileHeader Header));
            Assert.Equal("ABCDEFGHIJKLMNOPQRSTUVWXYZ.TXT;1", Header.IdentFileName);
            Assert.Equal(7u, Header.Fid.FileNumber);
            Assert.Equal((ushort)1, Header.Fid.Seq);

            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(7, Imported.Fs.Root.Items.Count);
            var ImportedBig = (FsFile)Imported.Fs.Root.Items.Single(
                I => I.ShortFilename == "BIG.BIN");
            Assert.Equal(Pattern(300000), ImportedBig.Content);
        }

        [Fact]
        public void Writer_UsesAutoSizeAndDefaultLabel()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FsFile("HELLO.TXT", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("hello")));
            var Writer = new Ods2Writer();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.Equal(0, Image.Length % 512);
            Assert.True(Image.Length >= 64 * 512);
            Assert.True(Ods2Reader.IsOds2(Image));
            var Reader = new Ods2Reader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal("NYAVMS", Reader.VolumeName);
            Assert.Equal(64u, Reader.MaxFiles);
            Assert.Equal("hello", Encoding.ASCII.GetString(Reader.Read("/HELLO.TXT")));
            Assert.Single(Reader.ReadDir("/"));

            var Explicit = new LinuxFilesystem();
            Explicit.SetFilesystemOption("ods2", "blocks", "2048");
            Explicit.SetFilesystemOption("ods2", "maxfiles", "128");
            Explicit.SetFilesystemOption("ods2", "name", "MYVOL");
            Explicit.Fs.Root.Items.Add(new FsFile("A$B_C-D.TXT", 1, 2, 0x1A4,
                new byte[] { 65 }));
            var W2 = new Ods2Writer();
            Assert.True(W2.CheckFilesystem(Explicit));
            W2.WriteFs(Explicit);
            Assert.Equal(2048 * 512, W2.RawStream.Length);
            var R2 = new Ods2Reader(W2.RawStream);
            Assert.Equal("MYVOL", R2.VolumeName);
            Assert.Equal(2048L, R2.TotalBlocksValue);
            Assert.Equal(128u, R2.MaxFiles);
            Assert.Equal("A$B_C-D.TXT", R2.ReadDir("/").Single().ShortName);
            Assert.Equal((byte)65, R2.Read("/A$B_C-D.TXT").Single());
        }

        [Fact]
        public void Writer_RejectsInvalidInput()
        {
            var Plugin = new Ods2FilesystemPlugin();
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
                "", ".", "..", "has space", "bad:name", "line\nbreak", "a.b.c",
                "bad!name", new string('a', 40), "ABC." + new string('t', 40),
                "caf\u00e9.TXT"
            })
            {
                var Bad = new LinuxFilesystem();
                Bad.Fs.Root.Items.Add(new FsFile(BadName, 0, 0, 0x1A4,
                    new byte[] { 1 }));
                Assert.False(Check(Bad), "file name should be rejected: " + BadName);
            }

            foreach (string BadDir in new[] { "has.dot", "bad name", "bad:name" })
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

            var BadOwner = new LinuxFilesystem();
            BadOwner.Fs.Root.Items.Add(new FsFile("A.TXT", 65536, 0, 0x1A4,
                new byte[] { 1 }));
            Assert.False(Check(BadOwner));

            var BadGroup = new LinuxFilesystem();
            BadGroup.Fs.Root.User = 70000;
            Assert.False(Check(BadGroup));

            foreach (string BadLabel in new[]
            {
                new string('A', 13), "BAD\nLABEL", "caf\u00e9"
            })
            {
                var Bad = new LinuxFilesystem();
                Bad.SetFilesystemOption("ods2", "name", BadLabel);
                Assert.False(Check(Bad), "label should be rejected: " + BadLabel);
            }

            foreach (string BadMax in new[] { "-1", "abc", "16777216" })
            {
                var Bad = new LinuxFilesystem();
                Bad.SetFilesystemOption("ods2", "maxfiles", BadMax);
                Bad.Fs.Root.Items.Add(new FsFile("A.TXT", 0, 0, 0x1A4,
                    new byte[] { 1 }));
                Assert.False(Check(Bad), "maxfiles should be rejected: " + BadMax);
            }

            foreach (string BadBlocks in new[] { "-1", "abc" })
            {
                var Bad = new LinuxFilesystem();
                Bad.SetFilesystemOption("ods2", "blocks", BadBlocks);
                Bad.Fs.Root.Items.Add(new FsFile("A.TXT", 0, 0, 0x1A4,
                    new byte[] { 1 }));
                Assert.False(Check(Bad), "blocks should be rejected: " + BadBlocks);
            }

            var MaxTooSmall = new LinuxFilesystem();
            MaxTooSmall.SetFilesystemOption("ods2", "maxfiles", "5");
            MaxTooSmall.Fs.Root.Items.Add(new FsFile("A.TXT", 0, 0, 0x1A4,
                new byte[] { 1 }));
            Assert.False(Check(MaxTooSmall));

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
            Mismatch.FsSize = 128 * 512;
            Mismatch.SetFilesystemOption("ods2", "blocks", "129");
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
            TooBig.SetFilesystemOption("ods2", "blocks", "32");
            TooBig.Fs.Root.Items.Add(new FsFile("A.BIN", 0, 0, 0x1A4,
                new byte[20000]));
            Assert.False(Check(TooBig));
        }

        [Fact]
        public void Reader_DetectsAndHandlesDamage()
        {
            Assert.False(Ods2Reader.IsOds2(null));
            Assert.False(Ods2Reader.IsOds2(new byte[4096]));
            byte[] Fixture = GzFixture("ods2-sample.img.gz");
            Assert.False(Ods2Reader.IsOds2(Fixture.Take(Fixture.Length - 1).ToArray()));
            Assert.Throws<InvalidOperationException>(() => new Ods2Reader(new byte[4096]));

            byte[] BadHome = (byte[])Fixture.Clone();
            BadHome[512 + 510] ^= 0x55;
            BadHome[2 * 512 + 510] ^= 0x55;
            Assert.False(Ods2Reader.IsOds2(BadHome));
            Assert.Throws<InvalidOperationException>(() => new Ods2Reader(BadHome));

            byte[] BadFormat = (byte[])Fixture.Clone();
            for (int H = 1; H <= 2; H++)
            {
                BadFormat[H * 512 + 496] = (byte)'X';
                Ods2Format.WriteU16(BadFormat, H * 512 + 510,
                    Ods2Format.Checksum(BadFormat.AsSpan(H * 512, 512).ToArray(), 255));
            }
            Assert.False(Ods2Reader.IsOds2(BadFormat));

            byte[] BadIndex = (byte[])Fixture.Clone();
            // Index header is file #1 at LBN 4+1 = 5.
            BadIndex[5 * 512 + 510] ^= 0x55;
            Assert.False(Ods2Reader.IsOds2(BadIndex));
            Assert.Throws<InvalidOperationException>(() => new Ods2Reader(BadIndex));

            byte[] BadRoot = (byte[])Fixture.Clone();
            // MFD header is file #4 at LBN 5+4-1 = 8.
            BadRoot[8 * 512 + 510] ^= 0x55;
            Assert.Throws<InvalidOperationException>(() => new Ods2Reader(BadRoot));

            // A corrupt child header makes the directory incomplete but does not
            // prevent opening the volume.
            byte[] BadChild = (byte[])Fixture.Clone();
            // README.TXT is file #6 at header LBN 10.
            BadChild[10 * 512 + 510] ^= 0x55;
            Assert.True(Ods2Reader.IsOds2(BadChild));
            var Damaged = new Ods2Reader(BadChild);
            Assert.False(Damaged.IsComplete);
            Assert.DoesNotContain(Damaged.ReadDir("/"),
                E => E.ShortName == "README.TXT");
            Assert.Equal("read only ods2\n",
                Encoding.ASCII.GetString(Damaged.Read("/DEEP/RO.DAT")));

            // A directory whose first block cannot be mapped becomes incomplete.
            var Fs = new LinuxFilesystem();
            var Dir = new FsDir("DIR", 0, 0, 0x1ED);
            Dir.Items.Add(new FsFile("DIR/A.TXT", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("a")));
            Fs.Fs.Root.Items.Add(Dir);
            var Writer = new Ods2Writer();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            byte[] Good = Writer.RawStream;
            var GoodReader = new Ods2Reader(Good);
            Assert.True(GoodReader.IsComplete);
            Assert.Equal("a", Encoding.ASCII.GetString(GoodReader.Read("/DIR/A.TXT")));
            Assert.True(Ods2FileHeader.TryParse(Good.AsSpan(10 * 512, 512).ToArray(),
                out _));

            // Truncated image (whole blocks) does not crash IsOds2.
            byte[] Short = Fixture.Take(5 * 512).ToArray();
            Assert.False(Ods2Reader.IsOds2(Short));
        }

        [Fact]
        public void Plugin_LoadsAndStoresViaPipeline()
        {
            byte[] Fixture = GzFixture("ods2-sample.img.gz");
            string Input = Path.Combine(Path.GetTempPath(), "nyafs_ods2_input.ods2");
            string Output = Path.Combine(Path.GetTempPath(), "nyafs_ods2_output.ods2");
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            try
            {
                File.WriteAllBytes(Input, Fixture);
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new Ods2FilesystemPlugin());

                Proc.Process(Parser.ParseScript("load-ods2",
                    new[] { "load \"" + Input + "\"" }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("ods2", Fs.FilesystemFormat);
                Assert.Equal(4, Fs.Fs.Root.Items.Count);

                Proc.Process(Parser.ParseScript("store-ods2", new[]
                {
                    "store \"" + Output + "\" ramfs ods2"
                }));
                Assert.True(File.Exists(Output));
                byte[] Stored = File.ReadAllBytes(Output);
                Assert.True(Ods2Reader.IsOds2(Stored));
                var Reader = new Ods2Reader(Stored, Output);
                Assert.True(Reader.IsComplete);
                Assert.Equal("OpenVMS ODS-2 sample volume\r\n",
                    Encoding.ASCII.GetString(Reader.Read("/README.TXT")));
                Assert.Equal(Pattern(100000), Reader.Read("/BIG.BIN"));
                Assert.Equal("nested ods2 note\n",
                    Encoding.ASCII.GetString(Reader.Read("/DEEP/NOTE.TXT")));
                Assert.Equal("read only ods2\n",
                    Encoding.ASCII.GetString(Reader.Read("/DEEP/RO.DAT")));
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
