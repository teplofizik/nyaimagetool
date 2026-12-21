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
    public class FatxTests
    {
        private static readonly DateTime FixedTime =
            new DateTime(2021, 5, 6, 7, 8, 10, DateTimeKind.Utc);

        private static byte[] GzFixture(string Name)
        {
            string FilePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "fatx", Name);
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

        private static FilesystemEntry Find(FatxReader Reader, string Path)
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
            byte[] Data = GzFixture("fatx-sample.img.gz");
            Assert.Equal(1024 * 1024, Data.Length);
            Assert.True(FatxReader.IsFatx(Data));

            var Reader = new FatxReader(Data, "fatx-sample.img");
            Assert.True(Reader.IsComplete);
            Assert.Equal("FATX", Reader.VolumeName);
            Assert.Equal(0x12345678u, Reader.VolumeId);
            Assert.Equal(1024L * 1024L, Reader.VolumeBytes);
            Assert.Equal(512, Reader.BlockSizeBytes);
            Assert.Equal(2048L, Reader.TotalBlocksValue);
            Assert.Equal(8u, Reader.SectorsPerCluster);
            Assert.Equal(4096, Reader.ClusterBytes);
            Assert.Equal(1u, Reader.RootCluster);
            Assert.True(Reader.IsFat16);
            Assert.Equal(4096L, Reader.FatSize);
            Assert.True(Reader.TryGetRootFsItem(out uint RootU, out uint RootG,
                out uint RootM));
            Assert.Equal(0u, RootU);
            Assert.Equal(0u, RootG);
            Assert.Equal(0x1EDu, RootM);
            Assert.Equal("fatx:1", Reader.GetDirectoryIdentity("/"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(new[] { "BIG.BIN", "EMPTY.DAT", "HELLO.TXT", "READONLY.TXT", "SUB" },
                Root.Select(E => E.ShortName).ToArray());
            Assert.Equal(FilesystemItemType.File, Root[0].NodeType);
            Assert.Equal(300000u, Root[0].Size);
            Assert.Equal(0x1A4u, Root[0].Mode);
            Assert.Equal(2u, Root[0].InodeId);
            Assert.Equal(0u, Root[0].User);
            Assert.Equal(0u, Root[0].Group);
            Assert.Equal(Utc(2021, 5, 6, 14, 37, 20), Root[0].Created);
            Assert.Equal(Utc(2021, 5, 6, 15, 1, 2), Root[0].Modified);
            Assert.Equal(0u, Root[1].Size);
            Assert.Equal(0u, Root[1].InodeId);
            Assert.Equal(18u, Root[2].Size);
            Assert.Equal(76u, Root[2].InodeId);
            Assert.Equal(Utc(2021, 5, 6, 14, 38, 22), Root[2].Modified);
            Assert.Equal(0x124u, Root[3].Mode);
            Assert.Equal(10u, Root[3].Size);
            Assert.Equal(77u, Root[3].InodeId);
            Assert.Equal(FilesystemItemType.Directory, Root[4].NodeType);
            Assert.Equal(0x1EDu, Root[4].Mode);
            Assert.Equal(78u, Root[4].InodeId);
            Assert.Equal(Utc(2021, 5, 6, 14, 37, 20), Root[4].Created);
            Assert.Equal(Utc(2021, 5, 6, 14, 38, 22), Root[4].Modified);
            Assert.Equal("fatx:78", Reader.GetDirectoryIdentity("/SUB"));

            byte[] Big = Reader.Read("/BIG.BIN");
            Assert.Equal(300000, Big.Length);
            Assert.Equal(Pattern(300000), Big);
            Assert.Equal("89035d52c1661a1e1bf9f7829dd72201b93891ecb325b5975b7de29abd46fa2f",
                Sha256Hex(Big));
            Assert.Empty(Reader.Read("/EMPTY.DAT"));
            Assert.Equal("Hello FATX sample\n",
                Encoding.UTF8.GetString(Reader.Read("/HELLO.TXT")));
            Assert.Equal("read only\n",
                Encoding.UTF8.GetString(Reader.Read("/READONLY.TXT")));

            var Sub = Reader.ReadDir("/SUB");
            Assert.Equal(new[] { "NAME WITH SPACE.txt", "NOTE.TXT" },
                Sub.Select(E => E.ShortName).ToArray());
            Assert.Equal(12u, Sub[0].Size);
            Assert.Equal(79u, Sub[0].InodeId);
            Assert.Equal("spaced name\n",
                Encoding.UTF8.GetString(Reader.Read("/SUB/NAME WITH SPACE.txt")));
            Assert.Equal(12u, Sub[1].Size);
            Assert.Equal(80u, Sub[1].InodeId);
            Assert.Equal("nested note\n",
                Encoding.UTF8.GetString(Reader.Read("/SUB/NOTE.TXT")));

            Assert.Null(Reader.GetDirectoryIdentity("/BIG.BIN"));
            Assert.Null(Reader.Read("/SUB"));
            Assert.Null(Reader.Read("/missing"));
            Assert.Empty(Reader.ReadDir("/BIG.BIN"));
            Assert.Empty(Reader.ReadDir("/missing"));
            Assert.Null(Reader.ReadLink("/HELLO.TXT"));
            Assert.Null(Reader.ReadDevice("/HELLO.TXT"));

            var Plugin = new FatxFilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data, "fatx-sample.img")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[8192], "bad.fatx")));
        }

        private static LinuxFilesystem SampleTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.SetFilesystemOption("fatx", "sector", "512");
            Fs.SetFilesystemOption("fatx", "cluster", "4096");
            Fs.SetFilesystemOption("fatx", "sectors", "2048");
            Fs.FsSize = 1024 * 1024;
            Fs.Fs.Root.Mode = 0x1ED;

            string LongName = new string('A', 38) + ".TXT";
            Fs.Fs.Root.Items.Add(new FsFile("HELLO.TXT", 1, 2, 0x1A4,
                Encoding.UTF8.GetBytes("Hello from C# FATX\n"))
            {
                Created = FixedTime,
                Modified = FixedTime.AddSeconds(4)
            });
            Fs.Fs.Root.Items.Add(new FsFile("BIG.BIN", 2, 3, 0x1A0,
                Pattern(300000))
            {
                Created = FixedTime,
                Modified = FixedTime.AddSeconds(6)
            });
            Fs.Fs.Root.Items.Add(new FsFile("EMPTY.DAT", 100, 200, 0x124,
                Array.Empty<byte>())
            {
                Created = FixedTime,
                Modified = FixedTime
            });
            Fs.Fs.Root.Items.Add(new FsFile("READONLY.TXT", 5, 6, 0x124,
                Encoding.UTF8.GetBytes("read only\n"))
            {
                Created = FixedTime,
                Modified = FixedTime.AddSeconds(8)
            });
            Fs.Fs.Root.Items.Add(new FsFile(LongName, 0, 0, 0x1A4,
                Encoding.UTF8.GetBytes("max name"))
            {
                Created = FixedTime,
                Modified = FixedTime.AddSeconds(10)
            });
            var Sub = new FsDir("SUB", 0, 0, 0x1ED)
            {
                Created = FixedTime,
                Modified = FixedTime.AddSeconds(12)
            };
            Sub.Items.Add(new FsFile("SUB/NAME WITH SPACE.txt", 0, 0, 0x1A4,
                Encoding.UTF8.GetBytes("spaced name\n"))
            {
                Created = FixedTime,
                Modified = FixedTime.AddSeconds(14)
            });
            Sub.Items.Add(new FsFile("SUB/NOTE.TXT", 0, 0, 0x1A4,
                Encoding.UTF8.GetBytes("nested note\n"))
            {
                Created = FixedTime,
                Modified = FixedTime.AddSeconds(16)
            });
            var EmptyDir = new FsDir("SUB/EMPTYDIR", 0, 0, 0x16D)
            {
                Created = FixedTime,
                Modified = FixedTime.AddSeconds(18)
            };
            Sub.Items.Add(EmptyDir);
            Fs.Fs.Root.Items.Add(Sub);
            return Fs;
        }

        [Fact]
        public void Writer_RoundTripsTreeAndVolumeMetadata()
        {
            var Fs = SampleTree();
            var Plugin = new FatxFilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.Equal(1024 * 1024, Image.Length);
            Assert.True(FatxReader.IsFatx(Image));

            var Reader = new FatxReader(Image, "written.fatx");
            Assert.True(Reader.IsComplete);
            Assert.Equal("FATX", Reader.VolumeName);
            Assert.Equal(FatxFormat.DefaultVolumeId, Reader.VolumeId);
            Assert.Equal(512, Reader.BlockSizeBytes);
            Assert.Equal(8u, Reader.SectorsPerCluster);
            Assert.Equal(4096, Reader.ClusterBytes);
            Assert.Equal(1u, Reader.RootCluster);
            Assert.True(Reader.IsFat16);
            Assert.Equal(4096L, Reader.FatSize);
            Assert.True(Reader.TryGetRootFsItem(out uint RootU, out uint RootG,
                out uint RootM));
            Assert.Equal(0u, RootU);
            Assert.Equal(0u, RootG);
            Assert.Equal(0x1EDu, RootM);
            Assert.Equal("fatx:1", Reader.GetDirectoryIdentity("/"));

            string LongName = new string('A', 38) + ".TXT";
            var Root = Reader.ReadDir("/");
            Assert.Equal(new[] { LongName, "BIG.BIN", "EMPTY.DAT", "HELLO.TXT", "READONLY.TXT", "SUB" },
                Root.Select(E => E.ShortName).ToArray());
            Assert.Equal(6, Root.Select(E => E.InodeId).Distinct().Count());
            Assert.Equal(0x1A4u, Root[0].Mode);
            Assert.Equal("max name", Encoding.UTF8.GetString(Reader.Read("/" + LongName)));
            var Big = Find(Reader, "/BIG.BIN");
            Assert.Equal(300000u, Big.Size);
            Assert.Equal(0x1A4u, Big.Mode);
            Assert.Equal(Utc(2021, 5, 6, 7, 8, 10), Big.Created);
            Assert.Equal(Utc(2021, 5, 6, 7, 8, 16), Big.Modified);
            Assert.Equal(Pattern(300000), Reader.Read("/BIG.BIN"));
            Assert.Empty(Reader.Read("/EMPTY.DAT"));
            Assert.Equal(0x124u, Find(Reader, "/EMPTY.DAT").Mode);
            Assert.Equal("Hello from C# FATX\n",
                Encoding.UTF8.GetString(Reader.Read("/HELLO.TXT")));
            Assert.Equal("read only\n",
                Encoding.UTF8.GetString(Reader.Read("/READONLY.TXT")));
            Assert.Equal(0x124u, Find(Reader, "/READONLY.TXT").Mode);

            var Sub = Reader.ReadDir("/SUB");
            Assert.Equal(new[] { "EMPTYDIR", "NAME WITH SPACE.txt", "NOTE.TXT" },
                Sub.Select(E => E.ShortName).ToArray());
            Assert.Equal(FilesystemItemType.Directory, Sub[0].NodeType);
            Assert.Equal(0x16Du, Sub[0].Mode);
            Assert.Empty(Reader.ReadDir("/SUB/EMPTYDIR"));
            Assert.Equal("spaced name\n",
                Encoding.UTF8.GetString(Reader.Read("/SUB/NAME WITH SPACE.txt")));
            Assert.Equal("nested note\n",
                Encoding.UTF8.GetString(Reader.Read("/SUB/NOTE.TXT")));
            Assert.Equal("fatx:" + Find(Reader, "/SUB").InodeId,
                Reader.GetDirectoryIdentity("/SUB"));
            Assert.Null(Reader.Read("/SUB"));
            Assert.Null(Reader.Read("/SUB/missing"));

            // Verify raw superblock/FAT/dirent layout.
            Assert.True(FatxSuperblock.TryParse(Image, out FatxSuperblock Super));
            Assert.Equal(8u, Super.SectorsPerCluster);
            Assert.Equal(1u, Super.RootCluster);
            Assert.True(FatxLayout.TryCompute(Image.Length, 512, 8,
                out FatxLayout Layout));
            Assert.Equal(0xFFF8u, Layout.ReadFat(Image, 0));
            Assert.Equal(0xFFFFu, Layout.ReadFat(Image, 1));
            long RootOff = Layout.OffsetOfCluster(1);
            Assert.True(FatxDirEntry.TryParse(Image, (int)RootOff,
                out FatxDirEntry First));
            Assert.Equal(LongName, Encoding.UTF8.GetString(First.NameBytes,
                0, First.NameLength));
            Assert.Equal(0, First.Attributes & FatxFormat.AttrDirectory);
            Assert.False(First.IsEnd);

            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(6, Imported.Fs.Root.Items.Count);
            var ImportedBig = (FsFile)Imported.Fs.Root.Items
                .Single(I => I.ShortFilename == "BIG.BIN");
            Assert.Equal(Pattern(300000), ImportedBig.Content);
        }

        [Fact]
        public void Writer_UsesAutoSizeAndSupportsSector4096()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("hello.txt", 1, 2, 0x1A4,
                Encoding.UTF8.GetBytes("hello fatx")));
            Fs.Fs.Root.Items.Add(new FsFile("ro.txt", 0, 0, 0x124,
                Encoding.UTF8.GetBytes("ro")));
            var Writer = new FatxWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.Equal(0, Image.Length % 4096);
            Assert.True(Image.Length >= 256 * 1024);
            Assert.True(FatxReader.IsFatx(Image));
            var Reader = new FatxReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(512, Reader.BlockSizeBytes);
            Assert.Equal(4096, Reader.ClusterBytes);
            Assert.Equal(new[] { "hello.txt", "ro.txt" },
                Reader.ReadDir("/").Select(E => E.ShortName).ToArray());
            Assert.Equal("hello fatx",
                Encoding.UTF8.GetString(Reader.Read("/hello.txt")));
            Assert.Equal(0x124u, Find(Reader, "/ro.txt").Mode);
            Assert.Equal(0x1A4u, Find(Reader, "/hello.txt").Mode);

            var Fs4K = new LinuxFilesystem();
            Fs4K.SetFilesystemOption("fatx", "sector", "4096");
            Fs4K.SetFilesystemOption("fatx", "cluster", "8192");
            Fs4K.SetFilesystemOption("fatx", "sectors", "512");
            Fs4K.FsSize = 512 * 4096;
            Fs4K.Fs.Root.Items.Add(new FsFile("A.TXT", 0, 0, 0x1A4,
                Encoding.UTF8.GetBytes("sector 4096")));
            var W4 = new FatxWriter();
            Assert.True(W4.CheckFilesystem(Fs4K));
            W4.WriteFs(Fs4K);
            Assert.Equal(512 * 4096, W4.RawStream.Length);
            Assert.True(FatxReader.IsFatx(W4.RawStream));
            var R4 = new FatxReader(W4.RawStream);
            Assert.True(R4.IsComplete);
            Assert.Equal(4096, R4.BlockSizeBytes);
            Assert.Equal(2u, R4.SectorsPerCluster);
            Assert.Equal(8192, R4.ClusterBytes);
            Assert.Equal("sector 4096",
                Encoding.UTF8.GetString(R4.Read("/A.TXT")));
        }

        [Fact]
        public void Writer_RejectsInvalidInput()
        {
            var Plugin = new FatxFilesystemPlugin();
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
                "", ".", "..", "bad:name", "bad*name", "bad?name", "bad\\name",
                "bad|name", "bad<name", "bad>name", "bad\"name", "line\nbreak",
                new string('A', 43), new string('\u0436', 22)
            })
            {
                var Bad = new LinuxFilesystem();
                Bad.Fs.Root.Items.Add(new FsFile(BadName, 0, 0, 0x1A4,
                    new byte[] { 1 }));
                Assert.False(Check(Bad), "file name should be rejected: " + BadName);
            }

            foreach (string BadDir in new[]
            {
                "", ".", "..", "bad:name", "bad*name", "bad?name", "bad\\name",
                "bad|name", "bad<name", "bad>name", "bad\"name", "line\nbreak",
                new string('A', 43)
            })
            {
                var Bad = new LinuxFilesystem();
                Bad.Fs.Root.Items.Add(new FsDir(BadDir, 0, 0, 0x1ED));
                Assert.False(Check(Bad), "directory name should be rejected: " + BadDir);
            }

            var Dup = new LinuxFilesystem();
            Dup.Fs.Root.Items.Add(new FsFile("SAME.TXT", 0, 0, 0x1A4,
                new byte[] { 1 }));
            Dup.Fs.Root.Items.Add(new FsFile("SAME.TXT", 0, 0, 0x1A4,
                new byte[] { 2 }));
            Assert.False(Check(Dup));

            var Collision = new LinuxFilesystem();
            Collision.Fs.Root.Items.Add(new FsDir("FOO", 0, 0, 0x1ED));
            Collision.Fs.Root.Items.Add(new FsFile("FOO", 0, 0, 0x1A4,
                new byte[] { 1 }));
            Assert.False(Check(Collision));

            foreach (var (Key, Value) in new[]
            {
                ("sector", "0"), ("sector", "1024"), ("sector", "abc"),
                ("cluster", "0"), ("cluster", "1000"), ("cluster", "abc"),
                ("cluster", "8388608"), ("sectors", "-1"), ("sectors", "abc"),
                ("sectors", "9999999999")
            })
            {
                var Bad = new LinuxFilesystem();
                Bad.SetFilesystemOption("fatx", Key, Value);
                Bad.Fs.Root.Items.Add(new FsFile("A.TXT", 0, 0, 0x1A4,
                    new byte[] { 1 }));
                Assert.False(Check(Bad), "option should be rejected: " + Key + "=" + Value);
            }

            var BadClusterSector = new LinuxFilesystem();
            BadClusterSector.SetFilesystemOption("fatx", "sector", "4096");
            BadClusterSector.SetFilesystemOption("fatx", "cluster", "2048");
            BadClusterSector.Fs.Root.Items.Add(new FsFile("A.TXT", 0, 0, 0x1A4,
                new byte[] { 1 }));
            Assert.False(Check(BadClusterSector));

            var BadFsSize = new LinuxFilesystem();
            BadFsSize.FsSize = 3000;
            BadFsSize.Fs.Root.Items.Add(new FsFile("A.TXT", 0, 0, 0x1A4,
                new byte[] { 1 }));
            Assert.False(Check(BadFsSize));

            var SmallFsSize = new LinuxFilesystem();
            SmallFsSize.FsSize = 16384;
            SmallFsSize.Fs.Root.Items.Add(new FsFile("A.TXT", 0, 0, 0x1A4,
                new byte[20000]));
            Assert.False(Check(SmallFsSize));

            var Mismatch = new LinuxFilesystem();
            Mismatch.FsSize = 256 * 512;
            Mismatch.SetFilesystemOption("fatx", "sectors", "257");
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
            TooBig.SetFilesystemOption("fatx", "sectors", "128");
            TooBig.Fs.Root.Items.Add(new FsFile("A.BIN", 0, 0, 0x1A4,
                new byte[60000]));
            Assert.False(Check(TooBig));
        }

        [Fact]
        public void Reader_DetectsAndHandlesDamage()
        {
            Assert.False(FatxReader.IsFatx(null));
            Assert.False(FatxReader.IsFatx(new byte[4096]));
            byte[] Fixture = GzFixture("fatx-sample.img.gz");
            Assert.False(FatxReader.IsFatx(Fixture.Take(Fixture.Length - 1).ToArray()));
            Assert.Throws<InvalidOperationException>(() => new FatxReader(new byte[8192]));

            byte[] BadSig = (byte[])Fixture.Clone();
            BadSig[0] ^= 0x55;
            Assert.False(FatxReader.IsFatx(BadSig));
            Assert.Throws<InvalidOperationException>(() => new FatxReader(BadSig));

            byte[] BadSpc = (byte[])Fixture.Clone();
            FatxFormat.WriteU32(BadSpc, 8, 3);
            Assert.False(FatxReader.IsFatx(BadSpc));
            Assert.Throws<InvalidOperationException>(() => new FatxReader(BadSpc));

            byte[] BadRoot = (byte[])Fixture.Clone();
            FatxFormat.WriteU32(BadRoot, 12, 0);
            Assert.False(FatxReader.IsFatx(BadRoot));

            byte[] BadRootCluster = (byte[])Fixture.Clone();
            FatxFormat.WriteU32(BadRootCluster, 12, 10000);
            Assert.False(FatxReader.IsFatx(BadRootCluster));

            byte[] BadMedia = (byte[])Fixture.Clone();
            FatxFormat.WriteU16(BadMedia, FatxFormat.FatOffset, 0);
            Assert.False(FatxReader.IsFatx(BadMedia));

            byte[] Truncated = Fixture.Take(4096).ToArray();
            Assert.False(FatxReader.IsFatx(Truncated));
            Assert.Throws<InvalidOperationException>(() => new FatxReader(Truncated));

            // Corrupt root FAT chain end marker: detection rejects the volume.
            byte[] BadRootFat = (byte[])Fixture.Clone();
            FatxFormat.WriteU16(BadRootFat, FatxFormat.FatOffset + 2, 0);
            Assert.False(FatxReader.IsFatx(BadRootFat));

            // Mark the first root entry as deleted: reader skips it.
            byte[] Deleted = (byte[])Fixture.Clone();
            Assert.True(FatxLayout.TryCompute(Deleted.Length, 512, 8,
                out FatxLayout Layout));
            int RootOff = (int)Layout.OffsetOfCluster(1);
            Deleted[RootOff] = FatxFormat.DeletedMarker;
            Assert.True(FatxReader.IsFatx(Deleted));
            var DeletedReader = new FatxReader(Deleted);
            Assert.True(DeletedReader.IsComplete);
            Assert.DoesNotContain(DeletedReader.ReadDir("/"),
                E => E.ShortName == "BIG.BIN");
            Assert.Equal(4, DeletedReader.ReadDir("/").Length);

            // Invalid filename length in a root entry marks the volume incomplete
            // but leaves the readable entries available.
            byte[] BadEntry = (byte[])Fixture.Clone();
            BadEntry[RootOff] = 200;
            Assert.True(FatxReader.IsFatx(BadEntry));
            var BadEntryReader = new FatxReader(BadEntry);
            Assert.False(BadEntryReader.IsComplete);
            Assert.DoesNotContain(BadEntryReader.ReadDir("/"),
                E => E.ShortName == "BIG.BIN");
            Assert.Equal("Hello FATX sample\n",
                Encoding.UTF8.GetString(BadEntryReader.Read("/HELLO.TXT")));

            // Break the FAT chain of BIG.BIN: opening succeeds, reading fails.
            byte[] BadChain = (byte[])Fixture.Clone();
            uint BigCluster = (uint)Find(new FatxReader(Fixture), "/BIG.BIN").InodeId.Value;
            Layout.WriteFat(BadChain, BigCluster, 0);
            Assert.True(FatxReader.IsFatx(BadChain));
            var ChainReader = new FatxReader(BadChain);
            Assert.Null(ChainReader.Read("/BIG.BIN"));
            Assert.False(ChainReader.IsComplete);
            Assert.Equal("read only\n",
                Encoding.UTF8.GetString(ChainReader.Read("/READONLY.TXT")));
        }

        [Fact]
        public void Plugin_LoadsAndStoresViaPipeline()
        {
            byte[] Fixture = GzFixture("fatx-sample.img.gz");
            string Input = Path.Combine(Path.GetTempPath(), "nyafs_fatx_input.fatx");
            string Output = Path.Combine(Path.GetTempPath(), "nyafs_fatx_output.fatx");
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            try
            {
                File.WriteAllBytes(Input, Fixture);
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new FatxFilesystemPlugin());

                Proc.Process(Parser.ParseScript("load-fatx",
                    new[] { "load \"" + Input + "\"" }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("fatx", Fs.FilesystemFormat);
                Assert.Equal(5, Fs.Fs.Root.Items.Count);

                Proc.Process(Parser.ParseScript("store-fatx", new[]
                {
                    "store \"" + Output + "\" ramfs fatx"
                }));
                Assert.True(File.Exists(Output));
                byte[] Stored = File.ReadAllBytes(Output);
                Assert.True(FatxReader.IsFatx(Stored));
                var Reader = new FatxReader(Stored, Output);
                Assert.True(Reader.IsComplete);
                Assert.Equal("Hello FATX sample\n",
                    Encoding.UTF8.GetString(Reader.Read("/HELLO.TXT")));
                Assert.Equal(Pattern(300000), Reader.Read("/BIG.BIN"));
                Assert.Equal("read only\n",
                    Encoding.UTF8.GetString(Reader.Read("/READONLY.TXT")));
                Assert.Equal(0x124u, Find(Reader, "/READONLY.TXT").Mode);
                Assert.Equal("spaced name\n",
                    Encoding.UTF8.GetString(Reader.Read("/SUB/NAME WITH SPACE.txt")));
                Assert.Equal("nested note\n",
                    Encoding.UTF8.GetString(Reader.Read("/SUB/NOTE.TXT")));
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
