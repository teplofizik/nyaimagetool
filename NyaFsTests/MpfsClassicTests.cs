using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFs.Processor.Scripting.Commands;
using NyaFsMcuFs;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class MpfsClassicTests
    {
        private static byte[] Fixture(string Name)
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "mpfs-classic", Name);
            Assert.True(System.IO.File.Exists(Path), "Missing fixture " + Path);
            return System.IO.File.ReadAllBytes(Path);
        }

        private static byte[] FillPattern(int Length, int Mul, int Add)
        {
            byte[] B = new byte[Length];
            for (int I = 0; I < Length; I++)
                B[I] = (byte)((I * Mul + Add * (I >> 8) + 1) & 255);
            return B;
        }

        private static readonly string[] ExpectedNames = {
            "BIG.BIN", "CONFIG.BIN", "EMPTY.TXT", "ESC.BIN", "F00.TXT",
            "F01.TXT", "F02.TXT", "F03.TXT", "F04.TXT", "F05.TXT",
            "F06.TXT", "F07.TXT", "F08.TXT", "F09.TXT", "F10.TXT",
            "F11.TXT", "HELLO.TXT", "INDEX.HTM", "LONGNAME1234",
            "LOWER.TXT", "TRAIL.BIN"
        };

        private static byte[] ExpectedEsc()
        {
            return new byte[] { 0x00, 0x01, 0x02, 0x03, 0x04, 0x03, 0x03, 0x04, 0x04, 0x05, 0xFF, 0x03 };
        }

        private static void AssertFixtureEntries(MpfsClassicImage Image)
        {
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(21, Image.FatEntries);
            Assert.Equal(21, Image.Entries.Length);
            Assert.Equal(ExpectedNames, Image.Entries.Select(E => E.Name).ToArray());
            Assert.Equal(FillPattern(5000, 37, 5), Image.Entries.Single(E => E.Name == "BIG.BIN").Content);
            Assert.Equal(FillPattern(100, 1, 0), Image.Entries.Single(E => E.Name == "CONFIG.BIN").Content);
            Assert.Empty(Image.Entries.Single(E => E.Name == "EMPTY.TXT").Content);
            Assert.Equal(ExpectedEsc(), Image.Entries.Single(E => E.Name == "ESC.BIN").Content);
            for (int I = 0; I < 12; I++)
                Assert.Equal($"small {I:D2}\n", Encoding.ASCII.GetString(
                    Image.Entries.Single(E => E.Name == $"F{I:D2}.TXT").Content));
            Assert.Equal("Hello MPFS classic!\n", Encoding.ASCII.GetString(
                Image.Entries.Single(E => E.Name == "HELLO.TXT").Content));
            Assert.Equal("<html><body>MPFS Classic &#0;</body></html>\r\n", Encoding.ASCII.GetString(
                Image.Entries.Single(E => E.Name == "INDEX.HTM").Content));
            Assert.Equal("twelve chars\n", Encoding.ASCII.GetString(
                Image.Entries.Single(E => E.Name == "LONGNAME1234").Content));
            Assert.Equal("lowercase source name\n", Encoding.ASCII.GetString(
                Image.Entries.Single(E => E.Name == "LOWER.TXT").Content));
            Assert.Equal(new byte[] { 1, 2, 3, 0, 0, 0 }, Image.Entries.Single(E => E.Name == "TRAIL.BIN").Content);
        }

        [Fact]
        public void Parses_Official_MPFS_Classic_Generator_Fixture()
        {
            byte[] Data = Fixture("mpfs-classic-sample.bin");
            Assert.Equal(5854, Data.Length);

            var Image = MpfsClassicImage.TryParse(Data);
            AssertFixtureEntries(Image);
            Assert.Equal(0, Image.ReserveOffset);
            Assert.Equal(5854, Image.TotalSize);

            var Reader = new MpfsClassicReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal(5854, Reader.TotalSize);
            Assert.True(Reader.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0u, U);
            Assert.Equal(0u, G);
            Assert.Equal(0x1EDu, M);
            Assert.Equal(FillPattern(5000, 37, 5), Reader.Read("big.bin"));
            Assert.Equal(ExpectedEsc(), Reader.Read("esc.bin"));
            Assert.Equal(new byte[] { 1, 2, 3, 0, 0, 0 }, Reader.Read("trail.bin"));
            Assert.Equal("Hello MPFS classic!\n", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
            Assert.Empty(Reader.Read("empty.txt"));
            Assert.Null(Reader.Read("missing.bin"));
            Assert.Null(Reader.Read("F00.TXT/x"));
            Assert.Null(Reader.ReadLink("HELLO.TXT"));
            Assert.Null(Reader.ReadDevice("HELLO.TXT"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(21, Root.Length);
            Assert.All(Root, E =>
            {
                Assert.Equal(FilesystemItemType.File, E.NodeType);
                Assert.Equal(0u, E.User);
                Assert.Equal(0u, E.Group);
                Assert.Equal(0x1A4u, E.Mode);
                Assert.Equal(DateTime.MinValue, E.Modified);
            });
            Assert.Contains(Root, E => E.Path == "BIG.BIN" && E.Size == 5000);
            Assert.Contains(Root, E => E.Path == "EMPTY.TXT" && E.Size == 0);
            Assert.Contains(Root, E => E.Path == "TRAIL.BIN" && E.Size == 6);
            Assert.Empty(Reader.ReadDir("sub"));

            var Plugin = new MpfsClassicFilesystemPlugin();
            Assert.Equal("mpfs-classic", Plugin.Format);
            Assert.True(Plugin.SupportRead);
            Assert.True(Plugin.SupportWrite);
            Assert.Contains("mpfs1", Plugin.Aliases);
            Assert.Contains("mpfs-classic", Plugin.Aliases);
            Assert.Contains(Plugin.Options, O => O.Name == "reserve");
            Assert.False(string.IsNullOrWhiteSpace(Plugin.Description));
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[17])));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[1024])));
            string Mpfs2 = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "mpfs2", "test.bin");
            if (System.IO.File.Exists(Mpfs2))
                Assert.False(Plugin.DetectFilesystem(new ImageData(System.IO.File.ReadAllBytes(Mpfs2))));
        }

        [Fact]
        public void Parses_Reserved_Flash_Fixture()
        {
            byte[] Data = Fixture("mpfs-classic-reserved.bin");
            Assert.Equal(65536, Data.Length);
            Assert.All(Data.Take(32768), B => Assert.Equal(0xFF, B));
            var Image = MpfsClassicImage.TryParse(Data);
            AssertFixtureEntries(Image);
            Assert.Equal(32768, Image.ReserveOffset);
            Assert.Equal(65536, Image.TotalSize);
            Assert.Equal(33142u, Image.Entries.Single(E => E.Name == "BIG.BIN").Address);
            var Reader = new MpfsClassicReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal(FillPattern(5000, 37, 5), Reader.Read("BIG.BIN"));
            Assert.Equal("lowercase source name\n", Encoding.ASCII.GetString(Reader.Read("lower.txt")));
            Assert.Equal(21, Reader.ReadDir("/").Length);
            Assert.NotNull(MpfsClassicImage.TryParse(Data, 32768));
            Assert.Null(MpfsClassicImage.TryParse(Data, 4096));
        }

        [Fact]
        public void Writer_Matches_Official_Generator_Byte_For_Byte()
        {
            byte[] Sample = Fixture("mpfs-classic-sample.bin");
            var Parsed = MpfsClassicImage.TryParse(Sample);
            var Builder = new MpfsClassicBuilder(0, 0);
            for (int I = Parsed.Entries.Length - 1; I >= 0; I--)
                Builder.File("/" + Parsed.Entries[I].Name, Parsed.Entries[I].Content, 0, 0, 0x1A4);
            byte[] Built = Builder.GetFilesystemImage();
            Assert.Equal(Sample, Built);

            byte[] Reserved = Fixture("mpfs-classic-reserved.bin");
            var ReservedBuilder = new MpfsClassicBuilder(65536, 32768);
            for (int I = 0; I < Parsed.Entries.Length; I++)
                ReservedBuilder.File("/" + Parsed.Entries[I].Name, Parsed.Entries[I].Content, 0, 0, 0x1A4);
            Assert.Equal(Reserved, ReservedBuilder.GetFilesystemImage());

            byte[] Empty = new MpfsClassicBuilder(0, 0).GetFilesystemImage();
            Assert.Equal(17, Empty.Length);
            Assert.Equal(0x04, Empty[0]);
            Assert.Equal(0xFFFFFFFFu, MpfsClassicImage.ReadU32(Empty, 1));
            Assert.Equal("END OF FAT  ", Encoding.ASCII.GetString(Empty, 5, 12));
            var EmptyImage = MpfsClassicImage.TryParse(Empty);
            Assert.NotNull(EmptyImage);
            Assert.True(EmptyImage.Complete);
            Assert.Empty(EmptyImage.Entries);
            Assert.Empty(new MpfsClassicReader(Empty).ReadDir("/"));

            byte[] EmptyReserved = new MpfsClassicBuilder(0, 32768).GetFilesystemImage();
            Assert.Equal(32768 + 17, EmptyReserved.Length);
            Assert.All(EmptyReserved.Take(32768), B => Assert.Equal(0xFF, B));
            var EmptyReservedImage = MpfsClassicImage.TryParse(EmptyReserved);
            Assert.NotNull(EmptyReservedImage);
            Assert.Equal(32768, EmptyReservedImage.ReserveOffset);
            Assert.Empty(EmptyReservedImage.Entries);
        }

        [Fact]
        public void Writer_RoundTrips_Standalone_And_Reserved_Through_Store()
        {
            byte[] Sample = Fixture("mpfs-classic-sample.bin");
            byte[] Reserved = Fixture("mpfs-classic-reserved.bin");
            string Temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs-mpfs1-" + Guid.NewGuid().ToString("N") + ".bin");
            string Temp2 = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs-mpfs1r-" + Guid.NewGuid().ToString("N") + ".bin");
            string Out = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs-mpfs1-out-" + Guid.NewGuid().ToString("N") + ".bin");
            string Out2 = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs-mpfs1r-out-" + Guid.NewGuid().ToString("N") + ".bin");
            File.WriteAllBytes(Temp, Sample);
            File.WriteAllBytes(Temp2, Reserved);

            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new MpfsClassicFilesystemPlugin());
                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Temp + "\"" }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("mpfs-classic", Fs.FilesystemFormat);
                Assert.Equal(5854, Fs.FsSize);
                Assert.Equal("0", Fs.GetFilesystemOption("mpfs-classic", "reserve"));
                var Result = new Store().Get(new ScriptArgs(1, new[] { Out, "ramfs", "mpfs-classic" })).Exec(Proc);
                Assert.Equal(ScriptStepStatus.Ok, Result.Status);
                Assert.Equal(Sample, File.ReadAllBytes(Out));

                var Proc2 = new ImageProcessor(Parser, new string[0]);
                Proc2.Plugins.Load(new MpfsClassicFilesystemPlugin());
                Proc2.Process(Parser.ParseScript("t2", new[] { "load \"" + Temp2 + "\"" }));
                var Fs2 = Proc2.GetFs();
                Assert.NotNull(Fs2);
                Assert.True(Fs2.Loaded);
                Assert.Equal(65536, Fs2.FsSize);
                Assert.Equal("32768", Fs2.GetFilesystemOption("mpfs-classic", "reserve"));
                var Result2 = new Store().Get(new ScriptArgs(1, new[] { Out2, "ramfs", "mpfs-classic" })).Exec(Proc2);
                Assert.Equal(ScriptStepStatus.Ok, Result2.Status);
                Assert.Equal(Reserved, File.ReadAllBytes(Out2));
            }
            finally
            {
                foreach (string P in new[] { Temp, Temp2, Out, Out2 })
                    if (File.Exists(P)) File.Delete(P);
            }
        }

        [Fact]
        public void Writer_Builds_Tree_And_Normalizes_Names()
        {
            var Builder = new MpfsClassicBuilder(4096, 0);
            Builder.File("/hello.txt", Encoding.ASCII.GetBytes("Hello"), 0, 0, 0x1A4);
            Builder.File("/esc.bin", ExpectedEsc(), 0, 0, 0x1A4);
            Builder.File("/trail.txt", new byte[] { 1, 2, 3, 0, 0, 0 }, 0, 0, 0x1A4);
            Builder.File("/123456789012", new byte[] { 9 }, 0, 0, 0x1A4);
            Builder.File("/empty", Array.Empty<byte>(), 0, 0, 0x1A4);
            byte[] Built = Builder.GetFilesystemImage();
            Assert.Equal(4096, Built.Length);
            var Image = MpfsClassicImage.TryParse(Built);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(0, Image.ReserveOffset);
            Assert.Equal(new[] { "123456789012", "EMPTY", "ESC.BIN", "HELLO.TXT", "TRAIL.TXT" },
                Image.Entries.Select(E => E.Name).ToArray());
            Assert.Equal("Hello", Encoding.ASCII.GetString(Image.Entries.Single(E => E.Name == "HELLO.TXT").Content));
            Assert.Equal(ExpectedEsc(), Image.Entries.Single(E => E.Name == "ESC.BIN").Content);
            Assert.Equal(new byte[] { 1, 2, 3, 0, 0, 0 },
                Image.Entries.Single(E => E.Name == "TRAIL.TXT").Content);
            Assert.Empty(Image.Entries.Single(E => E.Name == "EMPTY").Content);
            var Reader = new MpfsClassicReader(Built);
            Assert.Equal("Hello", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
            Assert.Equal(5, Reader.ReadDir("/").Length);

            var AutoReserve = new MpfsClassicBuilder(0, 512);
            AutoReserve.File("/note.txt", Encoding.ASCII.GetBytes("reserved 512"), 0, 0, 0x1A4);
            byte[] AutoBytes = AutoReserve.GetFilesystemImage();
            Assert.True(AutoBytes.Length > 512 + 17);
            Assert.All(AutoBytes.Take(512), B => Assert.Equal(0xFF, B));
            var AutoImage = MpfsClassicImage.TryParse(AutoBytes);
            Assert.NotNull(AutoImage);
            Assert.Equal(512, AutoImage.ReserveOffset);
            Assert.Equal("reserved 512", Encoding.ASCII.GetString(AutoImage.Entries.Single().Content));
        }

        [Fact]
        public void Writer_Rejects_Invalid_Tree_And_Options()
        {
            var Dir = new MpfsClassicBuilder(4096, 0);
            Dir.Directory("/SUB", 0, 0, 0x1ED);
            Assert.Throws<InvalidOperationException>(() => Dir.GetFilesystemImage());

            var Nested = new MpfsClassicBuilder(4096, 0);
            Nested.File("/SUB/FILE.TXT", new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Nested.GetFilesystemImage());

            var LongName = new MpfsClassicBuilder(4096, 0);
            LongName.File("/1234567890123", new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => LongName.GetFilesystemImage());

            var NonAscii = new MpfsClassicBuilder(4096, 0);
            NonAscii.File("/файл.txt", new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => NonAscii.GetFilesystemImage());

            var LeadingSpace = new MpfsClassicBuilder(4096, 0);
            LeadingSpace.File("/ A.TXT", new byte[] { 1 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => LeadingSpace.GetFilesystemImage());

            var Dup = new MpfsClassicBuilder(4096, 0);
            Dup.File("/a.txt", new byte[] { 1 }, 0, 0, 0x1A4);
            Dup.File("/A.TXT", new byte[] { 2 }, 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Dup.GetFilesystemImage());

            var Link = new MpfsClassicBuilder(4096, 0);
            Link.SymLink("/A", "B", 0, 0, 0x1FF);
            Assert.Throws<InvalidOperationException>(() => Link.GetFilesystemImage());

            var Device = new MpfsClassicBuilder(4096, 0);
            Device.Block("/D", 1, 2, 0, 0, 0x600);
            Assert.Throws<InvalidOperationException>(() => Device.GetFilesystemImage());

            var Fifo = new MpfsClassicBuilder(4096, 0);
            Fifo.Fifo("/F", 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Fifo.GetFilesystemImage());

            var Socket = new MpfsClassicBuilder(4096, 0);
            Socket.Socket("/S", 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => Socket.GetFilesystemImage());

            Assert.Throws<InvalidOperationException>(() =>
                new MpfsClassicBuilder(0, -1).GetFilesystemImage());
            Assert.Throws<InvalidOperationException>(() =>
                new MpfsClassicBuilder(MpfsClassicImage.MaxSize + 1, 0).GetFilesystemImage());

            var TooSmall = new MpfsClassicBuilder(32, 0);
            TooSmall.File("/A.TXT", Encoding.ASCII.GetBytes("too large for 100 bytes"), 0, 0, 0x1A4);
            Assert.Throws<InvalidOperationException>(() => TooSmall.GetFilesystemImage());
        }

        [Fact]
        public void Reader_Handles_Damaged_Fat_And_Data()
        {
            byte[] Sample = Fixture("mpfs-classic-sample.bin");
            Assert.Null(MpfsClassicImage.TryParse(null));
            Assert.Null(MpfsClassicImage.TryParse(new byte[0]));
            Assert.Null(MpfsClassicImage.TryParse(new byte[16]));
            Assert.Null(MpfsClassicImage.TryParse(new byte[1000]));
            Assert.Null(MpfsClassicImage.TryParse(Sample.Take(Sample.Length - 5).ToArray()));

            byte[] BadFlag = (byte[])Sample.Clone();
            BadFlag[0] = 0x55;
            Assert.Null(MpfsClassicImage.TryParse(BadFlag));

            byte[] BadName = (byte[])Sample.Clone();
            BadName[5] = 0x01;
            Assert.Null(MpfsClassicImage.TryParse(BadName));

            byte[] BadEnd = (byte[])Sample.Clone();
            int Marker = 17 * 21;
            BadEnd[Marker + 5] = (byte)'X';
            Assert.Null(MpfsClassicImage.TryParse(BadEnd));

            byte[] BadReserve = (byte[])Sample.Clone();
            var Image = MpfsClassicImage.TryParse(BadReserve);
            Assert.NotNull(Image);
            Assert.Null(MpfsClassicImage.TryParse(BadReserve, 128));

            // Corrupt DLE escaping inside ESC.BIN: remove a following byte
            // by turning its DLE into the ETX terminator early; the parser
            // stays structurally complete because MPFS has no stored length.
            byte[] TruncatedEsc = (byte[])Sample.Clone();
            uint EscAddr = Image.Entries.Single(E => E.Name == "ESC.BIN").Address;
            TruncatedEsc[(int)EscAddr] = 0x04;
            var EscImage = MpfsClassicImage.TryParse(TruncatedEsc);
            Assert.NotNull(EscImage);
            Assert.Empty(EscImage.Entries.Single(E => E.Name == "ESC.BIN").Content);
        }
    }
}
