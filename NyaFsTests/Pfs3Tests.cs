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
using FChar = NyaFs.Filesystem.Universal.Items.Char;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using FLink = NyaFs.Filesystem.Universal.Items.SymLink;

namespace NyaFsTests
{
    public class Pfs3Tests
    {
        private static byte[] Fixture(string Name)
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "pfs3", Name);
            Assert.True(System.IO.File.Exists(Path), "Missing fixture " + Path);
            using var Stream = System.IO.File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static byte[] Pattern(int Length, int Mul = 37, int Add = 11) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * Mul + Add) & 0xFF)).ToArray();

        private static FilesystemEntry Find(Pfs3Reader Reader, string Path)
        {
            string Norm = Path.Trim('/');
            int Slash = Norm.LastIndexOf('/');
            string Dir = Slash < 0 ? "/" : "/" + Norm.Substring(0, Slash);
            string Name = Slash < 0 ? Norm : Norm.Substring(Slash + 1);
            return Reader.ReadDir(Dir).Single(E => E.ShortName == Name);
        }

        [Fact]
        public void Reader_ReadsRealAmiFusePfsHdf()
        {
            byte[] Data = Fixture("pfs.hdf.gz");
            Assert.Equal(8 * 1024 * 1024, Data.Length);
            Assert.True(Pfs3Reader.IsPfs3(Data));
            var Plugin = new Pfs3FilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[4096])));

            var Reader = new Pfs3Reader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal("PFS3AIO Volume", Reader.VolumeName);
            Assert.Equal(15876u, Reader.TotalBlocks);
            Assert.Equal(0x50465301u, Reader.DiskType);
            Assert.Equal(1024, Reader.ReservedBlockBytes);
            Assert.Equal("pfs3:5", Reader.GetDirectoryIdentity("/"));
            Assert.True(Reader.TryGetRootFsItem(out uint RootU, out uint RootG, out uint RootMode));
            Assert.Equal(0u, RootU);
            Assert.Equal(0u, RootG);
            Assert.Equal(0x1FFu, RootMode);

            var Root = Reader.ReadDir("/");
            Assert.Equal(13, Root.Length);
            Assert.Contains(Root, E => E.ShortName == "Libs" && E.NodeType == FilesystemItemType.Directory);
            Assert.Contains(Root, E => E.ShortName == "S" && E.NodeType == FilesystemItemType.Directory);
            Assert.Contains(Root, E => E.ShortName == "SysInfo" && E.NodeType == FilesystemItemType.Directory);
            Assert.Contains(Root, E => E.ShortName == "Disk.info" && E.NodeType == FilesystemItemType.File);
            Assert.Contains(Root, E => E.ShortName == "xSysInfo" && E.NodeType == FilesystemItemType.Directory);

            var Libs = Reader.ReadDir("/Libs");
            Assert.Equal(8, Libs.Length);
            var Library = Libs.Single(E => E.ShortName == "68060.library");
            Assert.Equal(65476u, Library.Size);
            Assert.Equal(65476, Reader.Read("/Libs/68060.library").Length);
            var Startup = Encoding.Latin1.GetString(Reader.Read("/S/Startup-Sequence"));
            Assert.Contains("xSysInfo", Startup);
            var Guide = Find(Reader, "/SysInfo/SysInfo.guide");
            Assert.Equal(39019u, Guide.Size);
            Assert.Equal(39019, Reader.Read("/SysInfo/SysInfo.guide").Length);
            Assert.Equal("65476", Reader.ReadDir("/Libs").Single(E => E.ShortName == "68060.library").Size.ToString());
        }

        [Fact]
        public void Plugin_ImportsRealAmiFusePfsHdf()
        {
            byte[] Data = Fixture("pfs.hdf.gz");
            var Fs = new LinuxFilesystem();
            new Pfs3FilesystemPlugin().GetFilesystemReader(Data).ReadToFs(Fs);
            Assert.True(Fs.ReadComplete);
            Assert.Equal(13, Fs.Fs.Root.Items.Count);
            var Libs = (FDir)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "Libs");
            var Library = (FFile)Libs.Items.Single(I => I.ShortFilename == "68060.library");
            Assert.Equal(65476, Library.Content.Length);
            var SysInfo = (FDir)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "SysInfo");
            Assert.Equal(39019, ((FFile)SysInfo.Items.Single(I => I.ShortFilename == "SysInfo.guide")).Content.Length);
            var S = (FDir)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "S");
            Assert.Contains("xSysInfo", Encoding.Latin1.GetString(
                ((FFile)S.Items.Single(I => I.ShortFilename == "Startup-Sequence")).Content));
        }

        [Fact]
        public void Reader_ReadsRealSmallHdf()
        {
            byte[] Data = Fixture("small.hdf.gz");
            Assert.Equal(327680, Data.Length);
            Assert.True(Pfs3Reader.IsPfs3(Data));
            var Reader = new Pfs3Reader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal("TestVol", Reader.VolumeName);
            Assert.Equal(512u, Reader.TotalBlocks);
            Assert.Equal(442u, Reader.FreeBlocks);
            var Root = Reader.ReadDir("/");
            Assert.Equal(3, Root.Length);
            Assert.Equal("Hello from PFS3!\n", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Equal(Pattern(1024, 1, 0), Reader.Read("/test.bin"));
            Assert.Equal("Nested file content.\n", Encoding.ASCII.GetString(Reader.Read("/SubDir/nested.txt")));
            var Sub = Reader.ReadDir("/SubDir");
            Assert.Single(Sub);
            Assert.Equal(FilesystemItemType.Directory, Root.Single(E => E.ShortName == "SubDir").NodeType);
            Assert.Equal(17u, Root.Single(E => E.ShortName == "hello.txt").Size);
        }

        [Fact]
        public void RdbPlugin_ExposesPfsPartitionsAsChildren()
        {
            var Plugin = new AmigaRdbImagePlugin();
            foreach (var Item in new[]
            {
                (Name: "pfs.hdf.gz", Part: "PDH0", Offset: 258048L, Length: 8128512L),
                (Name: "small.hdf.gz", Part: "DH0", Offset: 65536L, Length: 262144L)
            })
            {
                byte[] Data = Fixture(Item.Name);
                var Image = new ImageData(Data);
                Assert.True(Plugin.DetectImage(Image));
                var Parts = Plugin.GetImages(Image);
                Assert.Single(Parts, P => P.Name == Item.Part);
                Assert.Equal(Item.Offset, Parts[0].Offset);
                Assert.Equal(Item.Length, Parts[0].Size);
                var Child = Parts[0].Open();
                Assert.NotNull(Child);
                Assert.Equal(Item.Length, Child.Length);
                byte[] ChildData = Child.Materialize();
                Assert.True(Pfs3Reader.IsPfs3(ChildData));
                var Reader = new Pfs3Reader(ChildData);
                Assert.True(Reader.IsComplete);
                Assert.Equal(Item.Name == "pfs.hdf.gz" ? "PFS3AIO Volume" : "TestVol", Reader.VolumeName);

                Assert.True(AmigaRdb.TryParse(Data, out var Parsed));
                Assert.Equal(Item.Part, Parsed[0].Name);
                Assert.True(AmigaRdb.IsPfsDosType(Parsed[0].DosType));
                Assert.Equal(512, Parsed[0].FileSystemBlockSize);
            }
        }

        private static LinuxFilesystem SampleTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.User = 0;
            Fs.Fs.Root.Group = 0;
            Fs.Fs.Root.Mode = 0x1FF; // 0777
            Fs.Fs.Root.Created = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            Fs.Fs.Root.Modified = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);

            var Hello = new FFile("hello.txt", 1234, 56, 0x1FF, Encoding.ASCII.GetBytes("hello pfs3\n"));
            Hello.Created = new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc);
            Hello.Modified = new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc);
            Fs.Fs.Root.Items.Add(Hello);

            Fs.Fs.Root.Items.Add(new FFile("empty.bin", 0, 0, 0x1B6, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 10, 20, 0x124, Pattern(70000)));
            string LongName = new string('L', 100) + ".txt";
            Fs.Fs.Root.Items.Add(new FFile(LongName, 0, 0, 0x16D, Encoding.ASCII.GetBytes("long name data\n")));
            Fs.Fs.Root.Items.Add(new FFile("café.txt", 0, 0, 0x1B6, Encoding.ASCII.GetBytes("latin1\n")));

            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "subdir/nested.txt"));

            var Hard1 = new FFile("hard1", 0, 0, 0x1B6, Encoding.ASCII.GetBytes("hardlink data\n")) { HardlinkId = 77 };
            Fs.Fs.Root.Items.Add(Hard1);

            Fs.Fs.Root.Items.Add(new FDir("empty_dir", 0, 0, 0x1FF));

            var Sub = new FDir("subdir", 0, 0, 0x1FF);
            Sub.Items.Add(new FFile("subdir/nested.txt", 0, 0, 0x1B6, Encoding.ASCII.GetBytes("nested\n")));
            Sub.Items.Add(new FFile("subdir/hard2", 0, 0, 0x1B6, Encoding.ASCII.GetBytes("hardlink data\n")) { HardlinkId = 77 });
            var Deeper = new FDir("subdir/deeper", 0, 0, 0x16D);
            Deeper.Items.Add(new FFile("subdir/deeper/deep.txt", 0, 0, 0x124, Encoding.ASCII.GetBytes("deep\n")));
            Sub.Items.Add(Deeper);
            Fs.Fs.Root.Items.Add(Sub);
            return Fs;
        }

        [Fact]
        public void Writer_RoundTripsFullTree_WithMetadataLinksAndLongNames()
        {
            var Fs = SampleTree();
            Fs.FsSize = 8L * 1024 * 1024;
            Fs.SetFilesystemOption("pfs3", "name", "TESTVOL");
            var Plugin = new Pfs3FilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.Equal(8 * 1024 * 1024, Image.Length);
            Assert.True(Pfs3Reader.IsPfs3(Image));
            Assert.True(Plugin.DetectFilesystem(new ImageData(Image)));

            var Reader = new Pfs3Reader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal("TESTVOL", Reader.VolumeName);
            Assert.Equal(16384u, Reader.TotalBlocks);
            Assert.True(Reader.TryGetRootFsItem(out uint RootU, out uint RootG, out uint RootMode));
            Assert.Equal(0u, RootU);
            Assert.Equal(0u, RootG);
            Assert.Equal(0x1FFu, RootMode);

            var Hello = Find(Reader, "/hello.txt");
            Assert.Equal(1234u, Hello.User);
            Assert.Equal(56u, Hello.Group);
            Assert.Equal(0x1FFu, Hello.Mode);
            Assert.Equal(new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc), Hello.Modified);
            Assert.Equal("hello pfs3\n", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Empty(Reader.Read("/empty.bin"));
            Assert.Equal(Pattern(70000), Reader.Read("/big.bin"));
            Assert.Equal(0x124u, Find(Reader, "/big.bin").Mode);
            string LongName = new string('L', 100) + ".txt";
            Assert.Equal("long name data\n", Encoding.ASCII.GetString(Reader.Read("/" + LongName)));
            Assert.Equal(0x16Du, Find(Reader, "/" + LongName).Mode);
            Assert.Equal("latin1\n", Encoding.ASCII.GetString(Reader.Read("/café.txt")));
            Assert.Equal(FilesystemItemType.SymLink, Find(Reader, "/link").NodeType);
            Assert.Equal("subdir/nested.txt", Reader.ReadLink("/link"));
            Assert.Equal("nested\n", Encoding.ASCII.GetString(Reader.Read("/subdir/nested.txt")));
            Assert.Equal("deep\n", Encoding.ASCII.GetString(Reader.Read("/subdir/deeper/deep.txt")));
            Assert.Empty(Reader.ReadDir("/empty_dir"));

            var Hard1 = Find(Reader, "/hard1");
            var Hard2 = Find(Reader, "/subdir/hard2");
            Assert.Equal(Hard1.InodeId, Hard2.InodeId);
            Assert.Equal(2u, Hard1.LinkCount);
            Assert.Equal("hardlink data\n", Encoding.ASCII.GetString(Reader.Read("/hard1")));
            Assert.Equal("hardlink data\n", Encoding.ASCII.GetString(Reader.Read("/subdir/hard2")));

            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(0x1FFu, Imported.Fs.Root.Mode);
            var ImpHello = (FFile)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "hello.txt");
            Assert.Equal(1234u, ImpHello.User);
            Assert.Equal(56u, ImpHello.Group);
            Assert.Equal(0x1FFu, ImpHello.Mode);
            Assert.Equal(Pattern(70000), ((FFile)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "big.bin")).Content);
            Assert.Equal("subdir/nested.txt",
                ((FLink)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "link")).Target);
            var ImpHard1 = Imported.Fs.Root.Items.Single(I => I.ShortFilename == "hard1");
            var ImpSub = (FDir)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "subdir");
            var ImpHard2 = ImpSub.Items.Single(I => I.ShortFilename == "hard2");
            Assert.Equal(ImpHard1.HardlinkId, ImpHard2.HardlinkId);
            Assert.NotNull(ImpHard1.HardlinkId);
        }

        [Fact]
        public void Writer_BuildsLargeDirectoryAndSupportsOptions()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 8L * 1024 * 1024;
            Fs.SetFilesystemOption("pfs3", "type", "pfs2");
            Fs.SetFilesystemOption("pfs3", "reserved-blksize", "2048");
            for (int I = 0; I < 300; I++)
                Fs.Fs.Root.Items.Add(new FFile($"file_{I:D4}.txt", 0, 0, 0x1B6,
                    new byte[] { (byte)(I & 0xFF) }));
            var BigDir = new FDir("bigdir", 0, 0, 0x1FF);
            var Names = new List<string>();
            for (int I = 0; I < 170; I++)
            {
                string Name = new string((char)('a' + (I % 26)), 60) + "_" + I.ToString("D4") + ".bin";
                Names.Add(Name);
                BigDir.Items.Add(new FFile("bigdir/" + Name, 0, 0, 0x1B6, Encoding.ASCII.GetBytes("x")));
            }
            Fs.Fs.Root.Items.Add(BigDir);

            var Plugin = new Pfs3FilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            var Reader = new Pfs3Reader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(Pfs3Format.IdPfs2Disk, Reader.DiskType);
            Assert.Equal(2048, Reader.ReservedBlockBytes);

            var Root = Reader.ReadDir("/");
            Assert.Equal(301, Root.Length);
            for (int I = 0; I < 300; I++)
            {
                string Name = $"file_{I:D4}.txt";
                Assert.Equal(new byte[] { (byte)(I & 0xFF) }, Reader.Read("/" + Name));
            }
            var Entries = Reader.ReadDir("/bigdir");
            Assert.Equal(170, Entries.Length);
            foreach (string Name in Names)
                Assert.Equal("x", Encoding.ASCII.GetString(Reader.Read("/bigdir/" + Name)));

            // Explicit blocks and 4096-byte metadata blocks.
            var Small = new LinuxFilesystem();
            Small.SetFilesystemOption("pfs3", "blocks", "4096");
            Small.SetFilesystemOption("pfs3", "reserved-blksize", "4096");
            Small.Fs.Root.Items.Add(new FFile("small.txt", 0, 0, 0x1FF, Encoding.ASCII.GetBytes("small\n")));
            Writer = Plugin.GetFilesystemWriter(Small);
            Writer.WriteFs(Small);
            Assert.Equal(4096 * 512, Writer.RawStream.Length);
            var SmallReader = new Pfs3Reader(Writer.RawStream);
            Assert.Equal(4096, SmallReader.ReservedBlockBytes);
            Assert.Equal("small\n", Encoding.ASCII.GetString(SmallReader.Read("/small.txt")));

            // Auto size (8 MiB default).
            var Auto = new LinuxFilesystem();
            Auto.Fs.Root.Items.Add(new FFile("auto.txt", 0, 0, 0x1FF, Encoding.ASCII.GetBytes("auto\n")));
            Writer = Plugin.GetFilesystemWriter(Auto);
            Writer.WriteFs(Auto);
            Assert.Equal(8 * 1024 * 1024, Writer.RawStream.Length);
            Assert.Equal("auto\n", Encoding.ASCII.GetString(new Pfs3Reader(Writer.RawStream).Read("/auto.txt")));
        }

        [Fact]
        public void Pipeline_InspectsAndLoadsRdbWithNestedPfs3()
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new AmigaRdbImagePlugin());
            Proc.Plugins.Load(new Pfs3FilesystemPlugin());

            byte[] Data = Fixture("pfs.hdf.gz");
            var Root = new ImageInspector(Proc.Plugins).Inspect("pfs.hdf", Data, "pfs.hdf");
            Assert.Equal("amiga-rdb", Root.Format);
            var Child = Assert.Single(Root.Children);
            Assert.Equal("PDH0", Child.Name);
            Assert.Equal("pfs3", Child.Format);

            var Blob = new BaseImageBlob();
            Assert.True(new ImagePipeline(Proc.Plugins, Blob).Load(Data, "pfs.hdf"));
            var Fs = Blob.GetFilesystem();
            Assert.NotNull(Fs);
            Assert.Equal("pfs3", Fs.FilesystemFormat);
            Assert.Contains("xSysInfo", Encoding.Latin1.GetString(
                ((FFile)Fs.GetElement("S/Startup-Sequence")).Content));
        }

        [Fact]
        public void RdbAndPfs_RejectInvalidImages()
        {
            var Rdb = new AmigaRdbImagePlugin();
            byte[] Empty = new byte[32768];
            Assert.False(Rdb.DetectImage(new ImageData(Empty)));
            Assert.False(Pfs3Reader.IsPfs3(Empty));
            Assert.Throws<InvalidOperationException>(() => new Pfs3Reader(Empty));

            byte[] BadMagic = Fixture("small.hdf.gz");
            BadMagic[0] = (byte)'X';
            Assert.False(AmigaRdb.TryParse(BadMagic, out _));
            Assert.False(Rdb.DetectImage(new ImageData(BadMagic)));
            Assert.False(Pfs3Reader.IsPfs3(BadMagic));

            byte[] NoPartList = Fixture("small.hdf.gz");
            AmigaRdb.WriteBe32(NoPartList, 0x1C, 0xFFFFFFFF);
            Assert.True(Rdb.DetectImage(new ImageData(NoPartList)));
            Assert.Empty(Rdb.GetImages(new ImageData(NoPartList)));
            Assert.False(AmigaRdb.TryParse(NoPartList, out var Parts) && Parts.Count > 0);

            byte[] GarbageRoot = Fixture("small.hdf.gz");
            GarbageRoot[65536 + 1024] = 0;
            Assert.False(AmigaRdb.IsPfsDosType(0x12345678));
            Assert.False(Pfs3Reader.IsPfs3(GarbageRoot));
        }

        [Fact]
        public void Writer_RejectsInvalidInput()
        {
            var Plugin = new Pfs3FilesystemPlugin();

            var Bad = new LinuxFilesystem();
            Bad.FsSize = 8L * 1024 * 1024;
            Bad.Fs.Root.Items.Add(new FFile("Readme.txt", 0, 0, 0x1FF, new byte[1]));
            Bad.Fs.Root.Items.Add(new FFile("README.TXT", 0, 0, 0x1FF, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.FsSize = 8L * 1024 * 1024;
            Bad.Fs.Root.Items.Add(new FFile("bad:name", 0, 0, 0x1FF, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.FsSize = 8L * 1024 * 1024;
            Bad.Fs.Root.Items.Add(new FFile(new string('a', 108), 0, 0, 0x1FF, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.FsSize = 8L * 1024 * 1024;
            Bad.Fs.Root.Items.Add(new FChar("dev", 0, 0, 0x1FF));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.FsSize = 8L * 1024 * 1024;
            Bad.SetFilesystemOption("pfs3", "name", new string('N', 31));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.FsSize = 4096;
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.FsSize = 8L * 1024 * 1024;
            Bad.SetFilesystemOption("pfs3", "reserved-blksize", "1536");
            Assert.False(Plugin.CheckFilesystem(Bad));
        }
    }
}
