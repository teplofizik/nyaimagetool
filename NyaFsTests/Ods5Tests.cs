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
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class Ods5Tests
    {
        private static readonly DateTime FixedTime =
            new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc);

        private static byte[] GzFixture(string Name)
        {
            string FilePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ods5", Name);
            Assert.True(File.Exists(FilePath), "Missing fixture " + FilePath);
            using var Stream = File.OpenRead(FilePath);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static byte[] Pattern(int Length, int Mul = 13, int Add = 7) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * Mul + Add) & 0xFF)).ToArray();

        private static DateTime Utc(int Y, int Mo, int D, int H, int Mi, int S) =>
            new DateTime(Y, Mo, D, H, Mi, S, DateTimeKind.Utc);

        private static FilesystemEntry Find(Ods5Reader Reader, string Path)
        {
            string Norm = Path.Trim('/');
            int Slash = Norm.LastIndexOf('/');
            string Dir = Slash < 0 ? "/" : "/" + Norm.Substring(0, Slash);
            string Name = Slash < 0 ? Norm : Norm.Substring(Slash + 1);
            return Reader.ReadDir(Dir).Single(E => E.ShortName == Name);
        }

        [Fact]
        public void Reader_ReadsIndependentFixture_WithLongLatin1Ucs2NamesSymlinksAndHardlinks()
        {
            byte[] Data = GzFixture("ods5-sample.img.gz");
            Assert.Equal(2048 * 512, Data.Length);
            Assert.True(Ods5Reader.IsOds5(Data));
            Assert.False(Ods2Reader.IsOds2(Data));
            var Plugin = new Ods5FilesystemPlugin();
            Assert.Equal("ods5", Plugin.Format);
            Assert.Contains("vms-efs", Plugin.Aliases);
            Assert.Contains("ods-5", Plugin.Aliases);
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data, "ods5-sample.img")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[4096], "bad.ods5")));

            var Reader = new Ods5Reader(Data, "ods5-sample.img");
            Assert.True(Reader.IsComplete);
            Assert.Equal("ODS5FIX", Reader.VolumeName);
            Assert.Equal(2048L * 512, Reader.VolumeBytes);
            Assert.Equal(2048L, Reader.TotalBlocksValue);
            Assert.Equal(128u, Reader.MaxFiles);
            Assert.Equal(0x0501, Reader.StructureLevel);
            Assert.True(Reader.HardlinksEnabled);
            Assert.Equal(1u, Reader.HomeBlockLbn);
            Assert.Equal(4u, Reader.IndexBitmapLbn);
            Assert.Equal(1, Reader.IndexBitmapBlocks);
            Assert.True(Reader.TryGetRootFsItem(out uint RootU, out uint RootG, out uint RootM));
            Assert.Equal(100u, RootU);
            Assert.Equal(200u, RootG);
            Assert.Equal(0x1EDu, RootM);
            Assert.Equal("ods5:4", Reader.GetDirectoryIdentity("/"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(15, Root.Length);
            Assert.DoesNotContain(Root, E => E.ShortName.StartsWith("INDEXF", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(Root, E => E.ShortName.StartsWith("BITMAP", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(FilesystemItemType.Directory, Find(Reader, "Sub.Dir.Name").NodeType);
            Assert.Equal(FilesystemItemType.SymLink, Find(Reader, "LINK.TXT").NodeType);

            var Readme = Find(Reader, "Readme.txt");
            Assert.Equal(FilesystemItemType.File, Readme.NodeType);
            Assert.Equal(100u, Readme.User);
            Assert.Equal(200u, Readme.Group);
            Assert.Equal(0x1A4u, Readme.Mode);
            Assert.Equal(Utc(2021, 5, 6, 7, 9, 9), Readme.Modified);
            Assert.Equal("OpenVMS ODS-5 sample volume\r\n",
                Encoding.ASCII.GetString(Reader.Read("Readme.txt")));

            var Cafe = Find(Reader, "caf\u00E9.txt");
            Assert.Equal(0x1A4u, Cafe.Mode);
            Assert.Equal("caf\u00E9 latin1\n",
                Encoding.Latin1.GetString(Reader.Read("caf\u00E9.txt")));

            var Cyr = Find(Reader, "\u041a\u0438\u0440\u0438\u043b\u043b\u0438\u0446\u0430.txt");
            Assert.Equal(0x1A4u, Cyr.Mode);
            Assert.Equal("unicode name\n",
                Encoding.UTF8.GetString(Reader.Read("\u041a\u0438\u0440\u0438\u043b\u043b\u0438\u0446\u0430.txt")));

            string LongName = "long-" + new string('x', 180) + ".txt";
            Assert.Equal("long filename\n", Encoding.ASCII.GetString(Reader.Read(LongName)));
            Assert.Equal("periods\n", Encoding.ASCII.GetString(
                Reader.Read("Long.Name.With.Many.Periods.DAT")));
            Assert.Equal(Pattern(200000), Reader.Read("BIG.BIN"));
            Assert.Empty(Reader.Read("EMPTY.DAT"));
            Assert.Equal("type-less file", Encoding.ASCII.GetString(Reader.Read("NOEXT")));
            Assert.Equal("sub/nested.txt", Reader.ReadLink("LINK.TXT"));
            Assert.Null(Reader.ReadLink("Readme.txt"));
            Assert.Null(Reader.ReadDevice("Readme.txt"));

            var Hard1 = Find(Reader, "HARD1.TXT");
            var Hard2 = Find(Reader, "HARD2.TXT");
            Assert.Equal(Hard1.InodeId, Hard2.InodeId);
            Assert.Equal(2u, Hard1.LinkCount);
            Assert.Equal(2u, Hard2.LinkCount);
            Assert.Equal("hardlink target\n", Encoding.ASCII.GetString(Reader.Read("HARD1.TXT")));
            Assert.Equal("hardlink target\n", Encoding.ASCII.GetString(Reader.Read("HARD2.TXT")));

            Assert.Equal("nested ODS5\n", Encoding.ASCII.GetString(Reader.Read("Sub.Dir.Name/Nested.txt")));
            Assert.Equal(Pattern(1000), Reader.Read("Sub.Dir.Name/Sub2/Deep.bin"));
            Assert.Empty(Reader.ReadDir("EMPTYDIR"));
            Assert.Equal(60, Reader.ReadDir("Many").Length);
            for (int I = 0; I < 60; I += 11)
            {
                string Name = "Many/Entry-" + I.ToString("D3") + "-LongMixedName-" + new string('y', 40);
                Assert.Equal(new byte[] { (byte)I }, Reader.Read(Name));
            }
            string LeafPath = string.Join("/", Enumerable.Range(1, 12).Select(I => "Level" + I.ToString("D2"))) + "/Leaf.txt";
            Assert.Equal("deep leaf\n", Encoding.ASCII.GetString(Reader.Read(LeafPath)));
            Assert.Equal("ods5:" + Find(Reader, "Sub.Dir.Name").InodeId,
                Reader.GetDirectoryIdentity("/Sub.Dir.Name"));
            Assert.Null(Reader.GetDirectoryIdentity("/Readme.txt"));
            Assert.Empty(Reader.ReadDir("/missing"));
            Assert.Null(Reader.Read("/Sub.Dir.Name"));
            Assert.Null(Reader.Read("/missing"));
            Assert.Null(Reader.ReadLink("/missing"));

            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Data).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(Pattern(200000),
                ((FsFile)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "BIG.BIN")).Content);
            Assert.Equal("sub/nested.txt",
                ((FsLink)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "LINK.TXT")).Target);
            var ImpHard1 = Imported.Fs.Root.Items.Single(I => I.ShortFilename == "HARD1.TXT");
            var ImpHard2 = Imported.Fs.Root.Items.Single(I => I.ShortFilename == "HARD2.TXT");
            Assert.NotNull(ImpHard1.HardlinkId);
            Assert.Equal(ImpHard1.HardlinkId, ImpHard2.HardlinkId);
        }

        private static LinuxFilesystem WriterTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.SetFilesystemOption("ods5", "name", "ODS5TEST");
            Fs.SetFilesystemOption("ods5", "maxfiles", "128");
            Fs.FsSize = 1024 * 1024;
            Fs.Fs.Root.User = 100;
            Fs.Fs.Root.Group = 200;
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Created = FixedTime;
            Fs.Fs.Root.Modified = FixedTime.AddSeconds(10);

            Fs.Fs.Root.Items.Add(new FsFile("Readme.txt", 100, 200, 0x1A4,
                Encoding.ASCII.GetBytes("OpenVMS ODS-5 roundtrip\r\n"))
            {
                Created = FixedTime.AddSeconds(1), Modified = FixedTime.AddSeconds(2)
            });
            Fs.Fs.Root.Items.Add(new FsFile("caf\u00E9.txt", 100, 200, 0x1A4,
                Encoding.Latin1.GetBytes("caf\u00E9 latin1\n"))
            {
                Created = FixedTime.AddSeconds(3), Modified = FixedTime.AddSeconds(4)
            });
            Fs.Fs.Root.Items.Add(new FsFile("\u041a\u0438\u0440\u0438\u043b\u043b\u0438\u0446\u0430.txt",
                0, 0, 0x1A4, Encoding.ASCII.GetBytes("unicode name\n"))
            {
                Created = FixedTime.AddSeconds(5), Modified = FixedTime.AddSeconds(6)
            });
            string LongName = "long-" + new string('z', 180) + ".TXT";
            Fs.Fs.Root.Items.Add(new FsFile(LongName, 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("long mixed name\n")));
            Fs.Fs.Root.Items.Add(new FsFile("Long.Name.With.Periods.DAT", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("periods\n")));
            Fs.Fs.Root.Items.Add(new FsFile("BIG.BIN", 500, 600, 0x1A0, Pattern(150000))
            {
                Created = FixedTime.AddMinutes(1), Modified = FixedTime.AddMinutes(2)
            });
            Fs.Fs.Root.Items.Add(new FsFile("EMPTY.DAT", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FsFile("NOEXT", 10, 20, 0x124, Encoding.ASCII.GetBytes("no type")));
            Fs.Fs.Root.Items.Add(new FsLink("Link.txt", 10, 20, 0x1FF, "dossier/caf\u00E9.txt")
            {
                Created = FixedTime.AddSeconds(7), Modified = FixedTime.AddSeconds(8)
            });
            Fs.Fs.Root.Items.Add(new FsFile("Hard1.txt", 3, 4, 0x1A4,
                Encoding.ASCII.GetBytes("hardlinked\n")) { HardlinkId = 42 });
            Fs.Fs.Root.Items.Add(new FsFile("Hard2.txt", 3, 4, 0x1A4,
                Encoding.ASCII.GetBytes("ignored\n")) { HardlinkId = 42 });

            var Sub = new FsDir("Sub.Dir.Name", 7, 8, 0x1ED)
            {
                Created = FixedTime.AddSeconds(20), Modified = FixedTime.AddSeconds(21)
            };
            Sub.Items.Add(new FsFile("Sub.Dir.Name/Nested.txt", 7, 8, 0x1A4,
                Encoding.ASCII.GetBytes("nested file\n")));
            var Sub2 = new FsDir("Sub.Dir.Name/Sub2", 9, 10, 0x1E8);
            Sub2.Items.Add(new FsFile("Sub.Dir.Name/Sub2/Deep.DAT", 9, 10, 0x1A0,
                new byte[] { 1, 2, 3, 4, 5 }));
            Sub.Items.Add(Sub2);
            Fs.Fs.Root.Items.Add(Sub);
            Fs.Fs.Root.Items.Add(new FsDir("EMPTYDIR", 0, 0, 0x1ED));
            var Many = new FsDir("Many", 0, 0, 0x1ED);
            for (int I = 0; I < 20; I++)
                Many.Items.Add(new FsFile("Entry-" + I.ToString("D3") + "-" + new string('m', 30),
                    0, 0, 0x1A4, new byte[] { (byte)I }));
            Fs.Fs.Root.Items.Add(Many);
            FsDir Deep = Fs.Fs.Root;
            for (int I = 1; I <= 10; I++)
            {
                var D = new FsDir("Level" + I.ToString("D2"), 0, 0, 0x1ED);
                Deep.Items.Add(D);
                Deep = D;
            }
            Deep.Items.Add(new FsFile("Leaf.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("deep leaf\n")));
            return Fs;
        }

        [Fact]
        public void Writer_RoundTripsOds5Tree_WithFi5NamesSymlinksHardlinksAndDeepDirs()
        {
            var Fs = WriterTree();
            var Plugin = new Ods5FilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.Equal(1024 * 1024, Image.Length);
            Assert.True(Ods5Reader.IsOds5(Image));
            Assert.False(Ods2Reader.IsOds2(Image));
            // ODS-5 home block structure level and backup home.
            Assert.Equal(0x0501, Ods2Format.ReadU16(Image, 512 + 12));
            Assert.Equal(0x0501, Ods2Format.ReadU16(Image, 2 * 512 + 12));
            Assert.NotEqual(0, Ods2Format.ReadU16(Image, 512 + 42) & 0x40);

            var R = new Ods5Reader(Image, "written.ods5");
            Assert.True(R.IsComplete);
            Assert.Equal("ODS5TEST", R.VolumeName);
            Assert.Equal(0x0501, R.StructureLevel);
            Assert.True(R.HardlinksEnabled);
            Assert.Equal(128u, R.MaxFiles);
            Assert.True(R.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(100u, U);
            Assert.Equal(200u, G);
            Assert.Equal(0x1EDu, M);
            Assert.Equal("ods5:4", R.GetDirectoryIdentity("/"));
            Assert.Equal(15, R.ReadDir("/").Length);

            Assert.Equal("OpenVMS ODS-5 roundtrip\r\n",
                Encoding.ASCII.GetString(R.Read("Readme.txt")));
            Assert.Equal("caf\u00E9 latin1\n",
                Encoding.Latin1.GetString(R.Read("caf\u00E9.txt")));
            Assert.Equal("unicode name\n",
                Encoding.UTF8.GetString(R.Read("\u041a\u0438\u0440\u0438\u043b\u043b\u0438\u0446\u0430.txt")));
            string LongName = "long-" + new string('z', 180) + ".TXT";
            Assert.Equal("long mixed name\n", Encoding.ASCII.GetString(R.Read(LongName)));
            Assert.Equal("periods\n", Encoding.ASCII.GetString(R.Read("Long.Name.With.Periods.DAT")));
            Assert.Equal(Pattern(150000), R.Read("BIG.BIN"));
            Assert.Empty(R.Read("EMPTY.DAT"));
            Assert.Equal("no type", Encoding.ASCII.GetString(R.Read("NOEXT")));
            Assert.Equal("dossier/caf\u00E9.txt", R.ReadLink("Link.txt"));
            var H1 = Find(R, "Hard1.txt");
            var H2 = Find(R, "Hard2.txt");
            Assert.Equal(H1.InodeId, H2.InodeId);
            Assert.Equal(2u, H1.LinkCount);
            Assert.Equal("hardlinked\n", Encoding.ASCII.GetString(R.Read("Hard1.txt")));
            Assert.Equal("hardlinked\n", Encoding.ASCII.GetString(R.Read("Hard2.txt")));
            Assert.Equal("nested file\n", Encoding.ASCII.GetString(R.Read("Sub.Dir.Name/Nested.txt")));
            Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, R.Read("Sub.Dir.Name/Sub2/Deep.DAT"));
            Assert.Equal(20, R.ReadDir("Many").Length);
            for (int I = 0; I < 20; I += 4)
            {
                string Name = "Many/Entry-" + I.ToString("D3") + "-" + new string('m', 30);
                Assert.Equal(new byte[] { (byte)I }, R.Read(Name));
            }
            string Leaf = string.Join("/", Enumerable.Range(1, 10).Select(I => "Level" + I.ToString("D2"))) + "/Leaf.txt";
            Assert.Equal("deep leaf\n", Encoding.ASCII.GetString(R.Read(Leaf)));

            // Inspect a level-5 FI5 header for the UCS-2 named file.
            uint CyrIno = (uint)Find(R, "\u041a\u0438\u0440\u0438\u043b\u043b\u0438\u0446\u0430.txt").InodeId.Value;
            int HeaderLbn = 5 + checked((int)CyrIno - 1); // 1 index bitmap block: HeaderStart = 5
            byte[] HeaderBlock = new byte[512];
            Array.Copy(Image, HeaderLbn * 512, HeaderBlock, 0, 512);
            Assert.True(Ods5FileHeader.TryParse(HeaderBlock, out Ods5FileHeader Header));
            Assert.Equal((ushort)0x0501, Header.StructureLevel);
            Assert.Equal(Ods5Format.Fi5Ucs2, Header.IdentControl);
            Assert.EndsWith(";1", Header.IdentFileName);
            Assert.Equal(202, Header.MpOffset);
            Assert.Equal(206, Header.AcOffset);
            Assert.Equal(4, Header.MapInUse);
            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal("dossier/caf\u00E9.txt",
                ((FsLink)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "Link.txt")).Target);
            var ImpH1 = Imported.Fs.Root.Items.Single(I => I.ShortFilename == "Hard1.txt");
            var ImpH2 = Imported.Fs.Root.Items.Single(I => I.ShortFilename == "Hard2.txt");
            Assert.NotNull(ImpH1.HardlinkId);
            Assert.Equal(ImpH1.HardlinkId, ImpH2.HardlinkId);
        }

        [Fact]
        public void Writer_UsesAutoSizeAndDefaultLabel()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FsFile("Hello.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("hello")));
            var Writer = new Ods5Writer();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.Equal(0, Image.Length % 512);
            Assert.True(Image.Length >= 64 * 512);
            Assert.True(Ods5Reader.IsOds5(Image));
            var R = new Ods5Reader(Image);
            Assert.True(R.IsComplete);
            Assert.Equal("NYAODS5", R.VolumeName);
            Assert.Equal(64u, R.MaxFiles);
            Assert.Equal("hello", Encoding.ASCII.GetString(R.Read("Hello.txt")));
            Assert.Single(R.ReadDir("/"));

            var Explicit = new LinuxFilesystem();
            Explicit.SetFilesystemOption("ods5", "blocks", "2048");
            Explicit.SetFilesystemOption("ods5", "maxfiles", "128");
            Explicit.SetFilesystemOption("ods5", "name", "MYODS5");
            Explicit.Fs.Root.Items.Add(new FsFile("A$B_C-D.TXT", 1, 2, 0x1A4, new byte[] { 65 }));
            Explicit.Fs.Root.Items.Add(new FsFile("Mixed.Case.txt", 1, 2, 0x1A4, new byte[] { 66 }));
            var W2 = new Ods5Writer();
            Assert.True(W2.CheckFilesystem(Explicit));
            W2.WriteFs(Explicit);
            Assert.Equal(2048 * 512, W2.RawStream.Length);
            var R2 = new Ods5Reader(W2.RawStream);
            Assert.Equal("MYODS5", R2.VolumeName);
            Assert.Equal(2048L, R2.TotalBlocksValue);
            Assert.Equal(128u, R2.MaxFiles);
            Assert.Equal(new byte[] { 65 }, R2.Read("A$B_C-D.TXT"));
            Assert.Equal(new byte[] { 66 }, R2.Read("Mixed.Case.txt"));
        }

        [Fact]
        public void Writer_RejectsInvalidNamesTypesTargetsXattrsAndOptions()
        {
            var Plugin = new Ods5FilesystemPlugin();
            Func<LinuxFilesystem, bool> Check = Fs => Plugin.CheckFilesystem(Fs);
            LinuxFilesystem Make() { var F = new LinuxFilesystem(); F.FsSize = 512 * 1024; F.Fs.Root.Mode = 0x1ED; return F; }

            var DupCase = Make();
            DupCase.Fs.Root.Items.Add(new FsFile("Readme.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            DupCase.Fs.Root.Items.Add(new FsFile("README.TXT", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Check(DupCase));

            foreach (string Bad in new[] { "bad:name", "bad*name", "bad?name", "bad|name", "bad\0name", "bad\u0001name" })
            {
                var F = Make();
                F.Fs.Root.Items.Add(new FsFile(Bad, 0, 0, 0x1A4, Array.Empty<byte>()));
                Assert.False(Check(F));
            }
            var TooLong = Make();
            TooLong.Fs.Root.Items.Add(new FsFile(new string('a', 237), 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Check(TooLong));
            var TooLongUcs = Make();
            TooLongUcs.Fs.Root.Items.Add(new FsFile(new string('\u0416', 119), 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Check(TooLongUcs));

            var EmptyLink = Make();
            EmptyLink.Fs.Root.Items.Add(new FsLink("LINK.TXT", 0, 0, 0x1FF, ""));
            Assert.False(Check(EmptyLink));
            var BadLink = Make();
            BadLink.Fs.Root.Items.Add(new FsLink("LINK.TXT", 0, 0, 0x1FF, "target-\u20AC"));
            Assert.False(Check(BadLink));
            var BigLink = Make();
            BigLink.Fs.Root.Items.Add(new FsLink("LINK.TXT", 0, 0, 0x1FF, new string('x', 512 * 1024 + 1)));
            Assert.False(Check(BigLink));
            var Fifo = Make();
            Fifo.Fs.Root.Items.Add(new FsFifo("PIPE", 0, 0, 0x1A4));
            Assert.False(Check(Fifo));
            var Char = Make();
            Char.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Char("DEV", 0, 0, 0x1A4) { Major = 1, Minor = 3 });
            Assert.False(Check(Char));
            var Xattr = Make();
            var XF = new FsFile("X.TXT", 0, 0, 0x1A4, Array.Empty<byte>());
            XF.Xattrs["user.test"] = new byte[] { 1 };
            Xattr.Fs.Root.Items.Add(XF);
            Assert.False(Check(Xattr));
            var Reserved = Make();
            Reserved.Fs.Root.Items.Add(new FsFile("indexf.sys", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Check(Reserved));

            var BadLabel = Make();
            BadLabel.SetFilesystemOption("ods5", "name", new string('A', 13));
            Assert.False(Check(BadLabel));
            var BadLabel2 = Make();
            BadLabel2.SetFilesystemOption("ods5", "name", "BAD\u00E9");
            Assert.False(Check(BadLabel2));
            var BadSize = Make();
            BadSize.FsSize = 1001;
            Assert.False(Check(BadSize));
            var Small = Make();
            Small.FsSize = 4096;
            Assert.False(Check(Small));
            var BadBlocks = Make();
            BadBlocks.SetFilesystemOption("ods5", "blocks", "2048");
            Assert.False(Check(BadBlocks));
            var BadMax = Make();
            BadMax.SetFilesystemOption("ods5", "maxfiles", "2");
            BadMax.Fs.Root.Items.Add(new FsFile("A.TXT", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Check(BadMax));

            var Deep = Make();
            FsDir Cur = Deep.Fs.Root;
            for (int I = 0; I < 70; I++)
            {
                var D = new FsDir("D" + I, 0, 0, 0x1ED);
                Cur.Items.Add(D);
                Cur = D;
            }
            Assert.False(Check(Deep));
        }

        [Fact]
        public void Reader_HandlesSecondaryHomeAndDamagedVolumes()
        {
            byte[] Good = GzFixture("ods5-sample.img.gz");
            Assert.Throws<InvalidOperationException>(() => new Ods5Reader(Array.Empty<byte>()));
            Assert.Throws<InvalidOperationException>(() => new Ods5Reader(new byte[8192]));
            Assert.False(Ods5Reader.IsOds5(new byte[4096]));
            Assert.False(Ods5Reader.IsOds5(new byte[1024 * 512 + 1]));

            // Corrupt primary home block: backup home at LBN 2 opens the volume.
            byte[] PrimaryBad = (byte[])Good.Clone();
            PrimaryBad[1 * 512 + 510] ^= 0xFF;
            Assert.True(Ods5Reader.IsOds5(PrimaryBad));
            var P = new Ods5Reader(PrimaryBad);
            Assert.Equal("ODS5FIX", P.VolumeName);
            Assert.Equal("nested ODS5\n", Encoding.ASCII.GetString(P.Read("Sub.Dir.Name/Nested.txt")));

            // Corrupt both home copies: no ODS-5 volume.
            byte[] NoHome = (byte[])Good.Clone();
            NoHome[1 * 512 + 510] ^= 0xFF;
            NoHome[2 * 512 + 510] ^= 0xFF;
            Assert.False(Ods5Reader.IsOds5(NoHome));
            Assert.Throws<InvalidOperationException>(() => new Ods5Reader(NoHome));

            // Corrupt index file header at LBN 5 (header start for ibmapsize 1).
            byte[] BadIndex = (byte[])Good.Clone();
            BadIndex[5 * 512 + 510] ^= 0xFF;
            Assert.Throws<InvalidOperationException>(() => new Ods5Reader(BadIndex));

            // Corrupt root directory data block (LBN 135 in the fixture layout).
            byte[] BadDir = (byte[])Good.Clone();
            for (int I = 0; I < 2 * 512; I++) BadDir[135 * 512 + I] = 0;
            var Dr = new Ods5Reader(BadDir);
            Assert.False(Dr.IsComplete);
            Assert.Empty(Dr.ReadDir("/"));
        }

        [Fact]
        public void Pipeline_InspectsAndLoadsOds5()
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new Ods5FilesystemPlugin());
            byte[] Data = GzFixture("ods5-sample.img.gz");
            var Root = new ImageInspector(Proc.Plugins).Inspect("ods5.img", Data, "ods5.img");
            Assert.Equal("ods5", Root.Format);
            var Blob = new BaseImageBlob();
            Assert.True(new ImagePipeline(Proc.Plugins, Blob).Load(Data, "ods5.img"));
            var Fs = Blob.GetFilesystem();
            Assert.NotNull(Fs);
            Assert.Equal("ods5", Fs.FilesystemFormat);
            Assert.Equal("OpenVMS ODS-5 sample volume\r\n",
                Encoding.ASCII.GetString(((FsFile)Fs.GetElement("Readme.txt")).Content));
            Assert.Equal("sub/nested.txt", ((FsLink)Fs.GetElement("LINK.TXT")).Target);
        }
    }
}








