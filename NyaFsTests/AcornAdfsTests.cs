using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFsAncientFs;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using FLink = NyaFs.Filesystem.Universal.Items.SymLink;

namespace NyaFsTests
{
    public class AcornAdfsTests
    {
        private static byte[] Fixture()
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "adfs", "adfs-test.adf");
            Assert.True(System.IO.File.Exists(Path), "Missing fixture " + Path);
            return System.IO.File.ReadAllBytes(Path);
        }

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 17 + 5) & 0xFF)).ToArray();

        private static byte[] Le32(uint Value) => new[]
        {
            (byte)Value, (byte)(Value >> 8), (byte)(Value >> 16), (byte)(Value >> 24)
        };

        [Fact]
        public void Reader_Reads_BeebToolsFixture()
        {
            var Data = Fixture();
            Assert.True(AcornAdfsReader.IsAcornAdfs(Data, "adfs-test.adf"));
            var Plugin = new AcornAdfsFilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data, "adfs-test.adf")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[4096])));

            var Reader = new AcornAdfsReader(Data, "adfs-test.adf");
            Assert.True(Reader.IsComplete);
            Assert.Equal("TESTDISC", Reader.Title);
            Assert.Equal(1280, Reader.TotalSectorsCount);
            Assert.Equal(0x1234, Reader.DiscId);
            Assert.True(Reader.TryGetRootFsItem(out uint User, out uint Group, out uint Mode));
            Assert.Equal(0u, User);
            Assert.Equal(0u, Group);
            Assert.Equal(0x1EDu, Mode);

            var Root = Reader.ReadDir("/");
            Assert.Equal(6, Root.Length);
            var Hello = Root.Single(E => E.ShortName == "HELLO");
            Assert.Equal(FilesystemItemType.File, Hello.NodeType);
            Assert.Equal(0x180u, Hello.Mode); // 0600: owner R|W
            Assert.Equal(11u, Hello.Size);
            Assert.Equal(Le32(0x1900), Hello.Xattrs["adfs.load"]);
            Assert.Equal(Le32(0x8023), Hello.Xattrs["adfs.exec"]);
            Assert.Equal(new byte[] { 0x03 }, Hello.Xattrs["adfs.access"]);
            Assert.Equal("hello adfs\n", Encoding.ASCII.GetString(Reader.Read("/HELLO")));

            var ReadOnly = Root.Single(E => E.ShortName == "READONLY");
            Assert.Equal(0x100u, ReadOnly.Mode); // 0400 (locked)
            Assert.Equal(new byte[] { 0x07 }, ReadOnly.Xattrs["adfs.access"]);
            Assert.Equal("read only\n", Encoding.ASCII.GetString(Reader.Read("/READONLY")));

            var Public = Root.Single(E => E.ShortName == "PUBLIC");
            Assert.Equal(0x16Du, Public.Mode); // 0555: owner R|E + public R|E
            Assert.Equal(new byte[] { 0xB1 }, Public.Xattrs["adfs.access"]);

            var Empty = Root.Single(E => E.ShortName == "EMPTY");
            Assert.Equal(0u, Empty.Size);
            Assert.Empty(Reader.Read("/EMPTY"));

            var LongName = Root.Single(E => E.ShortName == "LONGNAME10");
            Assert.Equal("long\n", Encoding.ASCII.GetString(Reader.Read("/LONGNAME10")));

            var Games = Root.Single(E => E.ShortName == "GAMES");
            Assert.Equal(FilesystemItemType.Directory, Games.NodeType);
            Assert.Equal(0x1EDu, Games.Mode);
            Assert.Equal(new byte[] { 0x0D }, Games.Xattrs["adfs.access"]);
            var GameEntries = Reader.ReadDir("/GAMES");
            Assert.Equal(2, GameEntries.Length);
            Assert.Contains(GameEntries, E => E.ShortName == "ELITE" && E.Size == 3000);
            Assert.Equal(Pattern(3000), Reader.Read("/GAMES/ELITE"));
            Assert.Empty(Reader.ReadDir("/GAMES/NOPE"));
            var Saved = Reader.ReadDir("/GAMES/SAVES");
            Assert.Single(Saved);
            Assert.Equal("slot one\n", Encoding.ASCII.GetString(Reader.Read("/GAMES/SAVES/ONE")));
        }

        [Fact]
        public void Plugin_Imports_Fixture()
        {
            var Data = Fixture();
            var Fs = new LinuxFilesystem();
            new AcornAdfsFilesystemPlugin().GetFilesystemReader(Data).ReadToFs(Fs);

            var Root = Fs.Fs.Root;
            Assert.Equal(6, Root.Items.Count);
            var Hello = (FFile)Root.Items.Single(I => I.ShortFilename == "HELLO");
            Assert.Equal("hello adfs\n", Encoding.ASCII.GetString(Hello.Content));
            Assert.Equal(Le32(0x1900), Hello.Xattrs["adfs.load"]);
            Assert.Equal(new byte[] { 0x03 }, Hello.Xattrs["adfs.access"]);
            var Games = (FDir)Root.Items.Single(I => I.ShortFilename == "GAMES");
            Assert.Equal(2, Games.Items.Count);
            var Elite = (FFile)Games.Items.Single(I => I.ShortFilename == "ELITE");
            Assert.Equal(Pattern(3000), Elite.Content);
            Assert.Equal(0x180u, Elite.Mode);
        }

        private static LinuxFilesystem SampleTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;

            var Hello = new FFile("HELLO", 0, 0, 0x180, Encoding.ASCII.GetBytes("hello adfs\n"));
            Hello.Xattrs["adfs.load"] = Le32(0x1900);
            Hello.Xattrs["adfs.exec"] = Le32(0x8023);
            Hello.Xattrs["adfs.access"] = new byte[] { 0x03 };
            Fs.Fs.Root.Items.Add(Hello);

            Fs.Fs.Root.Items.Add(new FFile("EMPTY", 0, 0, 0x180, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("READONLY", 0, 0, 0x124, Encoding.ASCII.GetBytes("read only\n")));
            Fs.Fs.Root.Items.Add(new FFile("LONGNAME10", 0, 0, 0x180, Encoding.ASCII.GetBytes("long\n")));
            Fs.Fs.Root.Items.Add(new FLink("LINKED", 0, 0, 0x180, "TARGET"));

            var Public = new FFile("PUBLIC", 0, 0, 0x16D, Encoding.ASCII.GetBytes("public exec\n"));
            Public.Xattrs["adfs.access"] = new byte[] { 0xB1 };
            Fs.Fs.Root.Items.Add(Public);

            var Games = new FDir("GAMES", 0, 0, 0x1ED);
            var Elite = new FFile("GAMES/ELITE", 0, 0, 0x180, Pattern(3000));
            Elite.Xattrs["adfs.load"] = Le32(0x1900);
            Elite.Xattrs["adfs.exec"] = Le32(0x8023);
            Elite.Xattrs["adfs.access"] = new byte[] { 0x03 };
            Games.Items.Add(Elite);
            var Saves = new FDir("GAMES/SAVES", 0, 0, 0x1ED);
            Saves.Items.Add(new FFile("GAMES/SAVES/ONE", 0, 0, 0x180, Encoding.ASCII.GetBytes("slot one\n")));
            Games.Items.Add(Saves);
            Fs.Fs.Root.Items.Add(Games);
            return Fs;
        }

        [Theory]
        [InlineData(640L * 256, 640)]
        [InlineData(1280L * 256, 1280)]
        [InlineData(2560L * 256, 2560)]
        public void Writer_RoundTrip_Formats(long Size, int Sectors)
        {
            var Fs = SampleTree();
            Fs.FsSize = Size;
            Fs.SetFilesystemOption("adfs", "title", "RTDISC");
            var Plugin = new AcornAdfsFilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.Equal(Size, Image.Length);
            Assert.True(AcornAdfsReader.IsAcornAdfs(Image));

            var Reader = new AcornAdfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal("RTDISC", Reader.Title);
            Assert.Equal(Sectors, Reader.TotalSectorsCount);
            var Root = Reader.ReadDir("/");
            Assert.Equal(7, Root.Length);
            var Hello = Root.Single(E => E.ShortName == "HELLO");
            Assert.Equal(0x180u, Hello.Mode);
            Assert.Equal(Le32(0x1900), Hello.Xattrs["adfs.load"]);
            Assert.Equal(Le32(0x8023), Hello.Xattrs["adfs.exec"]);
            Assert.Equal(new byte[] { 0x03 }, Hello.Xattrs["adfs.access"]);
            Assert.Equal("hello adfs\n", Encoding.ASCII.GetString(Reader.Read("/HELLO")));
            Assert.Empty(Reader.Read("/EMPTY"));
            var Ro = Root.Single(E => E.ShortName == "READONLY");
            Assert.Equal(0x124u, Ro.Mode);
            Assert.Equal(new byte[] { 0x25 }, Ro.Xattrs["adfs.access"]); // R + public R + L
            Assert.Equal("read only\n", Encoding.ASCII.GetString(Reader.Read("/READONLY")));
            Assert.Equal(new byte[] { 0xB1 }, Root.Single(E => E.ShortName == "PUBLIC").Xattrs["adfs.access"]);
            Assert.Equal("TARGET", Encoding.ASCII.GetString(Reader.Read("/LINKED")));
            Assert.Equal(Pattern(3000), Reader.Read("/GAMES/ELITE"));
            Assert.Equal("slot one\n", Encoding.ASCII.GetString(Reader.Read("/GAMES/SAVES/ONE")));
            Assert.Equal("long\n", Encoding.ASCII.GetString(Reader.Read("/LONGNAME10")));
        }

        [Fact]
        public void Writer_Rejects_Invalid_Input()
        {
            var Plugin = new AcornAdfsFilesystemPlugin();

            var Bad = new LinuxFilesystem();
            Bad.Fs.Root.Items.Add(new FFile("TOOLONGNAME1", 0, 0, 0x180, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.Fs.Root.Items.Add(new FFile("bad name", 0, 0, 0x180, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            for (int I = 0; I < 48; I++)
                Bad.Fs.Root.Items.Add(new FFile("F" + I.ToString("D2"), 0, 0, 0x180, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = SampleTree();
            Bad.FsSize = 12345;
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = SampleTree();
            Bad.SetFilesystemOption("adfs", "title", new string('x', 20));
            Assert.False(Plugin.CheckFilesystem(Bad));
        }
    }
}
