using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAncientFs;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;
using FsChar = NyaFs.Filesystem.Universal.Items.Char;
using FsDir = NyaFs.Filesystem.Universal.Items.Dir;
using FsFile = NyaFs.Filesystem.Universal.Items.File;
using FsLink = NyaFs.Filesystem.Universal.Items.SymLink;

namespace NyaFsTests
{
    public class SosTests
    {
        private static readonly int[] ProDosToDos =
        {
            0, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 15
        };

        private static byte[] ReadFixture(string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory,
                "Fixtures", "sos", Name);
            if (!File.Exists(Path))
                return null;
            using (var Stream = File.OpenRead(Path))
            using (var Gzip = new GZipStream(Stream, CompressionMode.Decompress))
            using (var Output = new MemoryStream())
            {
                Gzip.CopyTo(Output);
                return Output.ToArray();
            }
        }

        private static byte[] Pattern(int Length, int Seed = 7) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * Seed + 3) & 0xFF)).ToArray();

        private static string Sha256Hex(byte[] Data) =>
            Convert.ToHexString(SHA256.HashData(Data)).ToLowerInvariant();

        private static byte[] ToProDosOrder(byte[] Data)
        {
            var Result = new byte[Data.Length];
            int Tracks = Data.Length / (16 * 256);
            for (int Track = 0; Track < Tracks; Track++)
            {
                for (int Sector = 0; Sector < 16; Sector++)
                {
                    int Source = (Track * 16 + ProDosToDos[Sector]) * 256;
                    int Target = (Track * 16 + Sector) * 256;
                    Array.Copy(Data, Source, Result, Target, 256);
                }
            }
            return Result;
        }

        [Fact]
        public void Sos_ReadsRealSos10Fixture()
        {
            var Data = ReadFixture("sos-10-sysutils.dsk.gz");
            if (Data == null)
                return;

            Assert.True(SosReader.IsSos(Data, "sos-10-sysutils.dsk"));
            Assert.True(SosReader.IsSos(Data, "sos-10-sysutils.dsk", out bool ProDosOrder));
            Assert.False(ProDosOrder);

            var Reader = new SosReader(Data, "sos-10-sysutils.dsk");
            Assert.Equal("UTILITY", Reader.VolumeName);
            Assert.Equal(280, Reader.TotalBlocks);
            Assert.Equal(39, Reader.EntryLength);
            Assert.Equal(12, Reader.EntriesPerBlock);
            Assert.Equal(6, Reader.BitmapBlock);
            Assert.Equal(13, Reader.DeclaredFileCount);
            Assert.Equal(13, Reader.FileCount);
            Assert.False(Reader.ProDosOrder);
            Assert.Equal("dos33", Reader.SectorOrder);
            Assert.True(Reader.HasSosSignature);
            Assert.True(Reader.IsComplete);
            Assert.Equal(0, Reader.SkippedEntries);
            Assert.Equal(new DateTime(1980, 11, 20, 12, 0, 0), Reader.VolumeCreated);
            Assert.Equal(DateTime.MinValue, Reader.VolumeModified);
            Assert.Equal(Data.Length, Reader.VolumeBytes);

            Assert.True(Reader.TryGetRootFsItem(out uint User, out uint Group, out uint Mode));
            Assert.Equal(0u, User);
            Assert.Equal(0u, Group);
            Assert.Equal(0x1EDu, Mode);

            var Root = Reader.ReadDir("/");
            Assert.Equal(13, Root.Length);
            Assert.All(Root, E => Assert.Equal(FilesystemItemType.File, E.NodeType));

            var Scp = Root.Single(E => E.ShortName == "SCP.CODE");
            Assert.Equal(0x124u, Scp.Mode);
            Assert.Equal(22528u, Scp.Size);
            Assert.Equal(new DateTime(1980, 11, 20, 12, 0, 0), Scp.Created);
            Assert.Equal(new DateTime(1980, 11, 20, 12, 0, 0), Scp.Modified);
            Assert.Equal(0x02, Reader.GetFileType("/SCP.CODE"));
            Assert.Equal(0, Reader.GetAuxType("/SCP.CODE"));
            Assert.Equal(0x01, Reader.GetAccessFlags("/SCP.CODE"));
            Assert.Equal(2, Reader.GetFileStorageType("/SCP.CODE"));
            Assert.Equal("f4ecb5738434093ba66b89024832aaf54d3e5301d96e6e3fa57848ed9929c82b",
                Sha256Hex(Reader.Read("/SCP.CODE")));
            Assert.Equal("f4ecb5738434093ba66b89024832aaf54d3e5301d96e6e3fa57848ed9929c82b",
                Sha256Hex(Reader.Read("/scp.code")));

            var Misc = Root.Single(E => E.ShortName == "SYSTEM.MISCINFO");
            Assert.Equal(0x124u, Misc.Mode);
            Assert.Equal(0x05, Reader.GetFileType("/SYSTEM.MISCINFO"));
            Assert.Equal(1, Reader.GetFileStorageType("/SYSTEM.MISCINFO"));
            Assert.Equal(512, Reader.Read("/SYSTEM.MISCINFO").Length);
            Assert.Equal("29d682a92aaee48201c26d8af46a69486aa78a5c9b338b7fd5cad7c2736979df",
                Sha256Hex(Reader.Read("/SYSTEM.MISCINFO")));

            var Qume = Root.Single(E => E.ShortName == "QUME.DRIVER");
            Assert.Equal(0x54, Reader.GetAuxType("/QUME.DRIVER"));
            Assert.Equal(2048u, Qume.Size);
            Assert.Equal("d4968de60b76758a030c140166ec1500844f39d4f4981afbebc298c5047fe9ce",
                Sha256Hex(Reader.Read("/QUME.DRIVER")));

            var Writable = Root.Single(E => E.ShortName == "SYSTEMP00001");
            Assert.Equal(0x1A4u, Writable.Mode);
            Assert.Equal(DateTime.MinValue, Writable.Created);
            Assert.Equal(DateTime.MinValue, Writable.Modified);
            Assert.Equal(0x05, Reader.GetFileType("/SYSTEMP00001"));
            Assert.Equal("2d87c7b7a70eb048c34b7aa84bad206c9e8d88b7b2e9a17e78a09f3d068a0868",
                Sha256Hex(Reader.Read("/SYSTEMP00001")));

            Assert.Equal("sos:2", Reader.GetDirectoryIdentity("/"));
            Assert.Null(Reader.GetDirectoryIdentity("/SCP.CODE"));
            Assert.Null(Reader.Read("/MISSING"));
            Assert.Empty(Reader.ReadDir("/SUB"));
            Assert.Null(Reader.ReadLink("/SCP.CODE"));
            Assert.Null(Reader.ReadDevice("/SCP.CODE"));
        }

        [Fact]
        public void Sos_ReadsRealNestedFixture()
        {
            var Data = ReadFixture("sos-cobol-demo.dsk.gz");
            if (Data == null)
                return;

            Assert.True(SosReader.IsSos(Data, "sos-cobol-demo.dsk"));
            var Reader = new SosReader(Data, "sos-cobol-demo.dsk");
            Assert.Equal("DEMO", Reader.VolumeName);
            Assert.Equal(280, Reader.TotalBlocks);
            Assert.Equal(13, Reader.EntriesPerBlock);
            Assert.True(Reader.HasSosSignature);
            Assert.True(Reader.IsComplete);
            Assert.Equal(7, Reader.FileCount);

            var Root = Reader.ReadDir("/");
            Assert.Equal(4, Root.Length);
            var Stock1 = Root.Single(E => E.ShortName == "STOCK1.CBL");
            Assert.Equal(FilesystemItemType.File, Stock1.NodeType);
            Assert.Equal(0x03, Reader.GetFileType("/STOCK1.CBL"));
            Assert.Equal(0x1A4u, Stock1.Mode);
            Assert.Equal(new DateTime(1982, 5, 24, 16, 17, 0), Stock1.Created);
            Assert.Equal(new DateTime(1982, 5, 24, 16, 17, 0), Stock1.Modified);
            Assert.Equal("e66d6411a938c41fd80602701d61001e60a2b7256a92e917ece6997afc03133c",
                Sha256Hex(Reader.Read("/STOCK1.CBL")));

            var Stock2 = Root.Single(E => E.ShortName == "STOCK2.CBL");
            Assert.Equal(new DateTime(1982, 5, 24, 16, 18, 0), Stock2.Created);
            Assert.Equal(new DateTime(1982, 5, 24, 16, 19, 0), Stock2.Modified);
            Assert.Equal("3ecb60219ce1fc5aad52e693c7becb01578f9811047205561558f4698ea2eaf8",
                Sha256Hex(Reader.Read("/STOCK2.CBL")));

            var Dir = Root.Single(E => E.ShortName == "COBOL");
            Assert.Equal(FilesystemItemType.Directory, Dir.NodeType);
            Assert.Equal(0x1EDu, Dir.Mode);
            Assert.Equal(0u, Dir.Size);
            Assert.Equal(new DateTime(1982, 8, 2, 14, 27, 0), Dir.Created);
            Assert.Equal("sos:38", Reader.GetDirectoryIdentity("/COBOL"));
            Assert.Equal(4, Reader.ReadDir("/COBOL").Length);
            Assert.Null(Reader.Read("/COBOL"));
            Assert.Empty(Reader.ReadDir("/COBOL/FORMS2.CH1"));
            Assert.Empty(Reader.ReadDir("/MISSING"));

            var Children = Reader.ReadDir("/COBOL");
            Assert.Contains(Children, E => E.ShortName == "FORMS2.CH1");
            Assert.Contains(Children, E => E.ShortName == "FORMS2.CH2");
            Assert.Contains(Children, E => E.ShortName == "FORMS2.GN1");
            Assert.Contains(Children, E => E.ShortName == "FORMS2.GN2");
            Assert.All(Children, E => Assert.Equal(0x1A4u, E.Mode));
            Assert.All(Children, E => Assert.Equal(0x04, Reader.GetFileType("/" + E.Path)));

            var Ch1 = Children.Single(E => E.ShortName == "FORMS2.CH1");
            Assert.Equal(54u, Ch1.Size);
            Assert.Equal(new DateTime(1982, 8, 2, 15, 14, 0), Ch1.Created);
            Assert.Equal(new DateTime(1982, 5, 28, 9, 48, 0), Ch1.Modified);
            Assert.Equal(1, Reader.GetFileStorageType("/COBOL/FORMS2.CH1"));
            Assert.Equal("ba2ae14c9255c973c54471dd274601027ec10ae52f9104f7abeddbf55c6252ea",
                Sha256Hex(Reader.Read("/COBOL/FORMS2.CH1")));

            Assert.Equal("d8be49a153c191604cf001c21c5887378a9dbc94577666bdf6f450dcf9e82020",
                Sha256Hex(Reader.Read("/COBOL/FORMS2.CH2")));
            Assert.Equal("c3d4d67aecd2eb4fd72038dc98c8e2900c212a18a4aca87b73fd7078b988730c",
                Sha256Hex(Reader.Read("/COBOL/FORMS2.GN1")));
            var Gn2 = Children.Single(E => E.ShortName == "FORMS2.GN2");
            Assert.Equal(6799u, Gn2.Size);
            Assert.Equal(2, Reader.GetFileStorageType("/COBOL/FORMS2.GN2"));
            Assert.Equal("b9a30568f5e538de57d120b1d1789b3918c4a62e360f1001c5ca49d192a9162f",
                Sha256Hex(Reader.Read("/COBOL/FORMS2.GN2")));
        }

        [Fact]
        public void Sos_ReadsProDosOrderCloneAndMarkerSeparation()
        {
            var Data = ReadFixture("sos-cobol-demo.dsk.gz");
            if (Data == null)
                return;

            var ProDos = ToProDosOrder(Data);
            Assert.True(SosReader.IsSos(ProDos, "clone.po"));
            Assert.True(SosReader.IsSos(ProDos, "clone.po", out bool Order));
            Assert.True(Order);

            // Wrong extension still parses DOS order because only DOS order is valid.
            Assert.True(SosReader.IsSos(Data, "wrong.po", out bool WrongExtOrder));
            Assert.False(WrongExtOrder);

            var Reader = new SosReader(ProDos, "clone.po");
            Assert.True(Reader.ProDosOrder);
            Assert.Equal("prodos", Reader.SectorOrder);
            Assert.Equal("DEMO", Reader.VolumeName);
            Assert.True(Reader.IsComplete);
            Assert.Equal(4, Reader.ReadDir("/").Length);
            Assert.Equal(4, Reader.ReadDir("/COBOL").Length);
            Assert.Equal("e66d6411a938c41fd80602701d61001e60a2b7256a92e917ece6997afc03133c",
                Sha256Hex(Reader.Read("/STOCK1.CBL")));
            Assert.Equal("b9a30568f5e538de57d120b1d1789b3918c4a62e360f1001c5ca49d192a9162f",
                Sha256Hex(Reader.Read("/COBOL/FORMS2.GN2")));

            // Without the SOS volume marker the regular ProDOS plugin owns the image.
            var NoMarker = (byte[])ProDos.Clone();
            NoMarker[1024 + 4 + 0x10] = 0;
            Assert.False(SosReader.IsSos(NoMarker, "prodos.po"));
            Assert.True(ProDosReader.IsProDos(NoMarker, "prodos.po"));
        }

        [Fact]
        public void Sos_PluginDetectsImportsAndLoadsViaPipeline()
        {
            var Data = ReadFixture("sos-cobol-demo.dsk.gz");
            if (Data == null)
                return;

            var Plugin = new SosFilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new NyaFs.ImageFormat.ImageData(Data, "sos-cobol-demo.dsk")));
            Assert.False(Plugin.DetectFilesystem(new NyaFs.ImageFormat.ImageData(new byte[143360], "blank.dsk")));

            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(new NyaFs.ImageFormat.ImageData(Data, "sos-cobol-demo.dsk"))
                .ReadToFs(Imported);
            Assert.Equal(4, Imported.Fs.Root.Items.Count);
            var Dir = Imported.Fs.Root.Items.Single(I => I.ShortFilename == "COBOL") as FsDir;
            Assert.NotNull(Dir);
            Assert.Equal(4, Dir.Items.Count);
            var Ch1 = Dir.Items.Single(I => I.ShortFilename == "FORMS2.CH1") as FsFile;
            Assert.NotNull(Ch1);
            Assert.Equal(54, Ch1.Content.Length);
            Assert.Equal(0x1A4u, Ch1.Mode);
            Assert.Equal(new DateTime(1982, 8, 2, 15, 14, 0), Ch1.Created);
            Assert.Equal(new DateTime(1982, 5, 28, 9, 48, 0), Ch1.Modified);

            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs_sos_pipeline.dsk");
            File.WriteAllBytes(Path, ToProDosOrder(Data)); // .dsk extension but .po content
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(Plugin);
                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Path + "\"" }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("sos", Fs.FilesystemFormat);
                Assert.NotNull(Fs.GetElement("STOCK1.CBL"));
                Assert.NotNull(Fs.GetElement("COBOL/FORMS2.GN2"));
            }
            finally
            {
                File.Delete(Path);
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
            }
        }

        [Fact]
        public void Sos_DetectsCorruptAndIncompleteImages()
        {
            Assert.False(SosReader.IsSos(null));
            Assert.False(SosReader.IsSos(Array.Empty<byte>()));
            Assert.False(SosReader.IsSos(new byte[143360], "blank.dsk"));
            Assert.False(SosReader.IsSos(new byte[512], "short.dsk"));

            var Data = ReadFixture("sos-cobol-demo.dsk.gz");
            if (Data == null)
                return;

            var Trailing = new byte[Data.Length + 3];
            Array.Copy(Data, Trailing, Data.Length);
            Assert.False(SosReader.IsSos(Trailing, "odd.dsk"));

            // Corrupt the COBOL subdirectory entry key pointer in the ProDOS copy.
            var ProDos = ToProDosOrder(Data);
            int EntryOffset = 1024 + 4 + 4 * 39; // header + slot 4 = COBOL on root block 2
            ProDos[EntryOffset + 17] = 1;
            ProDos[EntryOffset + 18] = 0;
            Assert.True(SosReader.IsSos(ProDos, "bad.po"));
            var Reader = new SosReader(ProDos, "bad.po");
            Assert.False(Reader.IsComplete);
            Assert.Contains(Reader.ReadDir("/"), E => E.ShortName == "COBOL");
            Assert.Empty(Reader.ReadDir("/COBOL"));

            // Duplicate names mark the directory incomplete and get a unique suffix.
            var Two = new LinuxFilesystem();
            Two.Fs.Root.Items.Add(new FsFile("A.TXT", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("a")));
            Two.Fs.Root.Items.Add(new FsFile("B.TXT", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("b")));
            var Writer = new SosWriter(280 * 512, "P", true, "auto", 13, SparsePolicy.Auto);
            Assert.True(Writer.CheckFilesystem(Two));
            Writer.WriteFs(Two);
            var Dup = (byte[])Writer.RawStream.Clone();
            int First = 1024 + 4 + 39;
            int Second = First + 39;
            Array.Copy(Dup, First, Dup, Second, 39);
            var DupReader = new SosReader(Dup, "dup.po");
            Assert.False(DupReader.IsComplete);
            var Names = DupReader.ReadDir("/").Select(E => E.ShortName).ToArray();
            Assert.Contains("A.TXT", Names);
            Assert.Contains("A.TXT~2", Names);
        }

        [Fact]
        public void Sos_WriterRoundTripNestedSparseAndTree()
        {
            var SmallContent = Encoding.ASCII.GetBytes("Hello SOS world!\n");
            var Small = new FsFile("hello.text", 0, 0, 0x1A4, SmallContent)
            {
                Created = new DateTime(1985, 9, 3, 12, 34, 0),
                Modified = new DateTime(1985, 9, 3, 12, 34, 0)
            };
            var ReadOnlyContent = Pattern(700);
            var ReadOnly = new FsFile("READONLY.DATA", 0, 0, 0x124, ReadOnlyContent)
            {
                Created = new DateTime(1990, 1, 2, 3, 4, 0),
                Modified = new DateTime(1991, 2, 3, 4, 5, 0)
            };
            var BigContent = Pattern(120000, 13);
            var Big = new FsFile("BIG.BIN", 0, 0, 0x1A4, BigContent)
            {
                Created = new DateTime(2000, 1, 1, 0, 0, 0),
                Modified = new DateTime(2000, 1, 1, 0, 1, 0)
            };
            var SparseContent = new byte[10 * 512];
            var Sparse = new FsFile("SPARSE.BIN", 0, 0, 0x1A4, SparseContent)
            {
                Created = new DateTime(2020, 5, 6, 7, 8, 0),
                Modified = new DateTime(2020, 5, 6, 7, 9, 0)
            };
            Sparse.FileRanges.Add(new FileRange(512, 8 * 512, FileRangeKind.Hole));
            var TreeContent = new byte[131073];
            TreeContent[0] = (byte)'X';
            TreeContent[131072] = (byte)'Y';
            var SparseTree = new FsFile("SPARSETREE.BIN", 0, 0, 0x1A4, TreeContent)
            {
                Created = new DateTime(2020, 5, 7, 7, 8, 0),
                Modified = new DateTime(2020, 5, 7, 7, 9, 0)
            };
            SparseTree.FileRanges.Add(new FileRange(512, 255 * 512, FileRangeKind.Hole));
            var Empty = new FsFile("EMPTY.BIN", 0, 0, 0x1A4, Array.Empty<byte>())
            {
                Created = new DateTime(2022, 2, 2, 2, 2, 0),
                Modified = new DateTime(2022, 2, 2, 2, 2, 0)
            };
            var Sub = new FsDir("sub", 0, 0, 0x1ED)
            {
                Created = new DateTime(2021, 6, 7, 8, 9, 0),
                Modified = new DateTime(2021, 6, 7, 8, 10, 0)
            };
            for (int I = 0; I < 16; I++)
            {
                Sub.Items.Add(new FsFile($"FILE{I:D2}.TXT", 0, 0, 0x1A4,
                    Encoding.ASCII.GetBytes($"file {I}\n"))
                {
                    Created = new DateTime(2022, 1, 1, 0, I, 0),
                    Modified = new DateTime(2022, 1, 1, 1, I, 0)
                });
            }
            var EmptyDir = new FsDir("EMPTY", 0, 0, 0x16D)
            {
                Created = new DateTime(2023, 1, 1, 0, 0, 0),
                Modified = new DateTime(2023, 1, 1, 0, 0, 0)
            };
            Sub.Items.Add(EmptyDir);

            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(Small);
            Fs.Fs.Root.Items.Add(ReadOnly);
            Fs.Fs.Root.Items.Add(Big);
            Fs.Fs.Root.Items.Add(Sparse);
            Fs.Fs.Root.Items.Add(SparseTree);
            Fs.Fs.Root.Items.Add(Empty);
            Fs.Fs.Root.Items.Add(Sub);
            Fs.FsSize = 280 * 512;

            var Writer = new SosWriter(Fs.FsSize, "testvol", false, "auto", 13, SparsePolicy.Auto);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;
            Assert.Equal(143360, Image.Length);

            Assert.True(SosReader.IsSos(Image, "written.dsk"));
            var Reader = new SosReader(Image, "written.dsk");
            Assert.False(Reader.ProDosOrder);
            Assert.Equal("TESTVOL", Reader.VolumeName);
            Assert.Equal(280, Reader.TotalBlocks);
            Assert.Equal(13, Reader.EntriesPerBlock);
            Assert.True(Reader.HasSosSignature);
            Assert.True(Reader.IsComplete);
            Assert.Equal(22, Reader.FileCount);

            var Root = Reader.ReadDir("/");
            Assert.Equal(7, Root.Length);
            Assert.Equal(new[] { "HELLO.TEXT", "READONLY.DATA", "BIG.BIN", "SPARSE.BIN",
                "SPARSETREE.BIN", "EMPTY.BIN", "SUB" },
                Root.Select(E => E.ShortName).ToArray());

            Assert.Equal(0x04, Reader.GetFileType("/HELLO.TEXT"));
            Assert.Equal(SmallContent, Reader.Read("/HELLO.TEXT"));
            Assert.Equal(new DateTime(1985, 9, 3, 12, 34, 0),
                Root.Single(E => E.ShortName == "HELLO.TEXT").Created);
            Assert.Equal("453d1ca71c79dbe5036de8faa1f1407c61a1444764beb1f9d46e6c65414e55c0",
                Sha256Hex(Reader.Read("/HELLO.TEXT")));

            var ReadOnlyEntry = Root.Single(E => E.ShortName == "READONLY.DATA");
            Assert.Equal(0x124u, ReadOnlyEntry.Mode);
            Assert.Equal(0x05, Reader.GetFileType("/READONLY.DATA"));
            Assert.Equal(2, Reader.GetFileStorageType("/READONLY.DATA"));
            Assert.Equal(new DateTime(1990, 1, 2, 3, 4, 0), ReadOnlyEntry.Created);
            Assert.Equal(new DateTime(1991, 2, 3, 4, 5, 0), ReadOnlyEntry.Modified);
            Assert.Equal(ReadOnlyContent, Reader.Read("/READONLY.DATA"));
            Assert.Equal("54e4fb4f9ba1bb6d7ae442025ad12b8a2491217b2508d03a1aa09323cb5297cf",
                Sha256Hex(Reader.Read("/READONLY.DATA")));

            Assert.Equal(BigContent, Reader.Read("/BIG.BIN"));
            Assert.Equal(0x06, Reader.GetFileType("/BIG.BIN"));
            Assert.Equal(2, Reader.GetFileStorageType("/BIG.BIN"));
            Assert.Equal("e316a8f09e43d7c6ed7e47b68a609e0fe45cc3faf86e8eab548b01efa7e9e5f0",
                Sha256Hex(Reader.Read("/BIG.BIN")));

            var SparseData = Reader.Read("/SPARSE.BIN");
            Assert.Equal(5120, SparseData.Length);
            Assert.All(SparseData, B => Assert.Equal(0, B));
            Assert.Equal("a11937f356a9b0ba592c82f5290bac8016cb33a3f9bc68d3490147c158ebb10d",
                Sha256Hex(SparseData));

            var TreeData = Reader.Read("/SPARSETREE.BIN");
            Assert.Equal(131073, TreeData.Length);
            Assert.Equal((byte)'X', TreeData[0]);
            Assert.Equal((byte)'Y', TreeData[131072]);
            Assert.All(TreeData.Skip(1).Take(131071), B => Assert.Equal(0, B));
            Assert.Equal(3, Reader.GetFileStorageType("/SPARSETREE.BIN"));
            Assert.Equal("e47618172e10da6e38f350a0534090bac2183a2447688b3024a0a9b5c8375fb4",
                Sha256Hex(TreeData));

            var EmptyEntry = Root.Single(E => E.ShortName == "EMPTY.BIN");
            Assert.Equal(0u, EmptyEntry.Size);
            Assert.Equal(0, Reader.Read("/EMPTY.BIN").Length);
            Assert.Equal(1, Reader.GetFileStorageType("/EMPTY.BIN"));
            Assert.Equal(0x1A4u, EmptyEntry.Mode);
            Assert.Equal(new DateTime(2022, 2, 2, 2, 2, 0), EmptyEntry.Created);

            var SubDir = Root.Single(E => E.ShortName == "SUB");
            Assert.Equal(FilesystemItemType.Directory, SubDir.NodeType);
            Assert.Equal(0x1EDu, SubDir.Mode);
            Assert.Equal(new DateTime(2021, 6, 7, 8, 9, 0), SubDir.Created);
            Assert.Equal(new DateTime(2021, 6, 7, 8, 10, 0), SubDir.Modified);
            var SubEntries = Reader.ReadDir("/SUB");
            Assert.Equal(17, SubEntries.Length);
            Assert.Equal(7, Reader.Read("/SUB/FILE00.TXT").Length);
            Assert.Equal("file 0\n", Encoding.ASCII.GetString(Reader.Read("/SUB/FILE00.TXT")));
            Assert.Equal("file 15\n", Encoding.ASCII.GetString(Reader.Read("/SUB/FILE15.TXT")));
            Assert.Equal("41b3fbbe4d8d6bbd44c4b610bb678c55dd53fdbe9a3ed257057ee1edf5136f5b",
                Sha256Hex(Reader.Read("/SUB/FILE00.TXT")));
            Assert.Equal("7e929ce0b4344d6061ffac95189b9abeee4189e292cbd3ac42a1b0e5afefceb4",
                Sha256Hex(Reader.Read("/SUB/FILE15.TXT")));
            var ChildEmptyDir = SubEntries.Single(E => E.ShortName == "EMPTY");
            Assert.Equal(FilesystemItemType.Directory, ChildEmptyDir.NodeType);
            Assert.Equal(0x16Du, ChildEmptyDir.Mode); // 0555
            Assert.Empty(Reader.ReadDir("/SUB/EMPTY"));

            Assert.Equal(new DateTime(2023, 1, 1, 0, 0, 0), Reader.VolumeCreated);
        }

        [Fact]
        public void Sos_WriterProDosOrderOptionsAndPluginValidation()
        {
            var Plugin = new SosFilesystemPlugin();
            var Options = new LinuxFilesystem();
            Assert.False(Plugin.TryApplyOption(Options, "name", "1BAD", out _));
            Assert.False(Plugin.TryApplyOption(Options, "name", new string('A', 16), out _));
            Assert.False(Plugin.TryApplyOption(Options, "name", "BAD_NAME", out _));
            Assert.True(Plugin.TryApplyOption(Options, "sos.name", "workdisk", out var Error));
            Assert.Null(Error);
            Assert.Equal("WORKDISK", Options.GetFilesystemOption("sos", "name", null));
            Assert.True(Plugin.TryApplyOption(Options, "blocks", "128", out _));
            Assert.False(Plugin.TryApplyOption(Options, "blocks", "7", out _));
            Assert.False(Plugin.TryApplyOption(Options, "blocks", "65536", out _));
            Assert.True(Plugin.TryApplyOption(Options, "order", "prodos", out _));
            Assert.False(Plugin.TryApplyOption(Options, "order", "bad", out _));
            Assert.True(Plugin.TryApplyOption(Options, "entries-per-block", "12", out _));
            Assert.False(Plugin.TryApplyOption(Options, "entries-per-block", "14", out _));
            Assert.True(Plugin.TryApplyOption(Options, "type", "system", out _));
            Assert.False(Plugin.TryApplyOption(Options, "type", "exe", out _));
            Assert.True(Plugin.TryApplyOption(Options, "sparse-files", "true", out _));
            Assert.False(Plugin.TryApplyOption(Options, "sparse-files", "maybe", out _));

            var Content = Pattern(600);
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("a.txt", 0, 0, 0x1A4, Content)
            {
                Created = new DateTime(2024, 5, 6, 7, 8, 0),
                Modified = new DateTime(2024, 5, 6, 7, 9, 0)
            });
            Fs.Fs.Root.Items.Add(new FsFile("BIN.DAT", 0, 0, 0x124, new byte[2000])
            {
                Created = new DateTime(2024, 5, 6, 7, 10, 0),
                Modified = new DateTime(2024, 5, 6, 7, 11, 0)
            });
            var Dir = new FsDir("DIR1", 0, 0, 0x1ED)
            {
                Created = new DateTime(2024, 5, 7, 0, 0, 0),
                Modified = new DateTime(2024, 5, 7, 0, 1, 0)
            };
            Dir.Items.Add(new FsFile("X", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("nested")));
            Fs.Fs.Root.Items.Add(Dir);
            Fs.FsSize = 128 * 512;
            Assert.True(Plugin.TryApplyOption(Fs, "name", "textvol", out _));
            Assert.True(Plugin.TryApplyOption(Fs, "order", "prodos", out _));
            Assert.True(Plugin.TryApplyOption(Fs, "entries-per-block", "12", out _));
            Assert.True(Plugin.TryApplyOption(Fs, "type", "text", out _));
            Assert.True(Plugin.TryApplyOption(Fs, "sparse-files", "false", out _));
            Assert.True(Plugin.CheckFilesystem(Fs));

            var Writer = Plugin.GetFilesystemWriter(Fs);
            Assert.IsType<SosWriter>(Writer);
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;
            Assert.Equal(65536, Image.Length);

            // ProDOS/SOS block order: root directory starts at offset 1024.
            Assert.Equal(0, Image[1024]);
            Assert.Equal(0, Image[1025]);
            Assert.Equal(3, Image[1026]);
            Assert.Equal(0, Image[1027]);
            Assert.Equal(0xF0 | 7, Image[1024 + 4]);
            Assert.Equal("TEXTVOL", Encoding.ASCII.GetString(Image, 1024 + 5, 7));
            Assert.Equal(0x75, Image[1024 + 4 + 0x10]);
            Assert.Equal(39, Image[1024 + 4 + 0x1F]);
            Assert.Equal(12, Image[1024 + 4 + 0x20]);
            Assert.Equal(3, Image[1024 + 4 + 0x21] | (Image[1024 + 4 + 0x22] << 8));
            Assert.Equal(6, Image[1024 + 4 + 0x23] | (Image[1024 + 4 + 0x24] << 8));
            Assert.Equal(128, Image[1024 + 4 + 0x25] | (Image[1024 + 4 + 0x26] << 8));
            Assert.Equal(0xC3, Image[1024 + 4 + 0x1E]);

            Assert.True(SosReader.IsSos(Image, "out.po"));
            var Reader = new SosReader(Image, "out.po");
            Assert.True(Reader.ProDosOrder);
            Assert.Equal("prodos", Reader.SectorOrder);
            Assert.Equal("TEXTVOL", Reader.VolumeName);
            Assert.Equal(128, Reader.TotalBlocks);
            Assert.Equal(12, Reader.EntriesPerBlock);
            Assert.True(Reader.HasSosSignature);
            Assert.True(Reader.IsComplete);
            Assert.Equal(3, Reader.ReadDir("/").Length);
            Assert.Equal(0x04, Reader.GetFileType("/A.TXT"));
            Assert.Equal(0x04, Reader.GetFileType("/BIN.DAT"));
            Assert.Equal(0x04, Reader.GetFileType("/DIR1/X"));
            Assert.Equal(0x124u, Reader.ReadDir("/").Single(E => E.ShortName == "BIN.DAT").Mode);
            Assert.Equal(Content, Reader.Read("/A.TXT"));
            Assert.Equal(2000, Reader.Read("/BIN.DAT").Length);
            Assert.All(Reader.Read("/BIN.DAT"), B => Assert.Equal(0, B));
            Assert.Equal(2, Reader.GetFileStorageType("/BIN.DAT")); // dense sapling
            Assert.Equal("nested", Encoding.ASCII.GetString(Reader.Read("/DIR1/X")));
            Assert.Equal(new DateTime(2024, 5, 6, 7, 8, 0),
                Reader.ReadDir("/").Single(E => E.ShortName == "A.TXT").Created);
            Assert.Equal(new DateTime(2024, 5, 7, 0, 0, 0),
                Reader.ReadDir("/").Single(E => E.ShortName == "DIR1").Created);
        }

        [Fact]
        public void Sos_WriterRejectsUnsupported()
        {
            var Valid = new SosWriter(280 * 512, "SOSVOL", false, "auto", 13, SparsePolicy.Auto);
            Assert.False(new SosWriter(7 * 512, "SOSVOL").CheckFilesystem(new LinuxFilesystem()));
            Assert.False(new SosWriter(280 * 512, "1BAD").CheckFilesystem(new LinuxFilesystem()));
            Assert.False(new SosWriter(280 * 512, "SOSVOL", false, "exe").CheckFilesystem(new LinuxFilesystem()));
            Assert.False(new SosWriter(280 * 512, "SOSVOL", false, "auto", 14).CheckFilesystem(new LinuxFilesystem()));

            var WithLink = new LinuxFilesystem();
            WithLink.Fs.Root.Items.Add(new FsLink("LINK", 0, 0, 0x1FF, "HELLO.TEXT"));
            Assert.False(Valid.CheckFilesystem(WithLink));

            var WithDevice = new LinuxFilesystem();
            WithDevice.Fs.Root.Items.Add(new FsChar("DEV", 0, 0, 0x1A4) { Major = 1, Minor = 3 });
            Assert.False(Valid.CheckFilesystem(WithDevice));

            var BadNames = new[] { "BAD_NAME", "1START", new string('A', 16) };
            foreach (string Name in BadNames)
            {
                var Bad = new LinuxFilesystem();
                Bad.Fs.Root.Items.Add(new FsFile(Name, 0, 0, 0x1A4, new byte[1]));
                Assert.False(Valid.CheckFilesystem(Bad));
            }

            var Duplicate = new LinuxFilesystem();
            Duplicate.Fs.Root.Items.Add(new FsFile("hello.txt", 0, 0, 0x1A4, new byte[1]));
            Duplicate.Fs.Root.Items.Add(new FsFile("HELLO.TXT", 0, 0, 0x1A4, new byte[1]));
            Assert.False(Valid.CheckFilesystem(Duplicate));

            var Full = new LinuxFilesystem();
            for (int I = 0; I < 51; I++)
                Full.Fs.Root.Items.Add(new FsFile("F" + I, 0, 0, 0x1A4, new byte[1]));
            Assert.True(Valid.CheckFilesystem(Full));
            Full.Fs.Root.Items.Add(new FsFile("F51", 0, 0, 0x1A4, new byte[1]));
            Assert.False(Valid.CheckFilesystem(Full));
            Assert.Throws<InvalidOperationException>(() => Valid.WriteFs(Full));

            var Small = new LinuxFilesystem();
            Small.Fs.Root.Items.Add(new FsFile("TOO.BIG", 0, 0, 0x1A4, new byte[1024]));
            Assert.False(new SosWriter(8 * 512, "SOSVOL").CheckFilesystem(Small));
            var Fits = new LinuxFilesystem();
            Fits.Fs.Root.Items.Add(new FsFile("FITS.BIN", 0, 0, 0x1A4, new byte[512]));
            Assert.True(new SosWriter(8 * 512, "SOSVOL").CheckFilesystem(Fits));
        }

        [Fact]
        public void Sos_StoreViaPipeline()
        {
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "nyafs_sos_store_pipeline.po");
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new SosFilesystemPlugin());

                var Fs = new LinuxFilesystem();
                Fs.Fs.Root.Items.Add(new FsFile("HELLO.TEXT", 0, 0, 0x1A4,
                    Encoding.ASCII.GetBytes("hello sos\n")));
                var Dir = new FsDir("DATA", 0, 0, 0x1ED);
                Dir.Items.Add(new FsFile("INNER.BIN", 0, 0, 0x1A4, Pattern(900)));
                Fs.Fs.Root.Items.Add(Dir);
                Proc.SetFs(Fs);

                Proc.Process(Parser.ParseScript("t", new[]
                {
                    "set ramfs sos.name PIPE",
                    "set ramfs sos.order prodos",
                    "set ramfs sos.blocks 280",
                    "set ramfs sos.entries-per-block 13",
                    "set ramfs sos.type auto",
                    "set ramfs sos.sparse-files auto",
                    "store \"" + Path + "\" ramfs sos"
                }));

                var Data = File.ReadAllBytes(Path);
                Assert.Equal(280 * 512, Data.Length);
                Assert.True(SosReader.IsSos(Data, "pipeline.po"));
                var Reader = new SosReader(Data, "pipeline.po");
                Assert.True(Reader.ProDosOrder);
                Assert.Equal("PIPE", Reader.VolumeName);
                Assert.True(Reader.IsComplete);
                Assert.Equal(2, Reader.ReadDir("/").Length);
                Assert.Equal("hello sos\n",
                    Encoding.ASCII.GetString(Reader.Read("/HELLO.TEXT")));
                Assert.Equal(Pattern(900), Reader.Read("/DATA/INNER.BIN"));
            }
            finally
            {
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
                if (File.Exists(Path))
                    File.Delete(Path);
            }
        }
    }
}
