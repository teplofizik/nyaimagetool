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
    public class RofsTests
    {
        private static readonly DateTime FixedTime =
            new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        private static byte[] GzFixture(string Name)
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "rofs", Name);
            Assert.True(System.IO.File.Exists(Path), "Missing fixture " + Path);
            using var Stream = System.IO.File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static byte[] Pattern(int Length, int Mul = 13, int Add = 7) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * Mul + Add) & 255)).ToArray();

        private static FilesystemEntry Find(IFilesystemReader Reader, string Path)
        {
            string Norm = Path.Trim('/');
            int Slash = Norm.LastIndexOf('/');
            string Dir = Slash < 0 ? "/" : "/" + Norm.Substring(0, Slash);
            string Name = Slash < 0 ? Norm : Norm.Substring(Slash + 1);
            return Reader.ReadDir(Dir).Single(E => E.ShortName == Name);
        }

        [Fact]
        public void Reader_ReadsOfficialRofsBuildFixture()
        {
            byte[] Image = GzFixture("rofs-build202.rofs.gz");
            Assert.Equal(3848, Image.Length);
            Assert.True(RofsReader.IsRofs(new ImageData(Image)));
            Assert.False(RofsReader.IsRofs(new ImageData(new byte[32])));
            Assert.False(RofsReader.IsRofs(new ImageData(new byte[3848])));

            var Plugin = new RofsFilesystemPlugin();
            Assert.Equal("rofs", Plugin.Format);
            Assert.Contains("rofs2", Plugin.Aliases);
            Assert.Contains("symbian", Plugin.Aliases);
            Assert.Contains("epoc", Plugin.Aliases);
            Assert.True(Plugin.SupportRead);
            Assert.True(Plugin.SupportWrite);
            Assert.True(Plugin.DetectFilesystem(new ImageData(Image)));
            Assert.Contains(Plugin.Options, O => O.Name == "maxsize");
            Assert.Contains(Plugin.Options, O => O.Name == "version");
            Assert.Contains(Plugin.Options, O => O.Name == "time");

            var R = new RofsReader(Image);
            Assert.True(R.IsComplete);
            Assert.Equal("ROFS", R.Magic);
            Assert.Equal(0x200, R.FormatVersion);
            Assert.Equal(3848u, R.ImageSize);
            Assert.Equal(0x400000u, R.MaxImageSize);
            Assert.Equal(0u, R.Checksum);
            Assert.Equal(3848L, R.VolumeBytes);
            Assert.Equal("rofs:48", R.GetDirectoryIdentity("/"));
            Assert.NotEqual(DateTime.MinValue, R.ImageTime);
            Assert.True(R.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0u, U);
            Assert.Equal(0u, G);
            Assert.Equal(0x1EDu, M);

            var Root = R.ReadDir("/");
            Assert.Equal(7, Root.Length);
            Assert.Equal(new[] { "aaa", "sub", "zzz", "alpha.bin", "empty.txt", "hello.txt", "large.bin" },
                Root.Select(E => E.ShortName).ToArray());
            Assert.All(Root.Where(E => E.NodeType == FilesystemItemType.Directory),
                E => Assert.Equal(0x1EDu, E.Mode));
            Assert.All(Root.Where(E => E.NodeType == FilesystemItemType.File),
                E => Assert.Equal(0x124u, E.Mode));
            Assert.Equal(new[] { "deep", "note.txt" }, R.ReadDir("/sub").Select(E => E.ShortName).ToArray());
            Assert.Equal(new[] { "data.bin" }, R.ReadDir("/sub/deep").Select(E => E.ShortName).ToArray());
            Assert.Equal(new[] { "x" }, R.ReadDir("/aaa").Select(E => E.ShortName).ToArray());
            Assert.Equal(new[] { "y.txt" }, R.ReadDir("/zzz").Select(E => E.ShortName).ToArray());
            Assert.Empty(R.ReadDir("/missing"));

            Assert.Equal("Hello Symbian ROFS!", Encoding.ASCII.GetString(R.Read("hello.txt")));
            Assert.Equal(Pattern(40, 1, 65), R.Read("alpha.bin"));
            Assert.Equal(Pattern(3000, 37, 11), R.Read("large.bin"));
            Assert.Empty(R.Read("empty.txt"));
            Assert.Equal("Nested note", Encoding.ASCII.GetString(R.Read("/sub/note.txt")));
            Assert.Equal(Enumerable.Repeat((byte)'D', 100).ToArray(), R.Read("sub/deep/data.bin"));
            Assert.Equal("x", Encoding.ASCII.GetString(R.Read("aaa/x")));
            Assert.Equal("yy", Encoding.ASCII.GetString(R.Read("zzz/y.txt")));
            Assert.Null(R.Read("missing"));
            Assert.Null(R.Read("sub"));
            Assert.Null(R.ReadLink("hello.txt"));
            Assert.Null(R.ReadDevice("hello.txt"));

            var Hello = Find(R, "hello.txt");
            Assert.Equal(19u, Hello.Size);
            Assert.Equal(R.ImageTime, Hello.Modified);
            Assert.Equal(3000u, Find(R, "large.bin").Size);
            Assert.Equal(0u, Find(R, "empty.txt").Size);
            Assert.Equal("rofs:48", R.GetDirectoryIdentity("/"));
            Assert.NotEqual(R.GetDirectoryIdentity("/"), R.GetDirectoryIdentity("/sub"));
            Assert.Null(R.GetDirectoryIdentity("/hello.txt"));
            Assert.Null(R.GetDirectoryIdentity("/missing"));

            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal("Hello Symbian ROFS!", Encoding.ASCII.GetString(R.Read("hello.txt")));
            Assert.Equal(Pattern(3000, 37, 11),
                ((FsFile)Imported.Fs.GetElement("/large.bin")).Content);
        }

        [Fact]
        public void Reader_ReadsIndependentPythonFixture()
        {
            byte[] Image = GzFixture("rofs-independent.rofs.gz");
            Assert.Equal(6012, Image.Length);
            Assert.True(RofsReader.IsRofs(new ImageData(Image)));
            Assert.True(new RofsFilesystemPlugin().DetectFilesystem(new ImageData(Image)));

            var R = new RofsReader(Image);
            Assert.True(R.IsComplete);
            Assert.Equal("ROFS", R.Magic);
            Assert.Equal(0x200, R.FormatVersion);
            Assert.Equal((byte)1, R.VersionMajor);
            Assert.Equal((byte)2, R.VersionMinor);
            Assert.Equal((ushort)3, R.VersionBuild);
            Assert.Equal(FixedTime, R.ImageTime);
            Assert.Equal(6012u, R.ImageSize);

            var Root = R.ReadDir("/");
            Assert.Equal(new[] { "bin", "docs", "emptydir", "many", "\u0414\u0430\u043d\u043d\u044b\u0435",
                "alpha.bin", "caf\u00e9.txt", "empty", "Hello.TXT", "pattern.bin", "tiny", "Zeta.BIN" },
                Root.Select(E => E.ShortName).ToArray());
            Assert.All(Root, E => Assert.Equal(FixedTime, E.Modified));
            Assert.Equal(new[] { "deep", "manual.txt", "readme.txt", "\u0413\u0438\u0434.txt" },
                R.ReadDir("/docs").Select(E => E.ShortName).ToArray());
            Assert.Equal(new[] { "nested" }, R.ReadDir("/docs/deep").Select(E => E.ShortName).ToArray());
            Assert.Empty(R.ReadDir("/emptydir"));

            Assert.Equal("Hello Symbian ROFS from Python!\n", Encoding.ASCII.GetString(R.Read("Hello.TXT")));
            Assert.Equal(bytes(0, 40), R.Read("alpha.bin"));
            Assert.Empty(R.Read("empty"));
            Assert.Equal(Pattern(3000, 37, 11), R.Read("pattern.bin"));
            Assert.Equal(Pattern(700, 13, 7), R.Read("Zeta.BIN"));
            Assert.Equal("caf\u00e9 data\n", Encoding.UTF8.GetString(R.Read("caf\u00e9.txt")));
            Assert.Equal("ROFS documentation example file.\n", Encoding.ASCII.GetString(R.Read("docs/readme.txt")));
            Assert.Equal("\u0421\u043f\u0440\u0430\u0432\u043a\u0430 ROFS\n",
                Encoding.UTF8.GetString(R.Read("docs/\u0413\u0438\u0434.txt")));
            Assert.Empty(R.Read("docs/manual.txt"));
            Assert.Equal(Pattern(40, 3, 9), R.Read("docs/deep/nested/leaf.bin"));
            Assert.Equal(Pattern(130, 5, 1), R.Read("bin/tool"));
            Assert.Equal("unicode file\n", Encoding.UTF8.GetString(R.Read("\u0414\u0430\u043d\u043d\u044b\u0435/\u0441\u043f\u0440\u0430\u0432\u043a\u0430.txt")));
            Assert.Equal(12, R.ReadDir("/many").Length);
            for (int I = 0; I < 12; I++)
                Assert.Equal(new byte[] { (byte)I, (byte)(I ^ 0x5A) }, R.Read("many/entry-" + I.ToString("D2") + ".txt"));
            Assert.Null(R.Read("many/entry-12.txt"));
            Assert.Equal(0x124u, Find(R, "pattern.bin").Mode);
            Assert.Equal(0x1EDu, Find(R, "docs").Mode);
        }

        private static byte[] bytes(int Start, int Count) =>
            Enumerable.Range(Start, Count).Select(I => (byte)I).ToArray();

        [Fact]
        public void Reader_ReadsLegacyRoflFixture()
        {
            byte[] Image = GzFixture("rofs-independent-legacy.rofs.gz");
            Assert.Equal(5508, Image.Length);
            Assert.True(RofsReader.IsRofs(new ImageData(Image)));
            var R = new RofsReader(Image);
            Assert.True(R.IsComplete);
            Assert.Equal("ROFL", R.Magic);
            Assert.Equal(0x100, R.FormatVersion);
            Assert.Equal(FixedTime, R.ImageTime);
            Assert.Equal((byte)1, R.VersionMajor);
            Assert.Equal((byte)2, R.VersionMinor);
            Assert.Equal((ushort)3, R.VersionBuild);
            Assert.Equal(12, R.ReadDir("/").Length);
            Assert.Equal("Hello Symbian ROFS from Python!\n", Encoding.ASCII.GetString(R.Read("Hello.TXT")));
            Assert.Equal(Pattern(3000, 37, 11), R.Read("pattern.bin"));
            Assert.Equal(Pattern(130, 5, 1), R.Read("bin/tool"));
            Assert.Equal("unicode file\n", Encoding.UTF8.GetString(R.Read("\u0414\u0430\u043d\u043d\u044b\u0435/\u0441\u043f\u0440\u0430\u0432\u043a\u0430.txt")));
            Assert.Equal("ROFS documentation example file.\n", Encoding.ASCII.GetString(R.Read("docs/readme.txt")));
            Assert.Null(R.Read("missing"));
            Assert.Equal(0x124u, Find(R, "tiny").Mode);
        }

        private static LinuxFilesystem MakeTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.SetFilesystemOption("rofs", "maxsize", "8388608");
            Fs.SetFilesystemOption("rofs", "version", "2.3.4");
            Fs.SetFilesystemOption("rofs", "time", "2024-01-02T03:04:05Z");
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FsFile("Hello.TXT", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("Hello Symbian ROFS from Python!\n")));
            Fs.Fs.Root.Items.Add(new FsFile("alpha.bin", 0, 0, 0x1A4, bytes(0, 40)));
            Fs.Fs.Root.Items.Add(new FsFile("empty", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FsFile("pattern.bin", 0, 0, 0x1A4, Pattern(3000, 37, 11)));
            Fs.Fs.Root.Items.Add(new FsFile("tiny", 0, 0, 0x1A4, new byte[] { (byte)'x' }));
            Fs.Fs.Root.Items.Add(new FsFile("Zeta.BIN", 0, 0, 0x1A4, Pattern(700, 13, 7)));
            Fs.Fs.Root.Items.Add(new FsFile("caf\u00e9.txt", 0, 0, 0x1A4,
                Encoding.UTF8.GetBytes("caf\u00e9 data\n")));
            string LongName = "long-" + new string('L', 246) + ".txt";
            Assert.Equal(255, LongName.Length);
            Fs.Fs.Root.Items.Add(new FsFile(LongName, 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("long name\n")));

            var Bin = new FsDir("bin", 0, 0, 0x1ED);
            Bin.Items.Add(new FsFile("bin/ro.sh", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("#!/bin/sh\necho ro\n")));
            Bin.Items.Add(new FsFile("bin/tool", 0, 0, 0x1A4, Pattern(130, 5, 1)));
            Bin.Items.Add(new FsFile("bin/empty.bin", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(Bin);

            var Docs = new FsDir("docs", 0, 0, 0x1ED);
            Docs.Items.Add(new FsFile("docs/readme.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("ROFS documentation example file.\n")));
            Docs.Items.Add(new FsFile("docs/\u0413\u0438\u0434.txt", 0, 0, 0x1A4,
                Encoding.UTF8.GetBytes("\u0421\u043f\u0440\u0430\u0432\u043a\u0430 ROFS\n")));
            Docs.Items.Add(new FsFile("docs/manual.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            var Nested = new FsDir("docs/deep/nested", 0, 0, 0x1ED);
            Nested.Items.Add(new FsFile("docs/deep/nested/leaf.bin", 0, 0, 0x1A4, Pattern(40, 3, 9)));
            var Deep = new FsDir("docs/deep", 0, 0, 0x1ED);
            Deep.Items.Add(Nested);
            Docs.Items.Add(Deep);
            Fs.Fs.Root.Items.Add(Docs);

            var Many = new FsDir("many", 0, 0, 0x1ED);
            for (int I = 0; I < 12; I++)
                Many.Items.Add(new FsFile("many/entry-" + I.ToString("D2") + ".txt", 0, 0, 0x1A4,
                    new byte[] { (byte)I, (byte)(I ^ 0x5A) }));
            Fs.Fs.Root.Items.Add(Many);

            var Data = new FsDir("\u0414\u0430\u043d\u043d\u044b\u0435", 0, 0, 0x1ED);
            Data.Items.Add(new FsFile("\u0414\u0430\u043d\u043d\u044b\u0435/\u0441\u043f\u0440\u0430\u0432\u043a\u0430.txt", 0, 0, 0x1A4,
                Encoding.UTF8.GetBytes("unicode file\n")));
            Fs.Fs.Root.Items.Add(Data);
            Fs.Fs.Root.Items.Add(new FsDir("emptydir", 0, 0, 0x1ED));
            return Fs;
        }

        [Fact]
        public void Writer_RoundTripsFullTree()
        {
            var Fs = MakeTree();
            var W = new RofsWriter();
            Assert.True(W.CheckFilesystem(Fs));
            W.WriteFs(Fs);
            byte[] Img = W.RawStream;
            Assert.NotNull(Img);
            Assert.Equal(0x52, Img[0]);
            Assert.Equal(0x4F, Img[1]);
            Assert.Equal(0x46, Img[2]);
            Assert.Equal(0x53, Img[3]);
            Assert.Equal(0x30, Img[4]);
            Assert.Equal(0xFF, Img[5]);
            Assert.Equal(0x200, RofsFormat.ReadU16(Img, 6));
            Assert.Equal(48u, RofsFormat.ReadU32(Img, 8));
            Assert.Equal(8388608u, RofsFormat.ReadU32(Img, 44));
            Assert.Equal((uint)Img.Length, RofsFormat.ReadU32(Img, 36));
            Assert.Equal(0u, RofsFormat.ReadU32(Img, 40));

            // Base writer stream path.
            var WTo = new RofsWriter();
            using (var Ms = new MemoryStream())
            {
                Assert.True(WTo.WriteFsTo(Ms, Fs));
                Assert.Equal(Img.Length, Ms.Length);
                Assert.Equal((byte)'R', Ms.ToArray()[0]);
            }

            Assert.True(RofsReader.IsRofs(new ImageData(Img)));
            var R = new RofsReader(Img);
            Assert.True(R.IsComplete);
            Assert.Equal("ROFS", R.Magic);
            Assert.Equal(0x200, R.FormatVersion);
            Assert.Equal((byte)2, R.VersionMajor);
            Assert.Equal((byte)3, R.VersionMinor);
            Assert.Equal((ushort)4, R.VersionBuild);
            Assert.Equal(FixedTime, R.ImageTime);
            Assert.Equal(0x800000u, R.MaxImageSize);
            Assert.Equal((uint)Img.Length, R.ImageSize);
            Assert.Equal(13, R.ReadDir("/").Length);

            Assert.Equal("Hello Symbian ROFS from Python!\n", Encoding.ASCII.GetString(R.Read("Hello.TXT")));
            Assert.Equal(bytes(0, 40), R.Read("alpha.bin"));
            Assert.Empty(R.Read("empty"));
            Assert.Equal(Pattern(3000, 37, 11), R.Read("pattern.bin"));
            Assert.Equal(Pattern(700, 13, 7), R.Read("Zeta.BIN"));
            Assert.Equal("caf\u00e9 data\n", Encoding.UTF8.GetString(R.Read("caf\u00e9.txt")));
            string LongName = "long-" + new string('L', 246) + ".txt";
            Assert.Equal("long name\n", Encoding.ASCII.GetString(R.Read(LongName)));
            Assert.Equal(255, Find(R, LongName).ShortName.Length);
            Assert.Equal("ROFS documentation example file.\n", Encoding.ASCII.GetString(R.Read("docs/readme.txt")));
            Assert.Equal("\u0421\u043f\u0440\u0430\u0432\u043a\u0430 ROFS\n",
                Encoding.UTF8.GetString(R.Read("docs/\u0413\u0438\u0434.txt")));
            Assert.Empty(R.Read("docs/manual.txt"));
            Assert.Equal(Pattern(40, 3, 9), R.Read("docs/deep/nested/leaf.bin"));
            Assert.Equal(Pattern(130, 5, 1), R.Read("bin/tool"));
            Assert.Equal("unicode file\n", Encoding.UTF8.GetString(R.Read("\u0414\u0430\u043d\u043d\u044b\u0435/\u0441\u043f\u0440\u0430\u0432\u043a\u0430.txt")));
            Assert.Equal(12, R.ReadDir("/many").Length);
            for (int I = 0; I < 12; I++)
                Assert.Equal(new byte[] { (byte)I, (byte)(I ^ 0x5A) }, R.Read("many/entry-" + I.ToString("D2") + ".txt"));
            Assert.Empty(R.ReadDir("/emptydir"));
            Assert.Empty(R.ReadDir("/missing"));
            Assert.Null(R.Read("missing"));
            Assert.All(R.ReadDir("/bin").Where(E => E.NodeType == FilesystemItemType.File),
                E => Assert.Equal(0x124u, E.Mode));
            Assert.All(R.ReadDir("/").Where(E => E.NodeType == FilesystemItemType.Directory),
                E => Assert.Equal(0x1EDu, E.Mode));
            Assert.All(R.ReadDir("/").Where(E => E.NodeType == FilesystemItemType.File),
                E => Assert.Equal(FixedTime, E.Modified));

            var Imported = new LinuxFilesystem();
            new RofsFilesystemPlugin().GetFilesystemReader(Img).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(Pattern(3000, 37, 11),
                ((FsFile)Imported.Fs.GetElement("/pattern.bin")).Content);
            Assert.Equal("long name\n",
                Encoding.ASCII.GetString(((FsFile)Imported.Fs.GetElement("/" + LongName)).Content));
        }

        [Fact]
        public void Writer_WritesEmptyImage()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;
            var W = new RofsWriter();
            Assert.True(W.CheckFilesystem(Fs));
            W.WriteFs(Fs);
            byte[] Img = W.RawStream;
            Assert.NotNull(Img);
            Assert.True(Img.Length >= 64);
            Assert.True(RofsReader.IsRofs(new ImageData(Img)));
            var R = new RofsReader(Img);
            Assert.True(R.IsComplete);
            Assert.Empty(R.ReadDir("/"));
            Assert.Equal("rofs:48", R.GetDirectoryIdentity("/"));
        }

        [Fact]
        public void Writer_RejectsInvalidInputAndOptions()
        {
            var Plugin = new RofsFilesystemPlugin();
            Func<LinuxFilesystem, bool> Check = F => Plugin.CheckFilesystem(F);
            LinuxFilesystem Make() { var F = new LinuxFilesystem(); F.Fs.Root.Mode = 0x1ED; return F; }

            Assert.False(Check(null));
            foreach (var Item in new FilesystemItem[]
            {
                new FsLink("link", 0, 0, 0x1FF, "target"),
                new FsChar("tty", 0, 0, 0x1A4),
                new FsBlock("blk", 0, 0, 0x1A4),
                new FsFifo("fifo", 0, 0, 0x1A4),
                new FsSocket("sock", 0, 0, 0x1A4)
            })
            {
                var F = Make();
                F.Fs.Root.Items.Add(Item);
                Assert.False(Check(F));
            }

            var RootXattr = Make();
            RootXattr.Fs.Root.Xattrs["user.test"] = new byte[] { 1 };
            Assert.False(Check(RootXattr));
            var FileXattr = Make();
            var XF = new FsFile("x.txt", 0, 0, 0x1A4, Array.Empty<byte>());
            XF.Xattrs["user.test"] = new byte[] { 1 };
            FileXattr.Fs.Root.Items.Add(XF);
            Assert.False(Check(FileXattr));

            var BadNul = Make();
            BadNul.Fs.Root.Items.Add(new FsFile("bad\0name", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Check(BadNul));
            var Dot = Make();
            Dot.Fs.Root.Items.Add(new FsFile("..", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Check(Dot));
            var TooLong = Make();
            TooLong.Fs.Root.Items.Add(new FsFile(new string('a', 256), 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Check(TooLong));
            var Dup = Make();
            Dup.Fs.Root.Items.Add(new FsFile("dup.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Dup.Fs.Root.Items.Add(new FsFile("dup.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Check(Dup));
            var DupFolded = Make();
            DupFolded.Fs.Root.Items.Add(new FsFile("Dup.TXT", 0, 0, 0x1A4, Array.Empty<byte>()));
            DupFolded.Fs.Root.Items.Add(new FsFile("dup.txt", 0, 0, 0x1A4, new byte[] { 1 }));
            Assert.False(Check(DupFolded));
            var DirFileSame = Make();
            DirFileSame.Fs.Root.Items.Add(new FsDir("same", 0, 0, 0x1ED));
            DirFileSame.Fs.Root.Items.Add(new FsFile("SAME", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Check(DirFileSame));

            var BadMax = Make();
            BadMax.SetFilesystemOption("rofs", "maxsize", "1024");
            BadMax.Fs.Root.Items.Add(new FsFile("hello.txt", 0, 0, 0x1A4, Pattern(3000)));
            Assert.False(Check(BadMax));
            var BadMaxText = Make();
            BadMaxText.SetFilesystemOption("rofs", "maxsize", "nope");
            Assert.False(Check(BadMaxText));
            var BadVersion = Make();
            BadVersion.SetFilesystemOption("rofs", "version", "1");
            Assert.False(Check(BadVersion));
            var BadVersionRange = Make();
            BadVersionRange.SetFilesystemOption("rofs", "version", "256.0.0");
            Assert.False(Check(BadVersionRange));
            var BadTime = Make();
            BadTime.SetFilesystemOption("rofs", "time", "not-a-time");
            Assert.False(Check(BadTime));

            var Deep = Make();
            FsDir Cur = Deep.Fs.Root;
            for (int I = 0; I < 66; I++)
            {
                var D = new FsDir("d" + I, 0, 0, 0x1ED);
                Cur.Items.Add(D);
                Cur = D;
            }
            Assert.False(Check(Deep));

            var HardDir = Make();
            HardDir.Fs.Root.Items.Add(new FsDir("dh", 0, 0, 0x1ED) { HardlinkId = 5 });
            Assert.False(Check(HardDir));

            var EmptyName = Make();
            EmptyName.Fs.Root.Items.Add(new FsFile("", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Check(EmptyName));

            // A hardlinked file is duplicated as a normal file; this is supported.
            var HardFile = Make();
            HardFile.Fs.Root.Items.Add(new FsFile("h1", 0, 0, 0x1A4, new byte[] { 1 }) { HardlinkId = 6 });
            HardFile.Fs.Root.Items.Add(new FsFile("h2", 0, 0, 0x1A4, new byte[] { 1 }) { HardlinkId = 6 });
            Assert.True(Check(HardFile));
        }

        private static int FindUtf16(byte[] Data, string Name)
        {
            byte[] Needle = Encoding.Unicode.GetBytes(Name);
            for (int I = 0; I <= Data.Length - Needle.Length; I++)
            {
                bool Ok = true;
                for (int J = 0; J < Needle.Length; J++)
                    if (Data[I + J] != Needle[J]) { Ok = false; break; }
                if (Ok)
                    return I;
            }
            return -1;
        }

        [Fact]
        public void Reader_HandlesDamagedImages()
        {
            byte[] Good = GzFixture("rofs-build202.rofs.gz");
            Assert.Throws<InvalidOperationException>(() => new RofsReader(new byte[32]));
            Assert.Throws<InvalidOperationException>(() => new RofsReader(null));
            Assert.False(RofsReader.IsRofs(new ImageData(new byte[8])));

            byte[] BadMagic = (byte[])Good.Clone();
            BadMagic[0] = (byte)'X';
            Assert.False(RofsReader.IsRofs(new ImageData(BadMagic)));
            Assert.Throws<InvalidOperationException>(() => new RofsReader(BadMagic));

            byte[] BadVersion = (byte[])Good.Clone();
            RofsFormat.WriteU16(BadVersion, 6, 0x201);
            Assert.False(RofsReader.IsRofs(new ImageData(BadVersion)));
            Assert.Throws<InvalidOperationException>(() => new RofsReader(BadVersion));

            byte[] BadTree = (byte[])Good.Clone();
            RofsFormat.WriteU32(BadTree, 8, 0xFFFFFF00);
            Assert.False(RofsReader.IsRofs(new ImageData(BadTree)));
            Assert.Throws<InvalidOperationException>(() => new RofsReader(BadTree));

            byte[] BadOverlap = (byte[])Good.Clone();
            RofsFormat.WriteU32(BadOverlap, 16, 0x40);
            Assert.False(RofsReader.IsRofs(new ImageData(BadOverlap)));

            // Truncating the final padding byte leaves the header image_size larger than the file.
            byte[] Truncated = Good.Take(Good.Length - 1).ToArray();
            Assert.False(RofsReader.IsRofs(new ImageData(Truncated)));
            var RT = new RofsReader(Truncated);
            Assert.False(RT.IsComplete);
            Assert.Equal("Hello Symbian ROFS!", Encoding.ASCII.GetString(RT.Read("hello.txt")));

            // Break the sort-table offset of the root "sub" entry: other entries still parse,
            // the subdirectory is skipped and completeness drops.
            byte[] BadSort = (byte[])Good.Clone();
            ushort RootStruct = RofsFormat.ReadU16(Good, 0x30);
            RofsFormat.WriteU16(BadSort, 0x30 + RootStruct + 4 + 2, 0xFFFF);
            var RS = new RofsReader(BadSort);
            Assert.False(RS.IsComplete);
            Assert.Equal(6, RS.ReadDir("/").Length); // aaa, zzz + four files
            Assert.Empty(RS.ReadDir("/sub"));
            Assert.Null(RS.Read("sub/note.txt"));
            Assert.Equal("x", Encoding.ASCII.GetString(RS.Read("aaa/x")));
            Assert.Equal("yy", Encoding.ASCII.GetString(RS.Read("zzz/y.txt")));

            // Break large.bin's content address: entry stays listed but data is unavailable.
            byte[] BadContent = (byte[])Good.Clone();
            int NameAt = FindUtf16(BadContent, "large.bin");
            Assert.True(NameAt >= 30);
            RofsFormat.WriteU32(BadContent, NameAt - 30 + 24, 0xFFFF0000);
            var RC = new RofsReader(BadContent);
            Assert.False(RC.IsComplete);
            Assert.Equal("Hello Symbian ROFS!", Encoding.ASCII.GetString(RC.Read("hello.txt")));
            Assert.Null(RC.Read("large.bin"));
            Assert.NotNull(Find(RC, "large.bin"));

            // A zero entry struct size makes the entry invalid.
            byte[] BadEntry = (byte[])Good.Clone();
            int HelloNameAt = FindUtf16(BadEntry, "hello.txt");
            RofsFormat.WriteU16(BadEntry, HelloNameAt - 30, 0);
            var RE = new RofsReader(BadEntry);
            Assert.False(RE.IsComplete);
            Assert.Null(RE.Read("hello.txt"));
            Assert.Equal("Nested note", Encoding.ASCII.GetString(RE.Read("sub/note.txt")));
        }

        [Fact]
        public void Pipeline_StoresAndLoadsRofs()
        {
            string Input = Path.Combine(Path.GetTempPath(), "nyafs_rofs_input.rofs");
            string Output = Path.Combine(Path.GetTempPath(), "nyafs_rofs_output.rofs");
            try
            {
                File.WriteAllBytes(Input, GzFixture("rofs-independent.rofs.gz"));
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new RofsFilesystemPlugin());
                Proc.Process(Parser.ParseScript("load-rofs", new[] { "load \"" + Input + "\"" }));
                var Loaded = Proc.GetFs();
                Assert.NotNull(Loaded);
                Assert.True(Loaded.Loaded);
                Assert.Equal("rofs", Loaded.FilesystemFormat);
                Assert.Equal("Hello Symbian ROFS from Python!\n",
                    Encoding.ASCII.GetString(((FsFile)Loaded.Fs.GetElement("/Hello.TXT")).Content));
                Assert.Equal(Pattern(3000, 37, 11),
                    ((FsFile)Loaded.Fs.GetElement("/pattern.bin")).Content);
                Assert.Equal("unicode file\n",
                    Encoding.UTF8.GetString(((FsFile)Loaded.Fs.GetElement("/\u0414\u0430\u043d\u043d\u044b\u0435/\u0441\u043f\u0440\u0430\u0432\u043a\u0430.txt")).Content));

                Proc.Process(Parser.ParseScript("store-rofs", new[]
                {
                    "set ramfs rofs.version 4.5.6",
                    "set ramfs rofs.time 2024-01-02T03:04:05Z",
                    "set ramfs rofs.maxsize 8388608",
                    "store \"" + Output + "\" ramfs rofs"
                }));
                Assert.True(File.Exists(Output));
                byte[] Stored = File.ReadAllBytes(Output);
                Assert.True(RofsReader.IsRofs(new ImageData(Stored)));
                var R = new RofsReader(Stored);
                Assert.True(R.IsComplete);
                Assert.Equal((byte)4, R.VersionMajor);
                Assert.Equal((byte)5, R.VersionMinor);
                Assert.Equal((ushort)6, R.VersionBuild);
                Assert.Equal(FixedTime, R.ImageTime);
                Assert.Equal(8388608u, R.MaxImageSize);
                Assert.Equal("Hello Symbian ROFS from Python!\n",
                    Encoding.ASCII.GetString(R.Read("Hello.TXT")));
                Assert.Equal(Pattern(3000, 37, 11), R.Read("pattern.bin"));
                Assert.Equal("unicode file\n",
                    Encoding.UTF8.GetString(R.Read("\u0414\u0430\u043d\u043d\u044b\u0435/\u0441\u043f\u0440\u0430\u0432\u043a\u0430.txt")));
                Assert.Equal(Pattern(40, 3, 9), R.Read("docs/deep/nested/leaf.bin"));
            }
            finally
            {
                if (File.Exists(Input)) File.Delete(Input);
                if (File.Exists(Output)) File.Delete(Output);
            }
        }

        [Fact]
        public void Pipeline_InspectsAndLoadsRofs()
        {
            byte[] Image = GzFixture("rofs-independent.rofs.gz");
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new RofsFilesystemPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("rofs.img", Image, "rofs.img");
            Assert.Equal("rofs", Root.Format);
            var Blob = new BaseImageBlob();
            Assert.True(new ImagePipeline(Proc.Plugins, Blob).Load(Image, "rofs.img"));
            var Fs = Blob.GetFilesystem();
            Assert.NotNull(Fs);
            Assert.Equal("rofs", Fs.FilesystemFormat);
            Assert.Equal("Hello Symbian ROFS from Python!\n",
                Encoding.ASCII.GetString(((FsFile)Fs.GetElement("/Hello.TXT")).Content));
            Assert.Equal(Pattern(3000, 37, 11),
                ((FsFile)Fs.GetElement("/pattern.bin")).Content);
        }
    }
}
