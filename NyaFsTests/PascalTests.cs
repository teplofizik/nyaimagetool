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
    public class PascalTests
    {
        private static byte[] ReadFixture()
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory,
                "Fixtures", "pascal", "pascal-sample.dsk.gz");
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

        private static readonly int[] ProDosToDos =
        {
            0, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 15
        };

        // Converts a DOS 3.3 sector-ordered 140K image into ProDOS block order.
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
        public void Pascal_ReadsRealFixture()
        {
            var Data = ReadFixture();
            if (Data == null)
                return;

            Assert.True(PascalReader.IsPascal(Data, "pascal-sample.dsk"));
            Assert.True(PascalReader.IsPascal(Data, "pascal-sample.dsk", out bool ProDosOrder));
            Assert.False(ProDosOrder);

            var Reader = new PascalReader(Data, "pascal-sample.dsk");
            Assert.Equal("PSCAL08", Reader.VolumeName);
            Assert.Equal(280, Reader.TotalBlocks);
            Assert.Equal(23, Reader.DeclaredFileCount);
            Assert.Equal(23, Reader.FileCount);
            Assert.True(Reader.IsComplete);
            Assert.Equal(0, Reader.SkippedEntries);
            Assert.False(Reader.ProDosOrder);
            Assert.Equal("dos33", Reader.SectorOrder);
            Assert.Equal(new DateTime(1979, 7, 26), Reader.VolumeModified);
            Assert.Equal(Data.Length, Reader.VolumeBytes);

            Assert.True(Reader.TryGetRootFsItem(out uint User, out uint Group, out uint Mode));
            Assert.Equal(0u, User);
            Assert.Equal(0u, Group);
            Assert.Equal(0x1EDu, Mode);

            var Root = Reader.ReadDir("/");
            Assert.Equal(23, Root.Length);
            Assert.All(Root, E => Assert.Equal(FilesystemItemType.File, E.NodeType));
            Assert.All(Root, E => Assert.Equal(0x1A4u, E.Mode));
            Assert.Contains(Root, E => E.ShortName == "CLOCK.ALL.TEXT");
            Assert.Contains(Root, E => E.ShortName == "LCART1.1.TEXT");
            Assert.Contains(Root, E => E.ShortName == "ACLOCK.CODE");

            var Clock = Root.Single(E => E.ShortName == "CLOCK.ALL.TEXT");
            Assert.Equal(20176u, Clock.Size);
            Assert.Equal(new DateTime(1980, 7, 26), Clock.Modified);
            Assert.Equal(3, Reader.GetFileType("/CLOCK.ALL.TEXT"));
            Assert.Equal(6, Reader.GetFileStartBlock("/CLOCK.ALL.TEXT"));
            Assert.Equal(46, Reader.GetFileEndBlock("/CLOCK.ALL.TEXT"));
            Assert.Equal(208, Reader.GetFileLastByte("/CLOCK.ALL.TEXT"));
            var ClockData = Reader.Read("/CLOCK.ALL.TEXT");
            Assert.Equal(20176, ClockData.Length);
            Assert.Equal("e2257110db359a917906891933465e795532868b6ec9accc2f7244069bd57ae3",
                Sha256Hex(ClockData));

            var Partial = Root.Single(E => E.ShortName == "LCART1.1.TEXT");
            Assert.Equal(3866u, Partial.Size);
            Assert.Equal(new DateTime(1981, 2, 2), Partial.Modified);
            Assert.Equal(3, Reader.GetFileType("LCART1.1.TEXT"));
            Assert.Equal(282, Reader.GetFileLastByte("LCART1.1.TEXT"));
            Assert.Equal("7c6445f9a5478fe430481c997ea2afad82026959201ab6514e21c90b1339b07d",
                Sha256Hex(Reader.Read("/LCART1.1.TEXT")));

            Assert.Equal(2, Reader.GetFileType("/ACLOCK.CODE"));
            Assert.Equal(2560, Reader.Read("/ACLOCK.CODE").Length);
            Assert.Equal("64eda2889868ee6a341cf2bc99d3cc91403a5a85ac2c2bc8e2b265c9c79b1f00",
                Sha256Hex(Reader.Read("/ACLOCK.CODE")));

            Assert.Null(Reader.Read("/MISSING.TEXT"));
            Assert.Null(Reader.Read("/CLOCK.TEXT/SUB"));
            Assert.Empty(Reader.ReadDir("/SUB"));
            Assert.Null(Reader.ReadLink("/CLOCK.TEXT"));
            Assert.Null(Reader.ReadDevice("/CLOCK.TEXT"));
            Assert.Equal(-1, Reader.GetFileType("/MISSING.TEXT"));
        }

        [Fact]
        public void Pascal_ReadsProDosOrderClone()
        {
            var Data = ReadFixture();
            if (Data == null)
                return;

            var ProDos = ToProDosOrder(Data);
            Assert.True(PascalReader.IsPascal(ProDos));
            Assert.True(PascalReader.IsPascal(ProDos, "clone.po", out bool Order));
            Assert.True(Order);

            // Wrong extension still parses because only DOS order scores as valid.
            Assert.True(PascalReader.IsPascal(Data, "wrong.po", out bool WrongExtOrder));
            Assert.False(WrongExtOrder);

            var Reader = new PascalReader(ProDos, "clone.po");
            Assert.True(Reader.ProDosOrder);
            Assert.Equal("prodos", Reader.SectorOrder);
            Assert.Equal("PSCAL08", Reader.VolumeName);
            Assert.Equal(23, Reader.FileCount);
            Assert.True(Reader.IsComplete);
            Assert.Equal(20176, Reader.Read("/CLOCK.ALL.TEXT").Length);
            Assert.Equal("e2257110db359a917906891933465e795532868b6ec9accc2f7244069bd57ae3",
                Sha256Hex(Reader.Read("/CLOCK.ALL.TEXT")));
            Assert.Equal("7c6445f9a5478fe430481c997ea2afad82026959201ab6514e21c90b1339b07d",
                Sha256Hex(Reader.Read("/LCART1.1.TEXT")));
            Assert.Equal(2, Reader.GetFileType("/COPYONE.CODE"));
        }

        [Fact]
        public void Pascal_PluginDetectsAndImports()
        {
            var Data = ReadFixture();
            if (Data == null)
                return;

            var Plugin = new PascalFilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new NyaFs.ImageFormat.ImageData(Data, "pascal-sample.dsk")));
            Assert.False(Plugin.DetectFilesystem(new NyaFs.ImageFormat.ImageData(new byte[143360], "blank.dsk")));

            var Reader = Plugin.GetFilesystemReader(new NyaFs.ImageFormat.ImageData(Data, "pascal-sample.dsk"));
            var Fs = new LinuxFilesystem();
            Reader.ReadToFs(Fs);

            Assert.Equal(23, Fs.Fs.Root.Items.Count);
            var Text = Fs.Fs.Root.Items.Single(I => I.ShortFilename == "CLOCK.ALL.TEXT") as FsFile;
            Assert.NotNull(Text);
            Assert.Equal(20176, Text.Content.Length);
            Assert.Equal(0x1A4u, Text.Mode);
            Assert.Equal(new DateTime(1980, 7, 26), Text.Modified);
            var Code = Fs.Fs.Root.Items.Single(I => I.ShortFilename == "ACLOCK.CODE") as FsFile;
            Assert.NotNull(Code);
            Assert.Equal(2560, Code.Content.Length);
            Assert.Equal(0x1A4u, Code.Mode);
        }

        [Fact]
        public void Pascal_DetectsCorruptImagesAsInvalid()
        {
            Assert.False(PascalReader.IsPascal(null));
            Assert.False(PascalReader.IsPascal(Array.Empty<byte>()));
            Assert.False(PascalReader.IsPascal(new byte[143360], "blank.dsk"));
            Assert.False(PascalReader.IsPascal(new byte[512], "short.dsk"));

            var Data = ReadFixture();
            if (Data == null)
                return;

            var Short = new byte[6 * 512];
            Array.Copy(Data, Short, Short.Length);
            // The first six blocks in DOS order do not include all directory data
            // in sequential bytes, so a truncated buffer cannot hold blocks 2..5.
            Assert.False(PascalReader.IsPascal(Short, "short.dsk"));

            var Trailing = new byte[Data.Length + 3];
            Array.Copy(Data, Trailing, Data.Length);
            Assert.False(PascalReader.IsPascal(Trailing, "odd.dsk"));
        }

        [Fact]
        public void Pascal_WriterRoundTripTypesAndDates()
        {
            var TextContent = Encoding.ASCII.GetBytes("HELLO APPLE PASCAL\n");
            var CodeContent = Pattern(700);
            var FullContent = Pattern(1024, 13);
            var DataContent = Pattern(20, 5);

            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("hello.text", 0, 0, 0x1A4, TextContent)
            {
                Modified = new DateTime(1985, 9, 3)
            });
            Fs.Fs.Root.Items.Add(new FsFile("PROG.CODE", 0, 0, 0x1A4, CodeContent)
            {
                Modified = new DateTime(1986, 1, 2)
            });
            Fs.Fs.Root.Items.Add(new FsFile("FULL.BIN", 0, 0, 0x1A4, FullContent)
            {
                Modified = new DateTime(1999, 12, 31)
            });
            Fs.Fs.Root.Items.Add(new FsFile("DATA.BIN", 0, 0, 0x124, DataContent)
            {
                Modified = DateTime.MinValue
            });

            var Writer = new PascalWriter(280 * 512, "work1", false, "auto");
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;
            Assert.Equal(143360, Image.Length);

            Assert.True(PascalReader.IsPascal(Image, "fresh.dsk"));
            var Reader = new PascalReader(Image, "fresh.dsk");
            Assert.False(Reader.ProDosOrder);
            Assert.Equal("WORK1", Reader.VolumeName);
            Assert.Equal(280, Reader.TotalBlocks);
            Assert.Equal(4, Reader.FileCount);
            Assert.True(Reader.IsComplete);

            // All files are uppercased and types are inferred from extensions.
            Assert.Equal(3, Reader.GetFileType("/HELLO.TEXT"));
            Assert.Equal(2, Reader.GetFileType("/PROG.CODE"));
            Assert.Equal(5, Reader.GetFileType("/FULL.BIN"));
            Assert.Equal(5, Reader.GetFileType("/DATA.BIN"));

            // Contiguous allocation from block 6: 1 + 2 + 2 + 1 blocks.
            Assert.Equal(6, Reader.GetFileStartBlock("/HELLO.TEXT"));
            Assert.Equal(7, Reader.GetFileEndBlock("/HELLO.TEXT"));
            Assert.Equal(7, Reader.GetFileStartBlock("/PROG.CODE"));
            Assert.Equal(9, Reader.GetFileEndBlock("/PROG.CODE"));
            Assert.Equal(9, Reader.GetFileStartBlock("/FULL.BIN"));
            Assert.Equal(11, Reader.GetFileEndBlock("/FULL.BIN"));
            Assert.Equal(11, Reader.GetFileStartBlock("/DATA.BIN"));
            Assert.Equal(12, Reader.GetFileEndBlock("/DATA.BIN"));

            Assert.Equal(TextContent.Length, Reader.GetFileLastByte("/HELLO.TEXT"));
            Assert.Equal(700 % 512, Reader.GetFileLastByte("/PROG.CODE"));
            Assert.Equal(512, Reader.GetFileLastByte("/FULL.BIN"));
            Assert.Equal(20, Reader.GetFileLastByte("/DATA.BIN"));

            Assert.Equal(TextContent, Reader.Read("/HELLO.TEXT"));
            Assert.Equal(CodeContent, Reader.Read("/PROG.CODE"));
            Assert.Equal(FullContent, Reader.Read("/FULL.BIN"));
            Assert.Equal(DataContent, Reader.Read("/DATA.BIN"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(new DateTime(1985, 9, 3),
                Root.Single(E => E.ShortName == "HELLO.TEXT").Modified);
            Assert.Equal(new DateTime(1986, 1, 2),
                Root.Single(E => E.ShortName == "PROG.CODE").Modified);
            Assert.Equal(new DateTime(1999, 12, 31),
                Root.Single(E => E.ShortName == "FULL.BIN").Modified);
            Assert.Equal(DateTime.MinValue,
                Root.Single(E => E.ShortName == "DATA.BIN").Modified);
            Assert.Equal(new DateTime(1999, 12, 31), Reader.VolumeModified);
        }

        [Fact]
        public void Pascal_WriterProDosOrderAndPluginOptions()
        {
            var Plugin = new PascalFilesystemPlugin();
            var OptionsFs = new LinuxFilesystem();
            Assert.False(Plugin.TryApplyOption(OptionsFs, "volume", new string('V', 8), out _));
            Assert.False(Plugin.TryApplyOption(OptionsFs, "volume", "BAD/NAME", out _));
            Assert.True(Plugin.TryApplyOption(OptionsFs, "pascal.volume", "kernel", out var Error));
            Assert.Null(Error);
            Assert.True(Plugin.TryApplyOption(OptionsFs, "blocks", "128", out _));
            Assert.False(Plugin.TryApplyOption(OptionsFs, "blocks", "5", out _));
            Assert.False(Plugin.TryApplyOption(OptionsFs, "blocks", "65536", out _));
            Assert.True(Plugin.TryApplyOption(OptionsFs, "order", "prodos", out _));
            Assert.False(Plugin.TryApplyOption(OptionsFs, "order", "unknown", out _));
            Assert.True(Plugin.TryApplyOption(OptionsFs, "type", "text", out _));
            Assert.False(Plugin.TryApplyOption(OptionsFs, "type", "exe", out _));

            var Content = Encoding.ASCII.GetBytes("ProDOS ordered Pascal volume\n");
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("notes.txt", 0, 0, 0x1A4, Content)
            {
                Modified = new DateTime(2024, 5, 6)
            });
            Fs.Fs.Root.Items.Add(new FsFile("second", 0, 0, 0x1A4, Pattern(1300))
            {
                Modified = new DateTime(2024, 5, 7)
            });
            Fs.FsSize = 64 * 1024;
            Assert.True(Plugin.TryApplyOption(Fs, "volume", "kernel", out _));
            Assert.True(Plugin.TryApplyOption(Fs, "order", "prodos", out _));
            Assert.True(Plugin.TryApplyOption(Fs, "type", "text", out _));
            Assert.True(Plugin.CheckFilesystem(Fs));

            var Writer = Plugin.GetFilesystemWriter(Fs);
            Assert.IsType<PascalWriter>(Writer);
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;
            Assert.Equal(65536, Image.Length);

            // ProDOS block order: directory starts directly at offset 1024.
            Assert.Equal(0, Image[1024]);
            Assert.Equal(0, Image[1025]);
            Assert.Equal(6, Image[1026]);
            Assert.Equal(0, Image[1027]);
            Assert.Equal(0, Image[1028]);
            Assert.Equal(0, Image[1029]);
            Assert.Equal(6, Image[1030]);
            Assert.Equal("KERNEL", Encoding.ASCII.GetString(Image, 1031, 6));
            Assert.Equal(128, Image[1024 + 14] | (Image[1024 + 15] << 8));
            Assert.Equal(2, Image[1024 + 16] | (Image[1024 + 17] << 8));
            // Explicit type=text applies to both files even without .TEXT suffix.
            Assert.Equal(3, Image[1024 + 26 + 4]);
            Assert.Equal(3, Image[1024 + 52 + 4]);

            var Reader = new PascalReader(Image, "out.po");
            Assert.True(Reader.ProDosOrder);
            Assert.Equal("KERNEL", Reader.VolumeName);
            Assert.Equal(128, Reader.TotalBlocks);
            Assert.Equal(2, Reader.FileCount);
            Assert.True(Reader.IsComplete);
            Assert.Equal(3, Reader.GetFileType("/NOTES.TXT"));
            Assert.Equal(3, Reader.GetFileType("/SECOND"));
            Assert.Equal(Content, Reader.Read("/NOTES.TXT"));
            Assert.Equal(Pattern(1300), Reader.Read("/SECOND"));
            Assert.Equal(new DateTime(2024, 5, 7), Reader.VolumeModified);
        }

        [Fact]
        public void Pascal_WriterRebuildsRealFixture()
        {
            var Data = ReadFixture();
            if (Data == null)
                return;

            var Source = new PascalReader(Data, "pascal-sample.dsk");
            var Fs = new LinuxFilesystem();
            foreach (var Entry in Source.ReadDir("/"))
            {
                Fs.Fs.Root.Items.Add(new FsFile(Entry.ShortName, 0, 0, Entry.Mode,
                    Source.Read("/" + Entry.ShortName))
                {
                    Modified = Entry.Modified
                });
            }
            Fs.FsSize = Data.Length;

            var Writer = new PascalWriter(Fs.FsSize, Source.VolumeName, false, "auto");
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var RebuiltData = Writer.RawStream;

            Assert.True(PascalReader.IsPascal(RebuiltData, "rebuilt.dsk"));
            var Rebuilt = new PascalReader(RebuiltData, "rebuilt.dsk");
            Assert.Equal("PSCAL08", Rebuilt.VolumeName);
            Assert.Equal(280, Rebuilt.TotalBlocks);
            Assert.Equal(23, Rebuilt.FileCount);
            Assert.True(Rebuilt.IsComplete);

            var Expected = Source.ReadDir("/");
            var Actual = Rebuilt.ReadDir("/");
            Assert.Equal(Expected.Length, Actual.Length);
            foreach (var Entry in Expected)
            {
                var Match = Actual.Single(E => E.ShortName == Entry.ShortName);
                Assert.Equal(Entry.Size, Match.Size);
                Assert.Equal(Entry.Mode, Match.Mode);
                Assert.Equal(Entry.Modified, Match.Modified);
                Assert.Equal(Source.GetFileType("/" + Entry.ShortName),
                    Rebuilt.GetFileType("/" + Entry.ShortName));
                Assert.Equal(Source.GetFileStartBlock("/" + Entry.ShortName),
                    Rebuilt.GetFileStartBlock("/" + Entry.ShortName));
                Assert.Equal(Source.Read("/" + Entry.ShortName),
                    Rebuilt.Read("/" + Entry.ShortName));
            }
        }

        [Fact]
        public void Pascal_WriterRejectsUnsupported()
        {
            var Valid = new PascalWriter(280 * 512, "PASCAL", false, "auto");
            Assert.False(new PascalWriter(5 * 512, "PASCAL").CheckFilesystem(new LinuxFilesystem()));
            Assert.False(new PascalWriter(280 * 512, "TOOLONGV", false, "auto").CheckFilesystem(new LinuxFilesystem()));
            Assert.False(new PascalWriter(280 * 512, "PASCAL", false, "exe").CheckFilesystem(new LinuxFilesystem()));

            var Empty = new LinuxFilesystem();
            Empty.Fs.Root.Items.Add(new FsFile("EMPTY.TEXT", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Valid.CheckFilesystem(Empty));

            var WithDir = new LinuxFilesystem();
            WithDir.Fs.Root.Items.Add(new FsDir("SUBDIR", 0, 0, 0x1ED));
            Assert.False(Valid.CheckFilesystem(WithDir));

            var WithLink = new LinuxFilesystem();
            WithLink.Fs.Root.Items.Add(new FsLink("LINK", 0, 0, 0x1FF, "HELLO.TEXT"));
            Assert.False(Valid.CheckFilesystem(WithLink));

            var WithDevice = new LinuxFilesystem();
            WithDevice.Fs.Root.Items.Add(new FsChar("DEV", 0, 0, 0x1A4) { Major = 1, Minor = 3 });
            Assert.False(Valid.CheckFilesystem(WithDevice));

            var LongName = new LinuxFilesystem();
            LongName.Fs.Root.Items.Add(new FsFile(new string('x', 16), 0, 0, 0x1A4, new byte[1]));
            Assert.False(Valid.CheckFilesystem(LongName));

            var BadChars = new LinuxFilesystem();
            BadChars.Fs.Root.Items.Add(new FsFile("bad\\name", 0, 0, 0x1A4, new byte[1]));
            Assert.False(Valid.CheckFilesystem(BadChars));

            var Duplicate = new LinuxFilesystem();
            Duplicate.Fs.Root.Items.Add(new FsFile("hello", 0, 0, 0x1A4, new byte[1]));
            Duplicate.Fs.Root.Items.Add(new FsFile("HELLO", 0, 0, 0x1A4, new byte[1]));
            Assert.False(Valid.CheckFilesystem(Duplicate));

            var Small = new LinuxFilesystem();
            Small.Fs.Root.Items.Add(new FsFile("BIG.BIN", 0, 0, 0x1A4, new byte[1500]));
            Assert.False(new PascalWriter(8 * 512, "PASCAL").CheckFilesystem(Small));
            var Fits = new LinuxFilesystem();
            Fits.Fs.Root.Items.Add(new FsFile("FITS.BIN", 0, 0, 0x1A4, new byte[1000]));
            Assert.True(new PascalWriter(8 * 512, "PASCAL").CheckFilesystem(Fits));

            var Full = new LinuxFilesystem();
            for (int I = 0; I < 77; I++)
                Full.Fs.Root.Items.Add(new FsFile("F" + I, 0, 0, 0x1A4, new byte[1]));
            Assert.True(Valid.CheckFilesystem(Full));
            Full.Fs.Root.Items.Add(new FsFile("F77", 0, 0, 0x1A4, new byte[1]));
            Assert.False(Valid.CheckFilesystem(Full));
            Assert.Throws<InvalidOperationException>(() => Valid.WriteFs(Full));
        }

        [Fact]
        public void Pascal_CorruptEntryMarksIncomplete()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("A.TEXT", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("alpha")));
            Fs.Fs.Root.Items.Add(new FsFile("B.TEXT", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("beta")));
            var Writer = new PascalWriter(280 * 512, "PASCAL", true, "auto");
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            // Entry 2 starts at directory offset 1024 + 2*26. Point its end past
            // the declared volume size; detection still succeeds via entry 1.
            int Entry2 = 1024 + 2 * 26;
            Image[Entry2 + 2] = 0xFF;
            Image[Entry2 + 3] = 0x7F;
            Assert.True(PascalReader.IsPascal(Image, "corrupt.po"));
            var Reader = new PascalReader(Image, "corrupt.po");
            Assert.False(Reader.IsComplete);
            Assert.Equal(1, Reader.SkippedEntries);
            Assert.Equal(1, Reader.FileCount);
            Assert.Equal("alpha", Encoding.ASCII.GetString(Reader.Read("/A.TEXT")));
            Assert.Null(Reader.Read("/B.TEXT"));
        }

        [Fact]
        public void Pascal_StoreViaPipeline()
        {
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "nyafs_pascal_pipeline.dsk");
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new PascalFilesystemPlugin());

                var Fs = new LinuxFilesystem();
                Fs.Fs.Root.Items.Add(new FsFile("HELLO.TEXT", 0, 0, 0x1A4,
                    Encoding.ASCII.GetBytes("hello pipeline\n")));
                Fs.Fs.Root.Items.Add(new FsFile("BIN.DATA", 0, 0, 0x1A4, Pattern(2000)));
                Proc.SetFs(Fs);

                Proc.Process(Parser.ParseScript("t", new[]
                {
                    "set ramfs pascal.volume PIPEVOL",
                    "set ramfs pascal.order prodos",
                    "set ramfs pascal.blocks 280",
                    "set ramfs pascal.type auto",
                    "store \"" + Path + "\" ramfs pascal"
                }));

                var Data = File.ReadAllBytes(Path);
                Assert.Equal(280 * 512, Data.Length);
                var Reader = new PascalReader(Data, "pipeline.po");
                Assert.True(Reader.ProDosOrder);
                Assert.Equal("PIPEVOL", Reader.VolumeName);
                Assert.Equal(2, Reader.FileCount);
                Assert.Equal(3, Reader.GetFileType("/HELLO.TEXT"));
                Assert.Equal(5, Reader.GetFileType("/BIN.DATA"));
                Assert.Equal("hello pipeline\n", Encoding.ASCII.GetString(Reader.Read("/HELLO.TEXT")));
                Assert.Equal(Pattern(2000), Reader.Read("/BIN.DATA"));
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
