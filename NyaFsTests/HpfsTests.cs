using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFsAncientFs;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;
using FBlock = NyaFs.Filesystem.Universal.Items.Block;
using FChar = NyaFs.Filesystem.Universal.Items.Char;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using FFifo = NyaFs.Filesystem.Universal.Items.Fifo;
using FLink = NyaFs.Filesystem.Universal.Items.SymLink;
using FSocket = NyaFs.Filesystem.Universal.Items.Socket;

namespace NyaFsTests
{
    public class HpfsTests
    {
        private static byte[] Fixture()
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "hpfs", "hpfsutils-sample.img.gz");
            Assert.True(System.IO.File.Exists(Path), "Missing fixture " + Path);
            using var Stream = System.IO.File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static byte[] Pattern(int Length, int Mul = 37, int Add = 11) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * Mul + Add) & 0xFF)).ToArray();

        private static LinuxFilesystem SampleTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.User = 1000;
            Fs.Fs.Root.Group = 100;
            Fs.Fs.Root.Mode = 0x1ED; // 0775
            Fs.Fs.Root.Created = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            Fs.Fs.Root.Modified = new DateTime(2020, 1, 2, 3, 4, 6, DateTimeKind.Utc);

            var Hello = new FFile("hello.txt", 1234, 56, 0x1B4, Encoding.UTF8.GetBytes("hello hpfs\n"));
            Hello.Created = new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc);
            Hello.Modified = new DateTime(2021, 5, 6, 7, 8, 10, DateTimeKind.Utc);
            Hello.Xattrs["user.note"] = new byte[] { 1, 2, 3, 4 };
            Fs.Fs.Root.Items.Add(Hello);

            Fs.Fs.Root.Items.Add(new FFile("empty.bin", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 10, 20, 0x1A4, Pattern(70000)));

            string LongName = new string('L', 100) + ".txt";
            Fs.Fs.Root.Items.Add(new FFile(LongName, 0, 0, 0x1A4, Encoding.ASCII.GetBytes("long name data\n")));
            Fs.Fs.Root.Items.Add(new FFile("café.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("cp437\n")));
            Fs.Fs.Root.Items.Add(new FFile("файл.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("utf8\n")));

            string LongLinkTarget = "subdir/" + new string('d', 380) + "/nested.txt";
            Fs.Fs.Root.Items.Add(new FLink("long-link", 0, 0, 0x1FF, LongLinkTarget));
            Fs.Fs.Root.Items.Add(new FLink("short-link", 0, 0, 0x1FF, "subdir/nested.txt"));

            Fs.Fs.Root.Items.Add(new FChar("ttyS0", 0, 0, 0x1B6) { Major = 1, Minor = 3 });
            Fs.Fs.Root.Items.Add(new FBlock("sda", 0, 0, 0x1B0) { Major = 8, Minor = 1 });
            Fs.Fs.Root.Items.Add(new FFifo("pipe", 0, 0, 0x1B6));
            Fs.Fs.Root.Items.Add(new FSocket("sock", 0, 0, 0x1B0));

            Fs.Fs.Root.Items.Add(new FDir("empty_dir", 0, 0, 0x1ED));

            var Sub = new FDir("subdir", 0, 0, 0x1ED);
            Sub.Items.Add(new FFile("subdir/nested.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("nested\n")));
            Sub.Items.Add(new FDir("subdir/deeper", 0, 0, 0x1ED));
            Fs.Fs.Root.Items.Add(Sub);
            return Fs;
        }

        private static FilesystemEntry Find(NyaFsAncientFs.HpfsReader Reader, string Path)
        {
            string Norm = Path.Trim('/');
            int Slash = Norm.LastIndexOf('/');
            string Dir = Slash < 0 ? "/" : "/" + Norm.Substring(0, Slash);
            string Name = Slash < 0 ? Norm : Norm.Substring(Slash + 1);
            return Reader.ReadDir(Dir).Single(E => E.ShortName == Name);
        }

        [Fact]
        public void Reader_ReadsHpfsutilsFixture()
        {
            byte[] Data = Fixture();
            Assert.True(HpfsReader.IsHpfs(Data));
            var Plugin = new HpfsFilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[4096])));

            var Reader = new HpfsReader(Data);
            Assert.Equal(65536u, Reader.SectorsCount);
            Assert.StartsWith("hpfs:", Reader.GetDirectoryIdentity("/"));
            Assert.True(Reader.TryGetRootFsItem(out uint RootU, out uint RootG, out uint RootM));
            Assert.Equal(0u, RootU);
            Assert.Equal(0u, RootG);
            Assert.Equal(0x1EDu, RootM);

            var Root = Reader.ReadDir("/").OrderBy(E => E.ShortName, StringComparer.Ordinal).ToArray();
            Assert.Equal(7, Root.Length);
            Assert.Equal("a_very_long_file_name_longer_than_eight_dot_three.txt", Root[0].ShortName);
            Assert.Equal(FilesystemItemType.File, Root[0].NodeType);
            Assert.Equal(0x1A4u, Root[0].Mode);
            Assert.Equal(10u, Root[0].Size);
            Assert.Equal("long name\n", Encoding.ASCII.GetString(Reader.Read("/a_very_long_file_name_longer_than_eight_dot_three.txt")));

            Assert.Equal(200000u, Root[1].Size);
            Assert.Equal(Pattern(200000), Reader.Read("/big.bin"));
            Assert.Empty(Reader.Read("/empty.txt"));
            Assert.Equal(FilesystemItemType.Directory, Root[3].NodeType);
            Assert.Equal("hello hpfs\n", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Equal(0x1A4u, Root[4].Mode);
            Assert.Equal(0x1A4u, Root[5].Mode);
            Assert.Equal("ro\n", Encoding.ASCII.GetString(Reader.Read("/readonly.txt")));
            Assert.Equal(FilesystemItemType.Directory, Root[6].NodeType);
            Assert.Empty(Reader.ReadDir("/empty_dir"));
            var Deep = Reader.ReadDir("/sub");
            Assert.Single(Deep);
            Assert.Equal("deep.txt", Deep[0].ShortName);
            Assert.Equal("deep data\n", Encoding.ASCII.GetString(Reader.Read("/sub/deep.txt")));
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Plugin_ImportsHpfsutilsFixture()
        {
            byte[] Data = Fixture();
            var Fs = new LinuxFilesystem();
            new HpfsFilesystemPlugin().GetFilesystemReader(Data).ReadToFs(Fs);
            Assert.True(Fs.ReadComplete);
            Assert.Equal(7, Fs.Fs.Root.Items.Count);
            var Big = (FFile)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "big.bin");
            Assert.Equal(Pattern(200000), Big.Content);
            var Sub = (FDir)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "sub");
            var Deep = (FFile)Sub.Items.Single(I => I.ShortFilename == "deep.txt");
            Assert.Equal("deep data\n", Encoding.ASCII.GetString(Deep.Content));
        }

        [Fact]
        public void Writer_RoundTripsFullTree_WithMetadataAndEAs()
        {
            var Fs = SampleTree();
            Fs.FsSize = 16L * 1024 * 1024;
            Fs.SetFilesystemOption("hpfs", "label", "TESTVOL");
            var Plugin = new HpfsFilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.Equal(16 * 1024 * 1024, Image.Length);
            Assert.True(HpfsReader.IsHpfs(Image));
            Assert.True(Plugin.DetectFilesystem(new ImageData(Image)));
            Assert.Equal((byte)'T', Image[0x2B]);
            Assert.Equal("TESTVOL    ", Encoding.ASCII.GetString(Image, 0x2B, 11));

            var Reader = new HpfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(32768u, Reader.SectorsCount);
            Assert.True(Reader.TryGetRootFsItem(out uint RootU, out uint RootG, out uint RootM));
            Assert.Equal(1000u, RootU);
            Assert.Equal(100u, RootG);
            Assert.Equal(0x1EDu, RootM);

            var Hello = Find(Reader, "/hello.txt");
            Assert.Equal(1234u, Hello.User);
            Assert.Equal(56u, Hello.Group);
            Assert.Equal(0x1B4u, Hello.Mode);
            Assert.Equal(new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc), Hello.Created);
            Assert.Equal(new DateTime(2021, 5, 6, 7, 8, 10, DateTimeKind.Utc), Hello.Modified);
            Assert.Equal("hello hpfs\n", Encoding.UTF8.GetString(Reader.Read("/hello.txt")));
            Assert.NotNull(Hello.Xattrs);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, Hello.Xattrs["user.note"]);

            Assert.Empty(Reader.Read("/empty.bin"));
            Assert.Equal(Pattern(70000), Reader.Read("/big.bin"));
            string LongName = new string('L', 100) + ".txt";
            Assert.Equal("long name data\n", Encoding.ASCII.GetString(Reader.Read("/" + LongName)));
            Assert.Equal("cp437\n", Encoding.ASCII.GetString(Reader.Read("/café.txt")));
            Assert.Equal("utf8\n", Encoding.ASCII.GetString(Reader.Read("/файл.txt")));
            string LongLinkTarget = "subdir/" + new string('d', 380) + "/nested.txt";
            Assert.Equal(FilesystemItemType.SymLink, Find(Reader, "/long-link").NodeType);
            Assert.Equal(0x1FFu, Find(Reader, "/long-link").Mode);
            Assert.Equal(LongLinkTarget, Reader.ReadLink("/long-link"));
            Assert.Equal("subdir/nested.txt", Reader.ReadLink("/short-link"));

            var Tty = Find(Reader, "/ttyS0");
            Assert.Equal(FilesystemItemType.Character, Tty.NodeType);
            Assert.Equal(0x1B6u, Tty.Mode);
            var TtyDev = Reader.ReadDevice("/ttyS0");
            Assert.Equal(1u, TtyDev.Major);
            Assert.Equal(3u, TtyDev.Minor);
            var Disk = Find(Reader, "/sda");
            Assert.Equal(FilesystemItemType.Block, Disk.NodeType);
            Assert.Equal(8u, Reader.ReadDevice("/sda").Major);
            Assert.Equal(1u, Reader.ReadDevice("/sda").Minor);
            Assert.Equal(FilesystemItemType.Fifo, Find(Reader, "/pipe").NodeType);
            Assert.Equal(FilesystemItemType.Socket, Find(Reader, "/sock").NodeType);

            Assert.Equal(FilesystemItemType.Directory, Find(Reader, "/empty_dir").NodeType);
            Assert.Empty(Reader.ReadDir("/empty_dir"));
            Assert.Equal("nested\n", Encoding.ASCII.GetString(Reader.Read("/subdir/nested.txt")));
            Assert.Empty(Reader.ReadDir("/subdir/deeper"));
            Assert.NotEqual(Reader.GetDirectoryIdentity("/"), Reader.GetDirectoryIdentity("/subdir"));

            // Import through the common reader path and check metadata/xattrs/types survive.
            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(1000u, Imported.Fs.Root.User);
            Assert.Equal(0x1EDu, Imported.Fs.Root.Mode);
            var ImpHello = (FFile)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "hello.txt");
            Assert.Equal(1234u, ImpHello.User);
            Assert.Equal(56u, ImpHello.Group);
            Assert.Equal(0x1B4u, ImpHello.Mode);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, ImpHello.Xattrs["user.note"]);
            var ImpLink = (FLink)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "long-link");
            Assert.Equal(LongLinkTarget, ImpLink.Target);
            var ImpChar = (FChar)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "ttyS0");
            Assert.Equal(1u, ImpChar.Major);
            Assert.Equal(3u, ImpChar.Minor);
            Assert.Contains(Imported.Fs.Root.Items, I => I.ShortFilename == "pipe" && I.ItemType == FilesystemItemType.Fifo);
            Assert.Contains(Imported.Fs.Root.Items, I => I.ShortFilename == "sock" && I.ItemType == FilesystemItemType.Socket);
            Assert.Contains(Imported.Fs.Root.Items, I => I.ShortFilename == "sda" && I.ItemType == FilesystemItemType.Block);
        }

        [Fact]
        public void Writer_BuildsMultiLevelDirectoryBtree()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 16L * 1024 * 1024;
            for (int I = 0; I < 400; I++)
                Fs.Fs.Root.Items.Add(new FFile($"file_{I:D4}.txt", 0, 0, 0x1A4,
                    new byte[] { (byte)(I & 0xFF) }));

            var BigDir = new FDir("bigdir", 0, 0, 0x1ED);
            var Expected = new List<string>();
            for (int I = 0; I < 170; I++)
            {
                string Name = new string((char)('a' + (I % 26)), 180) + "_" + I.ToString("D4") + ".bin";
                Expected.Add(Name);
                BigDir.Items.Add(new FFile("bigdir/" + Name, 0, 0, 0x1A4, Array.Empty<byte>()));
            }
            Fs.Fs.Root.Items.Add(BigDir);

            var Plugin = new HpfsFilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            var Reader = new HpfsReader(Image);
            Assert.True(Reader.IsComplete);

            var Root = Reader.ReadDir("/");
            Assert.Equal(401, Root.Length);
            for (int I = 0; I < 400; I++)
            {
                string Name = $"file_{I:D4}.txt";
                var E = Root.Single(X => X.ShortName == Name);
                Assert.Equal(1u, E.Size);
                Assert.Equal(new byte[] { (byte)(I & 0xFF) }, Reader.Read("/" + Name));
            }
            var Entries = Reader.ReadDir("/bigdir");
            Assert.Equal(170, Entries.Length);
            Assert.Equal(Expected.OrderBy(S => S, StringComparer.Ordinal).ToArray(),
                Entries.Select(E => E.ShortName).OrderBy(S => S, StringComparer.Ordinal).ToArray());
            foreach (string Name in Expected)
                Assert.Empty(Reader.Read("/bigdir/" + Name));
        }

        [Fact]
        public void Writer_AutoSizeAndBlocksOption()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FFile("a.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("auto\n")));
            var Plugin = new HpfsFilesystemPlugin();
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            byte[] Auto = Writer.RawStream;
            Assert.Equal(16 * 1024 * 1024, Auto.Length);
            var Reader = new HpfsReader(Auto);
            Assert.Equal("auto\n", Encoding.ASCII.GetString(Reader.Read("/a.txt")));

            var Small = new LinuxFilesystem();
            Small.SetFilesystemOption("hpfs", "blocks", "8192");
            Small.Fs.Root.Items.Add(new FFile("b.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("small\n")));
            Writer = Plugin.GetFilesystemWriter(Small);
            Writer.WriteFs(Small);
            byte[] SmallImage = Writer.RawStream;
            Assert.Equal(8192 * 512, SmallImage.Length);
            var SmallReader = new HpfsReader(SmallImage);
            Assert.Equal("small\n", Encoding.ASCII.GetString(SmallReader.Read("/b.txt")));
        }

        [Fact]
        public void Reader_ReadsFragmentedFile_ThroughAlsecTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 16L * 1024 * 1024;
            byte[] Content = Pattern(1500, 13, 5);
            Fs.Fs.Root.Items.Add(new FFile("frag.bin", 0, 0, 0x1A4, Content));
            var Writer = new HpfsFilesystemPlugin().GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;

            var Before = new HpfsReader(Image);
            uint FnodeLba = (uint)Before.ReadDir("/").Single().InodeId.Value;
            int FnOff = checked((int)(FnodeLba * 512));
            uint Data0 = HpfsFormat.ReadU32(Image, FnOff + 0x48);
            const int AlsecLba = 1000;
            const int TailLba = 1004;
            Buffer.BlockCopy(Image, checked((int)((Data0 + 1) * 512)), Image, TailLba * 512, 1024);

            byte[] Alsec = new byte[512];
            HpfsFormat.WriteU32(Alsec, 0, HpfsFormat.AnodeMagic);
            HpfsFormat.WriteU32(Alsec, 4, AlsecLba);
            HpfsFormat.WriteU32(Alsec, 8, FnodeLba);
            Alsec[0x0C] = HpfsFormat.BtreeFlagFnodeParent;
            Alsec[0x10] = 38;
            Alsec[0x11] = 2;
            HpfsFormat.WriteU16(Alsec, 0x12, 0x20);
            HpfsFormat.WriteU32(Alsec, 0x14 + 0, 0);
            HpfsFormat.WriteU32(Alsec, 0x14 + 4, 1);
            HpfsFormat.WriteU32(Alsec, 0x14 + 8, Data0);
            HpfsFormat.WriteU32(Alsec, 0x14 + 12, 1);
            HpfsFormat.WriteU32(Alsec, 0x14 + 16, 2);
            HpfsFormat.WriteU32(Alsec, 0x14 + 20, TailLba);
            Buffer.BlockCopy(Alsec, 0, Image, AlsecLba * 512, 512);

            Image[FnOff + 0x38] = HpfsFormat.BtreeFlagInternal;
            Image[FnOff + 0x3C] = 11;
            Image[FnOff + 0x3D] = 1;
            HpfsFormat.WriteU16(Image, FnOff + 0x3E, 0x10);
            HpfsFormat.WriteU32(Image, FnOff + 0x40, 0xFFFFFFFF);
            HpfsFormat.WriteU32(Image, FnOff + 0x44, AlsecLba);

            var Reader = new HpfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(Content, Reader.Read("/frag.bin"));
        }

        [Fact]
        public void Writer_RejectsInvalidInput()
        {
            var Plugin = new HpfsFilesystemPlugin();

            var Bad = new LinuxFilesystem();
            Bad.FsSize = 16L * 1024 * 1024;
            Bad.Fs.Root.Items.Add(new FFile("Readme.txt", 0, 0, 0x1A4, new byte[1]));
            Bad.Fs.Root.Items.Add(new FFile("README.TXT", 0, 0, 0x1A4, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.FsSize = 16L * 1024 * 1024;
            Bad.Fs.Root.Items.Add(new FFile("bad:name", 0, 0, 0x1A4, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.FsSize = 16L * 1024 * 1024;
            Bad.Fs.Root.Items.Add(new FFile(new string('a', 255), 0, 0, 0x1A4, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.FsSize = 16L * 1024 * 1024;
            Bad.SetFilesystemOption("hpfs", "label", "TOO_LONG_LABEL");
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.FsSize = 4096;
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.FsSize = 16L * 1024 * 1024;
            Bad.Fs.Root.Items.Add(new FFile("ok.txt", 0, 0, 0x1A4, new byte[1]));
            var Writer = Plugin.GetFilesystemWriter(Bad);
            Assert.Throws<InvalidOperationException>(() => Writer.WriteFs(new LinuxFilesystem { FsSize = 4096 }));
        }
    }
}
