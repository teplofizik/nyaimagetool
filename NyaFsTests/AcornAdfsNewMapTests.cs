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
    public class AcornAdfsNewMapTests
    {
        private static byte[] GzFixture(string Name)
        {
            string FilePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "adfs", Name);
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

        private static FilesystemEntry Find(AcornAdfsNewMapReader Reader, string Path)
        {
            string Norm = Path.Trim('/');
            int Slash = Norm.LastIndexOf('/');
            string Dir = Slash < 0 ? "/" : "/" + Norm.Substring(0, Slash);
            string Name = Slash < 0 ? Norm : Norm.Substring(Slash + 1);
            return Reader.ReadDir(Dir).Single(E => E.ShortName == Name);
        }

        private static byte[] Le32(uint Value) => new[]
        {
            (byte)Value, (byte)(Value >> 8), (byte)(Value >> 16), (byte)(Value >> 24)
        };

        [Fact]
        public void Reader_ReadsIndependentFixture()
        {
            byte[] Data = GzFixture("adfs-newmap-sample.img.gz");
            Assert.Equal(12 * 1024 * 1024, Data.Length);
            Assert.True(AcornAdfsNewMapReader.IsAcornAdfsNewMap(Data));
            var Plugin = new AcornAdfsNewMapFilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data, "newmap.adf")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[4096], "bad.adf")));

            var Reader = new AcornAdfsNewMapReader(Data, "newmap.adf");
            Assert.True(Reader.IsComplete);
            Assert.Equal("NEWMAPTEST", Reader.Title);
            Assert.Equal(0x4321, Reader.DiscId);
            Assert.Equal(0, Reader.BootOption);
            Assert.Equal(512, Reader.SectorSize);
            Assert.Equal(24576, Reader.TotalSectorsCount);
            Assert.Equal(7, Reader.MapZones);
            Assert.True(Reader.FreeBytes > 0);
            Assert.True(Reader.TryGetRootFsItem(out uint User, out uint Group,
                out uint Mode));
            Assert.Equal(0u, User);
            Assert.Equal(0u, Group);
            Assert.Equal(0x1EDu, Mode);
            Assert.Equal("adfs:", Reader.GetDirectoryIdentity("/"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(new[]
            {
                "A Very Long File Name With Spaces.txt", "BIG.BIN", "EMPTY.DAT",
                "HELLO.TXT", "Long Directory Name For Many Files",
                "READONLY.TXT", "SUB"
            }, Root.Select(E => E.ShortName).ToArray());

            var LongFile = Root[0];
            Assert.Equal(FilesystemItemType.File, LongFile.NodeType);
            Assert.Equal(0x180u, LongFile.Mode); // 0600, R+W only
            Assert.Equal(10u, LongFile.Size);
            Assert.Equal(Le32(0x4000), LongFile.Xattrs["adfs.load"]);
            Assert.Equal(Le32(0x4000), LongFile.Xattrs["adfs.exec"]);
            Assert.Equal(new byte[] { 0x03 }, LongFile.Xattrs["adfs.access"]);
            Assert.Equal("long name\n",
                Encoding.Latin1.GetString(Reader.Read("/A Very Long File Name With Spaces.txt")));

            var Big = Root[1];
            Assert.Equal(300000u, Big.Size);
            Assert.Equal(0x180u, Big.Mode);
            Assert.Equal(Le32(0x8000), Big.Xattrs["adfs.load"]);
            Assert.Equal(Le32(0x8000), Big.Xattrs["adfs.exec"]);
            byte[] BigData = Reader.Read("/BIG.BIN");
            Assert.Equal(300000, BigData.Length);
            Assert.Equal(Pattern(300000), BigData);
            Assert.Equal("89035d52c1661a1e1bf9f7829dd72201b93891ecb325b5975b7de29abd46fa2f",
                Sha256Hex(BigData));

            var Empty = Root[2];
            Assert.Equal(0u, Empty.Size);
            Assert.Equal(0x100u, Empty.Mode); // 0400
            Assert.Empty(Reader.Read("/EMPTY.DAT"));

            var Hello = Root[3];
            Assert.Equal(24u, Hello.Size);
            Assert.Equal(0x180u, Hello.Mode);
            Assert.Equal(Le32(0x1900), Hello.Xattrs["adfs.load"]);
            Assert.Equal(Le32(0x8023), Hello.Xattrs["adfs.exec"]);
            Assert.Equal(new byte[] { 0x03 }, Hello.Xattrs["adfs.access"]);
            Assert.Equal("Hello from ADFS new map\n",
                Encoding.Latin1.GetString(Reader.Read("/HELLO.TXT")));

            var ManyDir = Root[4];
            Assert.Equal(FilesystemItemType.Directory, ManyDir.NodeType);
            Assert.Equal(0x1EDu, ManyDir.Mode);
            Assert.Equal(0u, ManyDir.Size);
            Assert.Equal("adfs:Long Directory Name For Many Files",
                Reader.GetDirectoryIdentity("/Long Directory Name For Many Files"));
            var Many = Reader.ReadDir("/Long Directory Name For Many Files");
            Assert.Equal(60, Many.Length);
            Assert.Equal("FILE000.TXT", Many[0].ShortName);
            Assert.Equal("FILE059.TXT", Many[59].ShortName);
            Assert.All(Many, E => Assert.Equal(1u, E.Size));
            Assert.All(Many, E => Assert.Equal(0x180u, E.Mode));
            Assert.Equal(new[] { (byte)1 }, Reader.Read(
                "/Long Directory Name For Many Files/FILE000.TXT"));
            Assert.Equal(new[] { (byte)((59 * 7 + 1) & 0xFF) }, Reader.Read(
                "/Long Directory Name For Many Files/FILE059.TXT"));

            var ReadOnly = Root[5];
            Assert.Equal(0x100u, ReadOnly.Mode);
            Assert.Equal(Le32(0x3000), ReadOnly.Xattrs["adfs.load"]);
            Assert.Equal(new byte[] { 0x05 }, ReadOnly.Xattrs["adfs.access"]);
            Assert.Equal("read only\n",
                Encoding.Latin1.GetString(Reader.Read("/READONLY.TXT")));

            var Sub = Root[6];
            Assert.Equal(FilesystemItemType.Directory, Sub.NodeType);
            Assert.Equal("adfs:SUB", Reader.GetDirectoryIdentity("/SUB"));
            var SubEntries = Reader.ReadDir("/SUB");
            Assert.Equal(new[] { "DEEP", "NOTE.TXT" },
                SubEntries.Select(E => E.ShortName).ToArray());
            Assert.Equal("nested note\n",
                Encoding.Latin1.GetString(Reader.Read("/SUB/NOTE.TXT")));
            Assert.Equal("deep file\n",
                Encoding.Latin1.GetString(Reader.Read("/SUB/DEEP/DEEP.TXT")));
            Assert.Equal("adfs:SUB/DEEP",
                Reader.GetDirectoryIdentity("/SUB/DEEP"));
            Assert.Equal("adfs:Long Directory Name For Many Files",
                Reader.GetDirectoryIdentity("/Long Directory Name For Many Files"));

            Assert.Null(Reader.GetDirectoryIdentity("/HELLO.TXT"));
            Assert.Null(Reader.Read("/SUB"));
            Assert.Null(Reader.Read("/missing"));
            Assert.Empty(Reader.ReadDir("/HELLO.TXT"));
            Assert.Empty(Reader.ReadDir("/missing"));
            Assert.Null(Reader.ReadLink("/HELLO.TXT"));
            Assert.Null(Reader.ReadDevice("/HELLO.TXT"));
        }

        private static LinuxFilesystem SampleTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 12 * 1024 * 1024;
            Fs.SetFilesystemOption("adfs-newmap", "name", "NEWTEST");
            Fs.SetFilesystemOption("adfs-newmap", "sector", "512");
            Fs.Fs.Root.Mode = 0x1ED;

            var Hello = new FsFile("HELLO.TXT", 0, 0, 0x180,
                Encoding.Latin1.GetBytes("Hello from new-map writer\n"));
            Hello.Xattrs["adfs.load"] = Le32(0x1900);
            Hello.Xattrs["adfs.exec"] = Le32(0x8023);
            Hello.Xattrs["adfs.access"] = new byte[] { 0x03 };
            Fs.Fs.Root.Items.Add(Hello);

            var Long = new FsFile("A Very Long File Name For Testing.txt", 0, 0, 0x1A4,
                Encoding.Latin1.GetBytes("long name\n"));
            Long.Xattrs["adfs.load"] = Le32(0x4000);
            Long.Xattrs["adfs.exec"] = Le32(0x4000);
            Fs.Fs.Root.Items.Add(Long);

            Fs.Fs.Root.Items.Add(new FsFile("EMPTY", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FsFile("READONLY.TXT", 0, 0, 0x124,
                Encoding.Latin1.GetBytes("read only\n")));
            Fs.Fs.Root.Items.Add(new FsFile("PUBLIC.TXT", 0, 0, 0x1B6,
                Encoding.Latin1.GetBytes("public\n")));
            Fs.Fs.Root.Items.Add(new FsLink("LINKED", 0, 0, 0x1A4, "TARGET"));
            Fs.Fs.Root.Items.Add(new FsFile("A_BIG.BIN", 0, 0, 0x1A4,
                Pattern(2000000)));

            var Sub = new FsDir("SUB", 0, 0, 0x1ED);
            var Deep = new FsDir("SUB/DEEP", 0, 0, 0x1ED);
            Deep.Items.Add(new FsFile("SUB/DEEP/DEEP.TXT", 0, 0, 0x1A4,
                Encoding.Latin1.GetBytes("deep file\n")));
            Sub.Items.Add(Deep);
            Sub.Items.Add(new FsFile("SUB/NOTE.TXT", 0, 0, 0x1A4,
                Encoding.Latin1.GetBytes("nested note\n")));
            Fs.Fs.Root.Items.Add(Sub);

            var Many = new FsDir("MANY", 0, 0, 0x1ED);
            for (int I = 0; I < 70; I++)
                Many.Items.Add(new FsFile($"ITEM{I:D3}.TXT", 0, 0, 0x1A4,
                    new[] { (byte)((I * 3) & 0xFF) }));
            Fs.Fs.Root.Items.Add(Many);
            return Fs;
        }

        [Fact]
        public void Writer_RoundTripsTreeAndVolumeMetadata()
        {
            var Fs = SampleTree();
            var Plugin = new AcornAdfsNewMapFilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.Equal(12 * 1024 * 1024, Image.Length);
            Assert.True(AcornAdfsNewMapReader.IsAcornAdfsNewMap(Image));

            var Reader = new AcornAdfsNewMapReader(Image, "written.adf");
            Assert.True(Reader.IsComplete);
            Assert.Equal("NEWTEST", Reader.Title);
            Assert.Equal(0, Reader.DiscId);
            Assert.Equal(512, Reader.SectorSize);
            Assert.Equal(24576, Reader.TotalSectorsCount);
            Assert.Equal(7, Reader.MapZones);
            Assert.True(Reader.FreeBytes > 0);
            Assert.True(Reader.TryGetRootFsItem(out uint RootU, out uint RootG,
                out uint RootM));
            Assert.Equal(0u, RootU);
            Assert.Equal(0u, RootG);
            Assert.Equal(0x1EDu, RootM);
            Assert.Equal("adfs:", Reader.GetDirectoryIdentity("/"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(new[]
            {
                "A Very Long File Name For Testing.txt", "A_BIG.BIN", "EMPTY",
                "HELLO.TXT", "LINKED", "MANY", "PUBLIC.TXT", "READONLY.TXT", "SUB"
            }, Root.Select(E => E.ShortName).ToArray());

            var Long = Root[0];
            Assert.Equal(0x1A4u, Long.Mode);
            Assert.Equal(Le32(0x4000), Long.Xattrs["adfs.load"]);
            Assert.Equal(Le32(0x4000), Long.Xattrs["adfs.exec"]);
            Assert.Equal("long name\n",
                Encoding.Latin1.GetString(Reader.Read(
                    "/A Very Long File Name For Testing.txt")));

            var Big = Root[1];
            Assert.Equal(2000000u, Big.Size);
            Assert.Equal(0x1A4u, Big.Mode);
            byte[] BigData = Reader.Read("/A_BIG.BIN");
            Assert.Equal(Pattern(2000000), BigData);
            Assert.Equal(PatHash(2000000), Sha256Hex(BigData));

            Assert.Equal(0u, Root[2].Size);
            Assert.Equal(0x1A4u, Root[2].Mode);
            Assert.Empty(Reader.Read("/EMPTY"));

            var Hello = Root[3];
            Assert.Equal(0x180u, Hello.Mode);
            Assert.Equal(0x03, Hello.Xattrs["adfs.access"][0]);
            Assert.Equal(Le32(0x1900), Hello.Xattrs["adfs.load"]);
            Assert.Equal(Le32(0x8023), Hello.Xattrs["adfs.exec"]);
            Assert.Equal("Hello from new-map writer\n",
                Encoding.Latin1.GetString(Reader.Read("/HELLO.TXT")));

            Assert.Equal("TARGET",
                Encoding.Latin1.GetString(Reader.Read("/LINKED")));
            Assert.Equal(0x1A4u, Root[4].Mode);

            var ManyDir = Root[5];
            Assert.Equal(FilesystemItemType.Directory, ManyDir.NodeType);
            Assert.Equal("adfs:MANY", Reader.GetDirectoryIdentity("/MANY"));
            var Many = Reader.ReadDir("/MANY");
            Assert.Equal(70, Many.Length);
            Assert.Equal("ITEM000.TXT", Many[0].ShortName);
            Assert.Equal("ITEM069.TXT", Many[69].ShortName);
            Assert.Equal(new[] { (byte)0 }, Reader.Read("/MANY/ITEM000.TXT"));
            Assert.Equal(new[] { (byte)((69 * 3) & 0xFF) },
                Reader.Read("/MANY/ITEM069.TXT"));

            var Public = Root[6];
            Assert.Equal(0x1B6u, Public.Mode);
            Assert.Equal(new byte[] { 0x33 }, Public.Xattrs["adfs.access"]);
            Assert.Equal("public\n",
                Encoding.Latin1.GetString(Reader.Read("/PUBLIC.TXT")));

            var ReadOnly = Root[7];
            Assert.Equal(0x124u, ReadOnly.Mode);
            Assert.Equal(new byte[] { 0x15 }, ReadOnly.Xattrs["adfs.access"]);
            Assert.Equal("read only\n",
                Encoding.Latin1.GetString(Reader.Read("/READONLY.TXT")));

            var Sub = Root[8];
            Assert.Equal(FilesystemItemType.Directory, Sub.NodeType);
            Assert.Equal("adfs:SUB", Reader.GetDirectoryIdentity("/SUB"));
            Assert.Equal(new[] { "DEEP", "NOTE.TXT" },
                Reader.ReadDir("/SUB").Select(E => E.ShortName).ToArray());
            Assert.Equal("nested note\n",
                Encoding.Latin1.GetString(Reader.Read("/SUB/NOTE.TXT")));
            Assert.Equal("deep file\n",
                Encoding.Latin1.GetString(Reader.Read("/SUB/DEEP/DEEP.TXT")));

            // Raw layout checks: record, geometry, map and big directory.
            Assert.True(AdfsNewMapRecord.TryParse(Image,
                AcornAdfsNewMapFormat.BootBlockOffset +
                AcornAdfsNewMapFormat.DiscRecordOffset, out AdfsNewMapRecord Rec));
            Assert.Equal(1, Rec.BigFlag);
            Assert.Equal(1u, Rec.FormatVersion);
            Assert.Equal(2048u, Rec.RootSize);
            Assert.True(AdfsNewMapGeometry.TryCreate(Rec, out AdfsNewMapGeometry Geom,
                out string Error), Error);
            Assert.True(AdfsNewMapMapData.TryParse(Image, Geom,
                out AdfsNewMapMapData Map, out Error), Error);
            Assert.True(Map.FreeBytes > 0);
            Assert.True(Map.TryReadObject(Rec.Root, (int)Rec.RootSize,
                out byte[] RootRaw, out Error), Error);
            Assert.True(AdfsNewMapBigDir.TryParse(RootRaw,
                out AdfsNewMapBigDir RootBig, out Error), Error);
            Assert.Equal(9, RootBig.Entries.Count);
            Assert.Equal("$", RootBig.Name);
            Assert.Equal(Rec.Root, RootBig.ParentId);
            AdfsNewMapBigDirEntry BigEntry = RootBig.Entries.Single(
                E => E.Name == "A_BIG.BIN");
            var Ranges = Map.FindObjectRanges(BigEntry.IndDiscAddr >> 8);
            Assert.True(Ranges.Count >= 2, "2 MB file should span multiple fragments");

            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(9, Imported.Fs.Root.Items.Count);
            var ImportedBig = (FsFile)Imported.Fs.Root.Items
                .Single(I => I.ShortFilename == "A_BIG.BIN");
            Assert.Equal(Pattern(2000000), ImportedBig.Content);
            var ImportedSub = (FsDir)Imported.Fs.Root.Items
                .Single(I => I.ShortFilename == "SUB");
            Assert.Equal("nested note\n", Encoding.Latin1.GetString(
                ((FsFile)ImportedSub.Items.Single(I => I.ShortFilename == "NOTE.TXT")).Content));
        }

        private static string PatHash(int Length) =>
            Sha256Hex(Pattern(Length));

        [Fact]
        public void Writer_UsesAutoSizeAndSupportsSector4096()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("hello.txt", 0, 0, 0x1A4,
                Encoding.Latin1.GetBytes("hello new map")));
            Fs.Fs.Root.Items.Add(new FsDir("empty dir", 0, 0, 0x1ED));
            var Writer = new AcornAdfsNewMapWriter();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.Equal(10 * 1024 * 1024, Image.Length);
            Assert.True(AcornAdfsNewMapReader.IsAcornAdfsNewMap(Image));
            var Reader = new AcornAdfsNewMapReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal("NYAFS", Reader.Title);
            Assert.Equal(512, Reader.SectorSize);
            Assert.Equal(new[] { "empty dir", "hello.txt" },
                Reader.ReadDir("/").Select(E => E.ShortName).ToArray());
            Assert.Equal("hello new map",
                Encoding.Latin1.GetString(Reader.Read("/hello.txt")));
            Assert.Empty(Reader.ReadDir("/empty dir"));

            var Fs4K = new LinuxFilesystem();
            Fs4K.SetFilesystemOption("adfs-newmap", "sector", "4096");
            Fs4K.SetFilesystemOption("adfs-newmap", "name", "FOURK");
            Fs4K.FsSize = 4 * 1024 * 1024;
            Fs4K.Fs.Root.Items.Add(new FsFile("4K.TXT", 0, 0, 0x1A4,
                Encoding.Latin1.GetBytes("sector 4096")));
            var W4 = new AcornAdfsNewMapWriter();
            Assert.True(W4.CheckFilesystem(Fs4K));
            W4.WriteFs(Fs4K);
            Assert.Equal(4 * 1024 * 1024, W4.RawStream.Length);
            Assert.True(AcornAdfsNewMapReader.IsAcornAdfsNewMap(W4.RawStream));
            var R4 = new AcornAdfsNewMapReader(W4.RawStream);
            Assert.True(R4.IsComplete);
            Assert.Equal(4096, R4.SectorSize);
            Assert.Equal("FOURK", R4.Title);
            Assert.Equal("sector 4096",
                Encoding.Latin1.GetString(R4.Read("/4K.TXT")));
        }

        [Fact]
        public void Writer_RejectsInvalidInput()
        {
            var Plugin = new AcornAdfsNewMapFilesystemPlugin();
            Func<LinuxFilesystem, bool> Check = Fs => Plugin.CheckFilesystem(Fs);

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
                "", ".", "..", "bad\tname", "line\nbreak",
                new string('A', 256), new string('\u0416', 2)
            })
            {
                var Bad = new LinuxFilesystem();
                Bad.Fs.Root.Items.Add(new FsFile(BadName, 0, 0, 0x1A4,
                    new byte[] { 1 }));
                Assert.False(Check(Bad), "file name should be rejected: " + BadName);
            }

            foreach (string BadDir in new[]
            {
                "", ".", "..", "bad\tname", "line\nbreak", new string('A', 256)
            })
            {
                var Bad = new LinuxFilesystem();
                Bad.Fs.Root.Items.Add(new FsDir(BadDir, 0, 0, 0x1ED));
                Assert.False(Check(Bad), "directory name should be rejected: " + BadDir);
            }

            var Dup = new LinuxFilesystem();
            Dup.Fs.Root.Items.Add(new FsFile("Same.TXT", 0, 0, 0x1A4,
                new byte[] { 1 }));
            Dup.Fs.Root.Items.Add(new FsFile("same.txt", 0, 0, 0x1A4,
                new byte[] { 2 }));
            Assert.False(Check(Dup));

            foreach (string BadTitle in new[]
            {
                "", new string('A', 11), "BAD\nLABEL", "caf\u00e9"
            })
            {
                var Bad = new LinuxFilesystem();
                Bad.SetFilesystemOption("adfs-newmap", "name", BadTitle);
                Assert.False(Check(Bad), "name should be rejected: " + BadTitle);
            }

            foreach (var (Key, Value) in new[]
            {
                ("sector", "0"), ("sector", "256"), ("sector", "8192"),
                ("sector", "abc"), ("sectors", "-1"), ("sectors", "abc"),
                ("sectors", "999999999")
            })
            {
                var Bad = new LinuxFilesystem();
                Bad.SetFilesystemOption("adfs-newmap", Key, Value);
                Bad.Fs.Root.Items.Add(new FsFile("A.TXT", 0, 0, 0x1A4,
                    new byte[] { 1 }));
                Assert.False(Check(Bad), "option should be rejected: " + Key + "=" + Value);
            }

            var BadFsSize = new LinuxFilesystem();
            BadFsSize.FsSize = 3000;
            BadFsSize.Fs.Root.Items.Add(new FsFile("A.TXT", 0, 0, 0x1A4,
                new byte[] { 1 }));
            Assert.False(Check(BadFsSize));

            var Small = new LinuxFilesystem();
            Small.FsSize = 128 * 1024;
            Small.Fs.Root.Items.Add(new FsFile("A.TXT", 0, 0, 0x1A4,
                new byte[] { 1 }));
            Assert.False(Check(Small));

            var Mismatch = new LinuxFilesystem();
            Mismatch.FsSize = 12 * 1024 * 1024;
            Mismatch.SetFilesystemOption("adfs-newmap", "sectors", "24577");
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

            var Tiny4K = new LinuxFilesystem();
            Tiny4K.SetFilesystemOption("adfs-newmap", "sector", "4096");
            Tiny4K.FsSize = 1024 * 1024;
            Tiny4K.Fs.Root.Items.Add(new FsFile("A.TXT", 0, 0, 0x1A4,
                new byte[] { 1 }));
            Assert.False(Check(Tiny4K));
        }

        [Fact]
        public void Reader_DetectsAndHandlesDamage()
        {
            Assert.False(AcornAdfsNewMapReader.IsAcornAdfsNewMap(null));
            Assert.False(AcornAdfsNewMapReader.IsAcornAdfsNewMap(new byte[4096]));
            byte[] Fixture = GzFixture("adfs-newmap-sample.img.gz");
            Assert.False(AcornAdfsNewMapReader.IsAcornAdfsNewMap(
                Fixture.Take(Fixture.Length - 1).ToArray()));
            Assert.Throws<InvalidOperationException>(() =>
                new AcornAdfsNewMapReader(new byte[12 * 1024 * 1024]));

            byte[] BadBoot = (byte[])Fixture.Clone();
            BadBoot[AcornAdfsNewMapFormat.BootBlockOffset + 1] ^= 0x55;
            Assert.False(AcornAdfsNewMapReader.IsAcornAdfsNewMap(BadBoot));
            Assert.Throws<InvalidOperationException>(() =>
                new AcornAdfsNewMapReader(BadBoot));

            Assert.True(AdfsNewMapRecord.TryParse(Fixture,
                AcornAdfsNewMapFormat.BootBlockOffset +
                AcornAdfsNewMapFormat.DiscRecordOffset, out AdfsNewMapRecord Rec));
            Assert.True(AdfsNewMapGeometry.TryCreate(Rec, out AdfsNewMapGeometry Geom,
                out _));

            byte[] BadRecord = (byte[])Fixture.Clone();
            int RecOff = AcornAdfsNewMapFormat.BootBlockOffset +
                AcornAdfsNewMapFormat.DiscRecordOffset;
            BadRecord[RecOff + 41] = 0; // big_flag
            byte[] Boot = new byte[512];
            Array.Copy(BadRecord, AcornAdfsNewMapFormat.BootBlockOffset, Boot, 0, 512);
            Boot[511] = AcornAdfsNewMapFormat.BootChecksum(Boot, 0, 512);
            Array.Copy(Boot, 0, BadRecord, AcornAdfsNewMapFormat.BootBlockOffset, 512);
            Assert.False(AcornAdfsNewMapReader.IsAcornAdfsNewMap(BadRecord));

            byte[] BadMapCopy = (byte[])Fixture.Clone();
            BadMapCopy[(int)Geom.MapAddress + Geom.MapSize] ^= 0x55;
            Assert.False(AcornAdfsNewMapReader.IsAcornAdfsNewMap(BadMapCopy));
            Assert.Throws<InvalidOperationException>(() =>
                new AcornAdfsNewMapReader(BadMapCopy));

            byte[] BadZoneCheck = (byte[])Fixture.Clone();
            BadZoneCheck[(int)Geom.MapAddress] ^= 0x55;
            BadZoneCheck[(int)(Geom.MapAddress + Geom.MapSize)] ^= 0x55;
            Assert.False(AcornAdfsNewMapReader.IsAcornAdfsNewMap(BadZoneCheck));

            Assert.True(AdfsNewMapMapData.TryParse(Fixture, Geom,
                out AdfsNewMapMapData Map, out _));
            var RootRanges = Map.FindObjectRanges(Rec.Root >> 8);
            Assert.NotEmpty(RootRanges);
            byte[] BadRoot = (byte[])Fixture.Clone();
            int RootOff = (int)RootRanges[0].Start;
            BadRoot[RootOff + 7] ^= 0x01; // break "SBPr"
            Assert.False(AcornAdfsNewMapReader.IsAcornAdfsNewMap(BadRoot));
            Assert.Throws<InvalidOperationException>(() =>
                new AcornAdfsNewMapReader(BadRoot));

            byte[] Truncated = Fixture.Take(8 * 1024 * 1024).ToArray();
            Assert.False(AcornAdfsNewMapReader.IsAcornAdfsNewMap(Truncated));
            Assert.Throws<InvalidOperationException>(() =>
                new AcornAdfsNewMapReader(Truncated));

            // Break a file's map fragment id (and recompute both map copies and
            // zone check) so the directory entry points to missing fragments.
            byte[] BadFileMap = (byte[])Fixture.Clone();
            var BigRange = Map.FindObjectRanges(
                (uint)Find(new AcornAdfsNewMapReader(Fixture), "/BIG.BIN").InodeId.Value);
            Assert.NotEmpty(BigRange);
            long BigStart = BigRange[0].Start;
            long BigBit = BigStart / Geom.Bpmb;
            int Z = 0;
            while (Z < Geom.NZones - 1 &&
                Geom.ZoneStartBit(Z + 1) <= BigBit)
                Z++;
            int LocalBit = (int)(BigBit - Geom.ZoneStartBit(Z));
            uint MissingId = 0xAAA;
            Assert.Empty(Map.FindObjectRanges(MissingId));
            for (int Copy = 0; Copy < 2; Copy++)
            {
                int BaseOff = (int)Geom.MapAddress + Copy * Geom.MapSize + Z * Geom.SecSize;
                for (int I = 0; I < Rec.IdLen; I++)
                    AcornAdfsNewMapFormat.SetMapBit(BadFileMap,
                        (int)Geom.MapAddress + Copy * Geom.MapSize,
                        Geom.SecSize, Z, LocalBit + I,
                        ((MissingId >> I) & 1) != 0);
                BadFileMap[BaseOff] = 0;
                BadFileMap[BaseOff] = AcornAdfsNewMapFormat.CalcZoneCheck(
                    BadFileMap, BaseOff, Geom.SecSize);
            }
            Assert.True(AcornAdfsNewMapReader.IsAcornAdfsNewMap(BadFileMap));
            var BadReader = new AcornAdfsNewMapReader(BadFileMap);
            Assert.Null(BadReader.Read("/BIG.BIN"));
            Assert.False(BadReader.IsComplete);
            Assert.Equal("Hello from ADFS new map\n",
                Encoding.Latin1.GetString(BadReader.Read("/HELLO.TXT")));
        }

        [Fact]
        public void Plugin_LoadsAndStoresViaPipeline()
        {
            byte[] Fixture = GzFixture("adfs-newmap-sample.img.gz");
            string Input = Path.Combine(Path.GetTempPath(), "nyafs_newmap_input.adf");
            string Output = Path.Combine(Path.GetTempPath(), "nyafs_newmap_output.adf");
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            try
            {
                File.WriteAllBytes(Input, Fixture);
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new AcornAdfsNewMapFilesystemPlugin());

                Proc.Process(Parser.ParseScript("load-newmap",
                    new[] { "load \"" + Input + "\"" }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("adfs-newmap", Fs.FilesystemFormat);
                Assert.Equal(7, Fs.Fs.Root.Items.Count);

                Proc.Process(Parser.ParseScript("store-newmap", new[]
                {
                    "store \"" + Output + "\" ramfs adfs-newmap"
                }));
                Assert.True(File.Exists(Output));
                byte[] Stored = File.ReadAllBytes(Output);
                Assert.True(AcornAdfsNewMapReader.IsAcornAdfsNewMap(Stored));
                var Reader = new AcornAdfsNewMapReader(Stored, Output);
                Assert.True(Reader.IsComplete);
                Assert.Equal("Hello from ADFS new map\n",
                    Encoding.Latin1.GetString(Reader.Read("/HELLO.TXT")));
                Assert.Equal(Pattern(300000), Reader.Read("/BIG.BIN"));
                Assert.Equal("long name\n", Encoding.Latin1.GetString(
                    Reader.Read("/A Very Long File Name With Spaces.txt")));
                Assert.Equal("nested note\n",
                    Encoding.Latin1.GetString(Reader.Read("/SUB/NOTE.TXT")));
                Assert.Equal("deep file\n",
                    Encoding.Latin1.GetString(Reader.Read("/SUB/DEEP/DEEP.TXT")));
                var Many = Reader.ReadDir("/Long Directory Name For Many Files");
                Assert.Equal(60, Many.Length);
                Assert.Equal(new[] { (byte)((59 * 7 + 1) & 0xFF) },
                    Reader.Read("/Long Directory Name For Many Files/FILE059.TXT"));
                Assert.Equal(0x100u, Find(Reader, "/READONLY.TXT").Mode);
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
