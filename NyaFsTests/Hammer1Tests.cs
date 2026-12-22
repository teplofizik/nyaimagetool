using FsDir = NyaFs.Filesystem.Universal.Items.Dir;
using FsFile = NyaFs.Filesystem.Universal.Items.File;
using FsLink = NyaFs.Filesystem.Universal.Items.SymLink;
using FsFifo = NyaFs.Filesystem.Universal.Items.Fifo;
using FsSocket = NyaFs.Filesystem.Universal.Items.Socket;
using FsChar = NyaFs.Filesystem.Universal.Items.Char;
using FsBlock = NyaFs.Filesystem.Universal.Items.Block;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Reader;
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
    public class Hammer1Tests
    {
        private const int Vol64M = 64 * 1024 * 1024;
        private const int Vol128M = 128 * 1024 * 1024;
        private static readonly DateTime FixedTime =
            new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc);

        private static byte[] GzFixture(string Name)
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "hammer1", Name);
            Assert.True(System.IO.File.Exists(Path), "Missing fixture " + Path);
            using var Stream = System.IO.File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static byte[] Pattern(int Length, int Mul = 13, int Add = 7) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * Mul + Add) & 0xFF)).ToArray();

        private static FilesystemEntry Find(IFilesystemReader Reader, string Path)
        {
            string Norm = Path.Trim('/');
            int Slash = Norm.LastIndexOf('/');
            string Dir = Slash < 0 ? "/" : "/" + Norm.Substring(0, Slash);
            string Name = Slash < 0 ? Norm : Norm.Substring(Slash + 1);
            return Reader.ReadDir(Dir).Single(E => E.ShortName == Name);
        }

        [Fact]
        public void Reader_ReadsRealEmptyNewfs64MFixture()
        {
            byte[] Image = GzFixture("hammer1-empty-64m.img.gz");
            Assert.Equal(Vol64M, Image.Length);
            Assert.True(Hammer1Reader.IsHammer1(new ImageData(Image)));
            Assert.False(Hammer1Reader.IsHammer1(new ImageData(new byte[64])));

            var Plugin = new Hammer1FilesystemPlugin();
            Assert.Equal("hammer1", Plugin.Format);
            Assert.Contains("hammer1", Plugin.Aliases);
            Assert.Contains("hammer", Plugin.Aliases);
            Assert.True(Plugin.SupportRead);
            Assert.True(Plugin.SupportWrite);
            Assert.True(Plugin.DetectFilesystem(new ImageData(Image)));

            var Reader = new Hammer1Reader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal("TEST", Reader.VolumeName);
            Assert.Equal(Vol64M, Reader.VolumeBytes);
            Assert.Equal(7u, Reader.StructureVersion);
            Assert.True(Reader.IsVersion7);
            Assert.Equal(0x100000000UL, Reader.NextTid);
            Assert.True(Reader.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0u, U);
            Assert.Equal(0u, G);
            Assert.Equal(0x1EDu, M);
            Assert.Equal("hammer1:1", Reader.GetDirectoryIdentity("/"));
            Assert.Empty(Reader.ReadDir("/"));
            Assert.Null(Reader.Read("missing"));
            Assert.Null(Reader.ReadLink("missing"));
            Assert.Null(Reader.ReadDevice("missing"));
            Assert.Null(Reader.GetDirectoryIdentity("/missing"));
        }

        [Fact]
        public void Reader_ReadsIndependentPythonFixture()
        {
            byte[] Image = GzFixture("hammer1-independent.img.gz");
            Assert.Equal(Vol64M, Image.Length);
            Assert.True(Hammer1Reader.IsHammer1(new ImageData(Image)));
            var R = new Hammer1Reader(Image);
            Assert.True(R.IsComplete);
            Assert.Equal("H1FIX", R.VolumeName);
            Assert.Equal(Vol64M, R.VolumeBytes);
            Assert.True(R.TryGetRootFsItem(out uint RU, out uint RG, out uint RM));
            Assert.Equal(100u, RU);
            Assert.Equal(200u, RG);
            Assert.Equal(0x1EDu, RM);
            Assert.Equal("hammer1:1", R.GetDirectoryIdentity("/"));

            Assert.Equal(17, R.ReadDir("/").Length);
            var Hello = Find(R, "hello.txt");
            var Hard = Find(R, "hard2.txt");
            Assert.Equal(Hello.InodeId, Hard.InodeId);
            Assert.Equal(2u, Hello.LinkCount);
            Assert.Equal(2u, Hard.LinkCount);
            Assert.Equal(10u, Hello.User);
            Assert.Equal(20u, Hello.Group);
            Assert.Equal("hello hammer1\n", Encoding.ASCII.GetString(R.Read("hello.txt")));
            Assert.Equal("hello hammer1\n", Encoding.ASCII.GetString(R.Read("hard2.txt")));
            Assert.Equal("caf\u00E9 data\n", Encoding.UTF8.GetString(R.Read("caf\u00E9.txt")));
            Assert.Equal(Pattern(100, 7, 3), R.Read("small.bin"));
            Assert.Equal(Pattern(40000, 13, 7), R.Read("big.bin"));
            Assert.Equal(0x1A0u, Find(R, "big.bin").Mode);
            Assert.Equal(500u, Find(R, "big.bin").User);
            Assert.Equal(600u, Find(R, "big.bin").Group);
            Assert.Empty(R.Read("empty.bin"));
            Assert.Empty(R.Read("Zero"));
            string LongName = "long-" + new string('x', 170) + ".txt";
            Assert.Equal("long name\n", Encoding.ASCII.GetString(R.Read(LongName)));
            Assert.Equal("sub/nested.txt", R.ReadLink("link.txt"));
            Assert.Equal("dir/" + new string('a', 120), R.ReadLink("longlink.txt"));
            Assert.Equal("nested file\n", Encoding.ASCII.GetString(R.Read("sub/nested.txt")));
            Assert.Equal(new byte[] { 0, 1, 2, (byte)'d', (byte)'e', (byte)'e', (byte)'p', 255 },
                R.Read("sub/deep/deep.bin"));
            Assert.Equal(40, R.ReadDir("many").Length);
            Assert.Equal(new byte[] { 39, (byte)(39 ^ 0x5A) },
                R.Read("many/entry-39-" + new string('m', 20)));
            Assert.Empty(R.ReadDir("emptydir"));
            Assert.Null(R.Read("emptydir"));
            Assert.Equal(FilesystemItemType.Character, Find(R, "tty0").NodeType);
            Assert.Equal(4u, R.ReadDevice("tty0").Major);
            Assert.Equal(64u, R.ReadDevice("tty0").Minor);
            Assert.Equal(FilesystemItemType.Block, Find(R, "sda").NodeType);
            Assert.Equal(8u, R.ReadDevice("sda").Major);
            Assert.Equal(1u, R.ReadDevice("sda").Minor);
            Assert.Equal(FilesystemItemType.Fifo, Find(R, "pipe").NodeType);
            Assert.Equal(FilesystemItemType.Socket, Find(R, "sock").NodeType);
            Assert.Null(R.ReadDevice("hello.txt"));
            Assert.Null(R.Read("/sub"));
            Assert.Empty(R.ReadDir("/missing"));
            Assert.Equal("hammer1:" + Find(R, "sub/deep").InodeId.Value,
                R.GetDirectoryIdentity("/sub/deep"));

            var Imported = new LinuxFilesystem();
            new Hammer1FilesystemPlugin().GetFilesystemReader(Image).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(Pattern(40000, 13, 7),
                ((FsFile)Imported.Fs.GetElement("/big.bin")).Content);
            Assert.Equal("dir/" + new string('a', 120),
                ((FsLink)Imported.Fs.GetElement("/longlink.txt")).Target);
            var IH1 = Imported.Fs.GetElement("/hello.txt");
            var IH2 = Imported.Fs.GetElement("/hard2.txt");
            Assert.NotNull(IH1.HardlinkId);
            Assert.Equal(IH1.HardlinkId, IH2.HardlinkId);
            Assert.Equal(4u, ((FsChar)Imported.Fs.GetElement("/tty0")).Major);
            Assert.Equal(64u, ((FsChar)Imported.Fs.GetElement("/tty0")).Minor);
        }

        private static LinuxFilesystem MakeTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.SetFilesystemOption("hammer1", "label", "NYAH1");
            Fs.Fs.Root.User = 100;
            Fs.Fs.Root.Group = 200;
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Created = FixedTime;
            Fs.Fs.Root.Modified = FixedTime.AddSeconds(10);

            Fs.Fs.Root.Items.Add(new FsFile("hello.txt", 10, 20, 0x1A4,
                Encoding.ASCII.GetBytes("hello hammer1\n"))
            {
                Created = FixedTime.AddSeconds(1), Modified = FixedTime.AddSeconds(2)
            });
            Fs.Fs.Root.Items.Add(new FsFile("caf\u00E9.txt", 0, 0, 0x1A4,
                Encoding.Latin1.GetBytes("caf\u00E9 data\n")));
            Fs.Fs.Root.Items.Add(new FsFile("small.bin", 0, 0, 0x1A4, Pattern(100, 7, 3)));
            Fs.Fs.Root.Items.Add(new FsFile("big.bin", 500, 600, 0x1A0, Pattern(40000))
            {
                Created = FixedTime.AddMinutes(1), Modified = FixedTime.AddMinutes(2)
            });
            Fs.Fs.Root.Items.Add(new FsFile("empty.bin", 0, 0, 0x1A4, Array.Empty<byte>()));
            string LongName = "long-" + new string('z', 170) + ".txt";
            Fs.Fs.Root.Items.Add(new FsFile(LongName, 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("long mixed name\n")));
            Fs.Fs.Root.Items.Add(new FsLink("link.txt", 10, 20, 0x1FF, "sub/nested.txt")
            {
                Created = FixedTime.AddSeconds(3), Modified = FixedTime.AddSeconds(4)
            });
            Fs.Fs.Root.Items.Add(new FsLink("longlink.txt", 10, 20, 0x1FF,
                "dir/" + new string('a', 600)));

            Fs.Fs.Root.Items.Add(new FsFile("Hard1.txt", 3, 4, 0x1A4,
                Encoding.ASCII.GetBytes("three hardlinks\n")) { HardlinkId = 77 });
            Fs.Fs.Root.Items.Add(new FsFile("Hard2.txt", 3, 4, 0x1A4,
                Encoding.ASCII.GetBytes("ignored\n")) { HardlinkId = 77 });

            var Sub = new FsDir("sub", 7, 8, 0x1ED)
            {
                Created = FixedTime.AddSeconds(20), Modified = FixedTime.AddSeconds(21)
            };
            Sub.Items.Add(new FsFile("sub/nested.txt", 7, 8, 0x1A4,
                Encoding.ASCII.GetBytes("nested file\n")));
            Sub.Items.Add(new FsFile("sub/hard3.txt", 3, 4, 0x1A4,
                Array.Empty<byte>()) { HardlinkId = 77 });
            var Deep = new FsDir("sub/deep", 9, 10, 0x1E8);
            Deep.Items.Add(new FsFile("sub/deep/deep.bin", 9, 10, 0x1A0,
                new byte[] { 1, 2, 3, 4, 5 }));
            Sub.Items.Add(Deep);
            Fs.Fs.Root.Items.Add(Sub);
            Fs.Fs.Root.Items.Add(new FsDir("emptydir", 0, 0, 0x1ED));

            var Many = new FsDir("many", 0, 0, 0x1ED);
            for (int I = 0; I < 40; I++)
            {
                Many.Items.Add(new FsFile("many/entry-" + I.ToString("D2") + "-" +
                    new string('m', 24), 0, 0, 0x1A4, new byte[] { (byte)I, (byte)(I ^ 0x5A) }));
            }
            Fs.Fs.Root.Items.Add(Many);

            Fs.Fs.Root.Items.Add(new FsChar("tty0", 1, 2, 0x1B6) { Major = 4, Minor = 64 });
            Fs.Fs.Root.Items.Add(new FsBlock("sda", 1, 2, 0x1B0) { Major = 8, Minor = 1 });
            Fs.Fs.Root.Items.Add(new FsFifo("pipe", 1, 2, 0x1B6));
            Fs.Fs.Root.Items.Add(new FsSocket("sock", 1, 2, 0x1B6));

            FsDir Chain = Fs.Fs.Root;
            for (int I = 1; I <= 10; I++)
            {
                var D = new FsDir("level" + I.ToString("D2"), 0, 0, 0x1ED);
                Chain.Items.Add(D);
                Chain = D;
            }
            Chain.Items.Add(new FsFile("leaf.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("deep leaf\n")));
            return Fs;
        }

        [Fact]
        public void Writer_RoundTripsFullTree()
        {
            var Fs = MakeTree();
            var W = new Hammer1Writer();
            Assert.True(W.CheckFilesystem(Fs));
            W.WriteFs(Fs);
            byte[] Img = W.RawStream;
            Assert.NotNull(Img);
            Assert.Equal(Vol64M, Img.Length);
            Assert.Equal(Hammer1Format.VolumeSignature, Hammer1Format.ReadU64(Img, 0));
            Assert.Equal(Hammer1Format.BufBeg, Hammer1Format.ReadI64(Img, 24));
            Assert.Equal(Vol64M, Hammer1Format.ReadI64(Img, 32));
            Assert.Equal(7u, Hammer1Format.ReadU32(Img, 152));

            // WriteFsTo must also work through the base writer.
            var WTo = new Hammer1Writer();
            using (var Ms = new MemoryStream())
            {
                Assert.True(WTo.WriteFsTo(Ms, Fs));
                Assert.Equal(Vol64M, Ms.Length);
                Assert.Equal(Img[0], Ms.ToArray()[0]);
            }

            Assert.True(Hammer1Reader.IsHammer1(new ImageData(Img)));
            var R = new Hammer1Reader(Img);
            Assert.True(R.IsComplete);
            Assert.Equal("NYAH1", R.VolumeName);
            Assert.Equal(Vol64M, R.VolumeBytes);
            Assert.Equal(7u, R.StructureVersion);
            Assert.True(R.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(100u, U);
            Assert.Equal(200u, G);
            Assert.Equal(0x1EDu, M);
            Assert.Equal("hammer1:1", R.GetDirectoryIdentity("/"));
            Assert.Equal(18, R.ReadDir("/").Length);

            var Hello = Find(R, "hello.txt");
            Assert.Equal(10u, Hello.User);
            Assert.Equal(20u, Hello.Group);
            Assert.Equal(0x1A4u, Hello.Mode);
            Assert.Equal(FixedTime.AddSeconds(2), Hello.Modified);
            Assert.Equal("hello hammer1\n", Encoding.ASCII.GetString(R.Read("hello.txt")));
            Assert.Equal("caf\u00E9 data\n", Encoding.Latin1.GetString(R.Read("caf\u00E9.txt")));
            Assert.Equal(Pattern(100, 7, 3), R.Read("small.bin"));
            Assert.Equal(Pattern(40000), R.Read("big.bin"));
            var Big = Find(R, "big.bin");
            Assert.Equal(500u, Big.User);
            Assert.Equal(600u, Big.Group);
            Assert.Equal(0x1A0u, Big.Mode);
            Assert.Equal(FixedTime.AddMinutes(2), Big.Modified);
            Assert.Empty(R.Read("empty.bin"));
            string LongName = "long-" + new string('z', 170) + ".txt";
            Assert.Equal("long mixed name\n", Encoding.ASCII.GetString(R.Read(LongName)));

            Assert.Equal("sub/nested.txt", R.ReadLink("link.txt"));
            Assert.Equal(FixedTime.AddSeconds(4), Find(R, "link.txt").Modified);
            Assert.Equal("dir/" + new string('a', 600), R.ReadLink("longlink.txt"));
            Assert.Null(R.ReadLink("hello.txt"));

            var H1 = Find(R, "Hard1.txt");
            var H2 = Find(R, "Hard2.txt");
            var H3 = Find(R, "sub/hard3.txt");
            Assert.Equal(H1.InodeId, H2.InodeId);
            Assert.Equal(H1.InodeId, H3.InodeId);
            Assert.Equal(3u, H1.LinkCount);
            Assert.Equal(3u, H2.LinkCount);
            Assert.Equal(3u, H3.LinkCount);
            Assert.Equal("three hardlinks\n", Encoding.ASCII.GetString(R.Read("Hard1.txt")));
            Assert.Equal("three hardlinks\n", Encoding.ASCII.GetString(R.Read("Hard2.txt")));
            Assert.Equal("three hardlinks\n", Encoding.ASCII.GetString(R.Read("sub/hard3.txt")));

            Assert.Equal("nested file\n", Encoding.ASCII.GetString(R.Read("sub/nested.txt")));
            Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, R.Read("sub/deep/deep.bin"));
            Assert.Empty(R.ReadDir("emptydir"));
            Assert.Equal(40, R.ReadDir("many").Length);
            for (int I = 0; I < 40; I++)
            {
                string Name = "many/entry-" + I.ToString("D2") + "-" + new string('m', 24);
                Assert.Equal(new byte[] { (byte)I, (byte)(I ^ 0x5A) }, R.Read(Name));
            }
            string Leaf = string.Join("/", Enumerable.Range(1, 10).Select(I => "level" + I.ToString("D2"))) + "/leaf.txt";
            Assert.Equal("deep leaf\n", Encoding.ASCII.GetString(R.Read(Leaf)));

            var Char = Find(R, "tty0");
            Assert.Equal(FilesystemItemType.Character, Char.NodeType);
            Assert.Equal(4u, R.ReadDevice("tty0").Major);
            Assert.Equal(64u, R.ReadDevice("tty0").Minor);
            var Block = Find(R, "sda");
            Assert.Equal(FilesystemItemType.Block, Block.NodeType);
            Assert.Equal(8u, R.ReadDevice("sda").Major);
            Assert.Equal(1u, R.ReadDevice("sda").Minor);
            Assert.Equal(FilesystemItemType.Fifo, Find(R, "pipe").NodeType);
            Assert.Equal(FilesystemItemType.Socket, Find(R, "sock").NodeType);
            Assert.Null(R.ReadDevice("hello.txt"));
            Assert.Equal("hammer1:" + Find(R, "sub").InodeId.Value,
                R.GetDirectoryIdentity("/sub"));
            Assert.Empty(R.ReadDir("/missing"));
            Assert.Null(R.Read("/sub"));
            Assert.Null(R.Read("/missing"));

            var Imported = new LinuxFilesystem();
            new Hammer1FilesystemPlugin().GetFilesystemReader(Img).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(Pattern(40000),
                ((FsFile)Imported.Fs.GetElement("/big.bin")).Content);
            Assert.Equal("dir/" + new string('a', 600),
                ((FsLink)Imported.Fs.GetElement("/longlink.txt")).Target);
            var I1 = Imported.Fs.GetElement("/Hard1.txt");
            var I2 = Imported.Fs.GetElement("/Hard2.txt");
            var I3 = Imported.Fs.GetElement("/sub/hard3.txt");
            Assert.NotNull(I1.HardlinkId);
            Assert.Equal(I1.HardlinkId, I2.HardlinkId);
            Assert.Equal(I1.HardlinkId, I3.HardlinkId);
            Assert.Equal(4u, ((FsChar)Imported.Fs.GetElement("/tty0")).Major);
            Assert.Equal(64u, ((FsChar)Imported.Fs.GetElement("/tty0")).Minor);
        }

        [Fact]
        public void Writer_UsesCustomVolumeSizeLabelAndUndo()
        {
            var Fs = new LinuxFilesystem();
            Fs.SetFilesystemOption("hammer1", "label", "BIGVOL");
            Fs.SetFilesystemOption("hammer1", "size", Vol128M.ToString());
            Fs.SetFilesystemOption("hammer1", "undo", (16 * 1024 * 1024).ToString());
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FsFile("A.TXT", 1, 2, 0x1A4,
                Encoding.ASCII.GetBytes("big hammer1 volume")));
            var W = new Hammer1Writer();
            Assert.True(W.CheckFilesystem(Fs));
            W.WriteFs(Fs);
            byte[] Img = W.RawStream;
            Assert.Equal(Vol128M, Img.Length);
            Assert.Equal(Vol128M, Hammer1Format.ReadI64(Img, 32));
            Assert.Equal((16L * 1024 * 1024), Hammer1Format.ShortOffset(Hammer1Format.ReadU64(Img, 264 + 3 * 40 + 24)));
            var R = new Hammer1Reader(Img);
            Assert.True(R.IsComplete);
            Assert.Equal("BIGVOL", R.VolumeName);
            Assert.Equal(Vol128M, R.VolumeBytes);
            Assert.Equal("big hammer1 volume", Encoding.ASCII.GetString(R.Read("A.TXT")));
            Assert.Single(R.ReadDir("/"));

            // FsSize fallback and default label.
            var Fs2 = new LinuxFilesystem();
            Fs2.FsSize = Vol128M;
            Fs2.Fs.Root.Mode = 0x1ED;
            Fs2.Fs.Root.Items.Add(new FsFile("b.txt", 0, 0, 0x1A4, new byte[] { 65 }));
            var W2 = new Hammer1Writer();
            Assert.True(W2.CheckFilesystem(Fs2));
            W2.WriteFs(Fs2);
            Assert.Equal(Vol128M, W2.RawStream.Length);
            var R2 = new Hammer1Reader(W2.RawStream);
            Assert.Equal("HAMMER", R2.VolumeName);
            Assert.Equal(new byte[] { 65 }, R2.Read("b.txt"));
        }

        [Fact]
        public void Writer_RejectsInvalidInputAndOptions()
        {
            var Plugin = new Hammer1FilesystemPlugin();
            Func<LinuxFilesystem, bool> Check = F => Plugin.CheckFilesystem(F);
            LinuxFilesystem Make() { var F = new LinuxFilesystem(); F.Fs.Root.Mode = 0x1ED; return F; }

            Assert.False(Check(null));
            var Xattr = Make();
            Xattr.Fs.Root.Xattrs["user.test"] = new byte[] { 1 };
            Assert.False(Check(Xattr));
            var XattrFile = Make();
            var XF = new FsFile("x.txt", 0, 0, 0x1A4, Array.Empty<byte>());
            XF.Xattrs["user.test"] = new byte[] { 1 };
            XattrFile.Fs.Root.Items.Add(XF);
            Assert.False(Check(XattrFile));

            var BadNul = Make();
            BadNul.Fs.Root.Items.Add(new FsFile("bad\0name", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Check(BadNul));
            var TooLong = Make();
            TooLong.Fs.Root.Items.Add(new FsFile(new string('a', 256), 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Check(TooLong));
            var TooLongUtf8 = Make();
            TooLongUtf8.Fs.Root.Items.Add(new FsFile(new string('\u0416', 128), 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Check(TooLongUtf8));
            var Dup = Make();
            Dup.Fs.Root.Items.Add(new FsFile("dup.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Dup.Fs.Root.Items.Add(new FsFile("dup.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Check(Dup));
            var Dot = Make();
            Dot.Fs.Root.Items.Add(new FsFile("..", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Check(Dot));

            var EmptyLink = Make();
            EmptyLink.Fs.Root.Items.Add(new FsLink("link", 0, 0, 0x1FF, ""));
            Assert.False(Check(EmptyLink));
            var NulLink = Make();
            NulLink.Fs.Root.Items.Add(new FsLink("link", 0, 0, 0x1FF, "bad\0target"));
            Assert.False(Check(NulLink));
            var BigLink = Make();
            BigLink.Fs.Root.Items.Add(new FsLink("link", 0, 0, 0x1FF, new string('x', 65536)));
            Assert.False(Check(BigLink));

            var HardDir = Make();
            HardDir.Fs.Root.Items.Add(new FsDir("dh", 0, 0, 0x1ED) { HardlinkId = 5 });
            Assert.False(Check(HardDir));
            var HardType = Make();
            HardType.Fs.Root.Items.Add(new FsFile("h1", 0, 0, 0x1A4, Array.Empty<byte>()) { HardlinkId = 6 });
            HardType.Fs.Root.Items.Add(new FsLink("h2", 0, 0, 0x1FF, "x") { HardlinkId = 6 });
            Assert.False(Check(HardType));

            var Small = Make();
            Small.FsSize = 32 * 1024 * 1024;
            Assert.False(Check(Small));
            var TinySize = Make();
            TinySize.SetFilesystemOption("hammer1", "size", "1024");
            Assert.False(Check(TinySize));
            var HugeSize = Make();
            HugeSize.SetFilesystemOption("hammer1", "size", (600L * 1024 * 1024).ToString());
            Assert.False(Check(HugeSize));
            var BadUndo = Make();
            BadUndo.SetFilesystemOption("hammer1", "undo", "4194304");
            Assert.False(Check(BadUndo));
            var TooMuchUndo = Make();
            TooMuchUndo.SetFilesystemOption("hammer1", "size", Vol64M.ToString());
            TooMuchUndo.SetFilesystemOption("hammer1", "undo", (64L * 1024 * 1024).ToString());
            Assert.False(Check(TooMuchUndo));

            var BadLabel = Make();
            BadLabel.SetFilesystemOption("hammer1", "label", "");
            Assert.False(Check(BadLabel));
            var LongLabel = Make();
            LongLabel.SetFilesystemOption("hammer1", "label", new string('L', 64));
            Assert.False(Check(LongLabel));

            var Deep = Make();
            FsDir Cur = Deep.Fs.Root;
            for (int I = 0; I < 70; I++)
            {
                var D = new FsDir("d" + I, 0, 0, 0x1ED);
                Cur.Items.Add(D);
                Cur = D;
            }
            Assert.False(Check(Deep));

            var Invalid = Make();
            Invalid.Fs.Root.Items.Add(new FsFile("bad\0dup", 0, 0, 0x1A4, Array.Empty<byte>()));
            var W = new Hammer1Writer();
            Assert.False(W.CheckFilesystem(Invalid));
        }

        private static long BufBeg(byte[] Img) => Hammer1Format.ReadI64(Img, 24);
        private static long Phys(byte[] Img, ulong ZoneOff) => BufBeg(Img) + Hammer1Format.ShortOffset(ZoneOff);

        private static List<ulong> CollectLeaves(byte[] Img, ulong NodeOff)
        {
            var Leaves = new List<ulong>();
            long PhysOff = Phys(Img, NodeOff);
            byte[] Node = new byte[Hammer1Format.BtreeNodeSize];
            Buffer.BlockCopy(Img, (int)PhysOff, Node, 0, Node.Length);
            int Count = Hammer1Format.ReadI32(Node, 16);
            if (Node[20] == Hammer1Format.BtreeTypeLeaf)
            {
                Leaves.Add(NodeOff);
                return Leaves;
            }
            for (int I = 0; I < Count; I++)
            {
                var E = Hammer1InternalElm.Parse(Node, 64 + I * 64);
                Leaves.AddRange(CollectLeaves(Img, E.SubtreeOffset));
            }
            return Leaves;
        }

        private static ulong FindDataOffsetForObj(byte[] Img, long ObjId)
        {
            ulong Root = Hammer1Format.ReadU64(Img, 240);
            foreach (ulong LeafOff in CollectLeaves(Img, Root))
            {
                byte[] Node = new byte[Hammer1Format.BtreeNodeSize];
                Buffer.BlockCopy(Img, (int)Phys(Img, LeafOff), Node, 0, Node.Length);
                int Count = Hammer1Format.ReadI32(Node, 16);
                for (int I = 0; I < Count; I++)
                {
                    var E = Hammer1LeafElm.Parse(Node, 64 + I * 64);
                    if (E.Base.DeleteTid == 0 && E.Base.RecType == Hammer1Format.RectypeData &&
                        E.Base.ObjId == ObjId)
                        return E.DataOffset;
                }
            }
            return 0;
        }

        [Fact]
        public void Reader_HandlesDamagedImages()
        {
            byte[] Good = GzFixture("hammer1-empty-64m.img.gz");
            Assert.Throws<InvalidOperationException>(() => new Hammer1Reader(new byte[1024]));
            Assert.False(Hammer1Reader.IsHammer1(new ImageData(new byte[16])));

            byte[] BadSig = (byte[])Good.Clone();
            BadSig[0] ^= 0xFF;
            Assert.False(Hammer1Reader.IsHammer1(new ImageData(BadSig)));
            Assert.Throws<InvalidOperationException>(() => new Hammer1Reader(BadSig));

            byte[] BadGeom = (byte[])Good.Clone();
            Hammer1Format.WriteI64(BadGeom, 32, Vol64M + 1024 * 1024);
            Assert.Throws<InvalidOperationException>(() => new Hammer1Reader(BadGeom));

            // Corrupt the B-tree root CRC in the real empty fixture (phys
            // offset is BufBeg + low 52 bits of vol0_btree_root).
            byte[] BadRoot = (byte[])Good.Clone();
            ulong RootOff = Hammer1Format.ReadU64(Good, 240);
            int RootPhys = (int)Phys(Good, RootOff);
            BadRoot[RootPhys + 100] ^= 0xFF;
            Assert.Throws<InvalidOperationException>(() => new Hammer1Reader(BadRoot));

            // Writer image with corrupt root inode data CRC: reader still opens
            // but reports incomplete.
            var Fs = MakeTree();
            var W = new Hammer1Writer();
            Assert.True(W.CheckFilesystem(Fs));
            W.WriteFs(Fs);
            byte[] Written = (byte[])W.RawStream.Clone();
            var Leaves = CollectLeaves(Written, Hammer1Format.ReadU64(Written, 240));
            Assert.True(Leaves.Count >= 2);
            // Corrupt a non-root leaf node CRC: the root inode stays reachable,
            // completeness drops.
            byte[] BadLeaf = (byte[])Written.Clone();
            int LeafPhys = (int)Phys(Written, Leaves[Leaves.Count - 1]);
            BadLeaf[LeafPhys + 200] ^= 0xFF;
            var RLeaf = new Hammer1Reader(BadLeaf);
            Assert.False(RLeaf.IsComplete);
            Assert.Equal("hello hammer1\n", Encoding.ASCII.GetString(RLeaf.Read("hello.txt")));

            // Corrupt the root inode data (object id 1, first record).
            byte[] BadInode = (byte[])Written.Clone();
            byte[] FirstLeaf = new byte[Hammer1Format.BtreeNodeSize];
            Buffer.BlockCopy(Written, (int)Phys(Written, Leaves[0]), FirstLeaf, 0, FirstLeaf.Length);
            var InoElm = Hammer1LeafElm.Parse(FirstLeaf, 64);
            int InoPhys = (int)Phys(Written, InoElm.DataOffset);
            BadInode[InoPhys + 10] ^= 0xFF;
            var RIno = new Hammer1Reader(BadInode);
            Assert.False(RIno.IsComplete);

            // Corrupt hello.txt data record (object 2): loaded lazily.
            ulong DataOff = FindDataOffsetForObj(Written, 2);
            Assert.NotEqual(0UL, DataOff);
            byte[] BadData = (byte[])Written.Clone();
            int DataPhys = (int)Phys(Written, DataOff);
            BadData[DataPhys + 1] ^= 0xFF;
            var RData = new Hammer1Reader(BadData);
            Assert.True(RData.IsComplete);
            byte[] Corrupt = RData.Read("hello.txt");
            Assert.NotNull(Corrupt);
            Assert.Equal("hello hammer1\n".Length, Corrupt.Length);
            Assert.False(RData.IsComplete);
            Assert.NotEqual(Encoding.ASCII.GetBytes("hello hammer1\n"), Corrupt);
        }

        [Fact]
        public void Pipeline_InspectsAndLoadsHammer1()
        {
            byte[] Image = GzFixture("hammer1-independent.img.gz");
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new Hammer1FilesystemPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("hammer1.img", Image, "hammer1.img");
            Assert.Equal("hammer1", Root.Format);
            var Blob = new BaseImageBlob();
            Assert.True(new ImagePipeline(Proc.Plugins, Blob).Load(Image, "hammer1.img"));
            var Fs = Blob.GetFilesystem();
            Assert.NotNull(Fs);
            Assert.Equal("hammer1", Fs.FilesystemFormat);
            Assert.Equal("hello hammer1\n",
                Encoding.ASCII.GetString(((FsFile)Fs.GetElement("/hello.txt")).Content));
            Assert.Equal("sub/nested.txt", ((FsLink)Fs.GetElement("/link.txt")).Target);
        }
    }
}


