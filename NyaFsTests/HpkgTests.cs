using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFsBfs;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;
using FBlock = NyaFs.Filesystem.Universal.Items.Block;
using FChar = NyaFs.Filesystem.Universal.Items.Char;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using FLink = NyaFs.Filesystem.Universal.Items.SymLink;

namespace NyaFsTests
{
    public class HpkgTests
    {
        private static byte[] Fixture(string Name)
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "hpkg", Name);
            Assert.True(System.IO.File.Exists(Path), "Missing fixture " + Path);
            return System.IO.File.ReadAllBytes(Path);
        }

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 31 + 7) & 0xFF)).ToArray();

        [Theory]
        [InlineData("2048-1.1.1-1-x86_64.hpkg", "x86_64", 92709)]
        [InlineData("2048-1.1.1-1-riscv64.hpkg", "riscv64", 88789)]
        public void Reader_RealDepotFixtures_Zlib_And_Zstd(string FixtureName, string Architecture, uint BinarySize)
        {
            var Data = Fixture(FixtureName);
            Assert.True(HpkgReader.IsHpkg(Data));
            var Plugin = new HpkgFilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[256])));

            var Reader = new HpkgReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal("2048", Reader.PackageName);
            Assert.Equal("The tile-matching game 2048", Reader.PackageSummary);
            Assert.Equal("Haiku Project", Reader.PackageVendor);
            Assert.Equal(Architecture, Reader.PackageArchitectureText);
            Assert.Equal("1", Reader.PackageVersionMajor);
            Assert.Equal("1", Reader.PackageVersionMinor);
            Assert.Equal("1", Reader.PackageVersionMicro);
            Assert.Equal(1u, Reader.PackageVersionRevision);
            Assert.Equal(0u, Reader.PackageFlags);

            var Root = Reader.ReadDir("/");
            Assert.Equal(3, Root.Length);
            Assert.Contains(Root, E => E.ShortName == "apps" && E.NodeType == FilesystemItemType.Directory);
            Assert.Contains(Root, E => E.ShortName == "data" && E.NodeType == FilesystemItemType.Directory);
            Assert.Contains(Root, E => E.ShortName == ".PackageInfo" && E.NodeType == FilesystemItemType.File);
            Assert.True(Reader.TryGetRootFsItem(out uint RootUser, out uint RootGroup, out uint RootMode));
            Assert.Equal(0u, RootUser);
            Assert.Equal(0u, RootGroup);
            Assert.Equal(0x1EDu, RootMode);

            var Apps = Reader.ReadDir("/apps");
            var App = Apps.Single(E => E.ShortName == "2048");
            Assert.Equal(FilesystemItemType.File, App.NodeType);
            Assert.Equal(0x1EDu, App.Mode); // 0755
            Assert.Equal(BinarySize, App.Size);
            Assert.True(App.Created.Year >= 2021);
            Assert.True(App.Modified >= App.Created);
            Assert.NotNull(App.Xattrs);
            Assert.True(App.Xattrs.ContainsKey("BEOS:TYPE"));
            Assert.Contains("elf", Encoding.UTF8.GetString(App.Xattrs["BEOS:TYPE"]));
            Assert.True(App.Xattrs.ContainsKey("BEOS:APP_SIG"));
            Assert.True(App.Xattrs.ContainsKey("BEOS:FILE_TYPES"));
            Assert.True(App.Xattrs.ContainsKey("BEOS:ICON"));

            var Binary = Reader.Read("/apps/2048");
            Assert.NotNull(Binary);
            Assert.Equal(BinarySize, (uint)Binary.Length);
            Assert.Equal((byte)0x7F, Binary[0]);
            Assert.Equal((byte)'E', Binary[1]);
            Assert.Equal((byte)'L', Binary[2]);
            Assert.Equal((byte)'F', Binary[3]);
            if (Architecture == "x86_64")
            {
                using (var Sha = SHA256.Create())
                    Assert.Equal("5a9d3fd42309da2e33fa54e9ba7772764bfc6098d6c319e5492d92181137d1ff",
                        Convert.ToHexString(Sha.ComputeHash(Binary)).ToLowerInvariant());
            }

            var PackageInfo = Reader.Read("/.PackageInfo");
            Assert.NotNull(PackageInfo);
            Assert.True(PackageInfo.Length > 500);
            Assert.Contains("2048", Encoding.UTF8.GetString(PackageInfo));

            var Link = Reader.ReadDir("/data/deskbar/menu/Applications").Single(E => E.ShortName == "2048");
            Assert.Equal(FilesystemItemType.SymLink, Link.NodeType);
            Assert.Equal(0x1FFu, Link.Mode);
            Assert.Equal("../../../../apps/2048", Reader.ReadLink("/data/deskbar/menu/Applications/2048"));

            var Mime = Reader.ReadDir("/data/mime_db/application")
                .Single(E => E.ShortName == "x-vnd.haiku-haiku2048");
            Assert.Equal(FilesystemItemType.File, Mime.NodeType);
            Assert.NotNull(Mime.Xattrs);
            Assert.True(Mime.Xattrs.ContainsKey("META:PPATH"));
            Assert.True(Mime.Xattrs.ContainsKey("META:FILE_TYPES"));
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Plugin_Imports_RealPackage()
        {
            var Data = Fixture("2048-1.1.1-1-x86_64.hpkg");
            var Fs = new LinuxFilesystem();
            new HpkgFilesystemPlugin().GetFilesystemReader(Data).ReadToFs(Fs);

            var Root = Fs.Fs.Root;
            Assert.Contains(Root.Items, I => I.ShortFilename == "apps");
            Assert.Contains(Root.Items, I => I.ShortFilename == "data");
            Assert.Contains(Root.Items, I => I.ShortFilename == ".PackageInfo");
            var Apps = (FDir)Root.Items.Single(I => I.ShortFilename == "apps");
            var App = (FFile)Apps.Items.Single(I => I.ShortFilename == "2048");
            Assert.Equal(92709, App.Content.Length);
            Assert.Equal(0x1EDu, App.Mode);
            Assert.Equal(App.Xattrs["BEOS:TYPE"], Encoding.UTF8.GetBytes("application/x-vnd.be-elfexecutable\0"));
        }

        private static LinuxFilesystem SampleTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.User = 1000;
            Fs.Fs.Root.Group = 100;
            Fs.Fs.Root.Mode = 0x1ED;

            var Hello = new FFile("hello.txt", 1234, 56, 0x1A0, Encoding.UTF8.GetBytes("hello hpkg"));
            Hello.Created = new DateTime(2022, 3, 4, 5, 6, 7, 890, DateTimeKind.Utc);
            Hello.Modified = new DateTime(2022, 3, 4, 5, 6, 8, 123, DateTimeKind.Utc);
            Hello.Xattrs["BEOS:TYPE"] = Encoding.UTF8.GetBytes("text/plain\0");
            Hello.Xattrs["user.small"] = Encoding.UTF8.GetBytes("abc");
            Hello.Xattrs["user.large"] = Pattern(3000);
            Fs.Fs.Root.Items.Add(Hello);

            Fs.Fs.Root.Items.Add(new FFile("empty.bin", 0, 0, 0x1A4, Array.Empty<byte>()));
            var Inline = new FFile("inline.bin", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("12345678"));
            Fs.Fs.Root.Items.Add(Inline);

            var Dir = new FDir("dir", 0, 0, 0x1E8); // 0750
            Dir.Created = new DateTime(2021, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            Dir.Modified = new DateTime(2021, 1, 2, 3, 4, 6, DateTimeKind.Utc);
            Dir.Xattrs["dir.attr"] = Encoding.UTF8.GetBytes("dir attribute");
            Dir.Items.Add(new FFile("dir/nested.txt", 0, 0, 0x1A4, Encoding.UTF8.GetBytes("nested hpkg")));
            Fs.Fs.Root.Items.Add(Dir);

            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "../hello.txt"));
            Fs.Fs.Root.Items.Add(new FLink("dirlink", 0, 0, 0x1FF, "dir"));
            Fs.Fs.Root.Items.Add(new FFile("привет.txt", 0, 0, 0x1A4, Encoding.UTF8.GetBytes("unicode")));
            Fs.Fs.Root.Items.Add(new FFile(new string('n', 200), 0, 0, 0x1A4, Encoding.UTF8.GetBytes("long name")));
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, Pattern(150000)));
            return Fs;
        }

        [Theory]
        [InlineData("none")]
        [InlineData("zlib")]
        [InlineData("zstd")]
        public void Writer_RoundTrip_AllCompressions(string Compression)
        {
            var Fs = SampleTree();
            Fs.SetFilesystemOption("hpkg", "compression", Compression);
            Fs.SetFilesystemOption("hpkg", "name", "testpkg");
            Fs.SetFilesystemOption("hpkg", "version", "2.3.4-beta1");
            Fs.SetFilesystemOption("hpkg", "revision", "5");
            Fs.SetFilesystemOption("hpkg", "arch", "x86_64");
            Fs.SetFilesystemOption("hpkg", "summary", "Test summary");
            Fs.SetFilesystemOption("hpkg", "description", "Test description");
            Fs.SetFilesystemOption("hpkg", "vendor", "Vendor X");
            Fs.SetFilesystemOption("hpkg", "packager", "Packager Y");
            Fs.SetFilesystemOption("hpkg", "license", "MIT");
            Fs.SetFilesystemOption("hpkg", "install-path", "/boot/system");

            var Plugin = new HpkgFilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            var Data = Writer.RawStream;
            Assert.NotNull(Data);
            Assert.True(HpkgReader.IsHpkg(Data));
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));

            var Reader = new HpkgReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal("testpkg", Reader.PackageName);
            Assert.Equal("Test summary", Reader.PackageSummary);
            Assert.Equal("Test description", Reader.PackageDescription);
            Assert.Equal("Vendor X", Reader.PackageVendor);
            Assert.Equal("Packager Y", Reader.PackagePackager);
            Assert.Equal("2", Reader.PackageVersionMajor);
            Assert.Equal("3", Reader.PackageVersionMinor);
            Assert.Equal("4", Reader.PackageVersionMicro);
            Assert.Equal("beta1", Reader.PackageVersionPreRelease);
            Assert.Equal(5u, Reader.PackageVersionRevision);
            Assert.Equal("x86_64", Reader.PackageArchitectureText);

            var Root = Reader.ReadDir("/");
            Assert.Equal(9, Root.Length);
            var Hello = Root.Single(E => E.ShortName == "hello.txt");
            Assert.Equal(FilesystemItemType.File, Hello.NodeType);
            Assert.Equal(0x1A0u, Hello.Mode);
            Assert.Equal(10u, Hello.Size);
            Assert.Equal(new DateTime(2022, 3, 4, 5, 6, 7, 890, DateTimeKind.Utc), Hello.Created);
            Assert.Equal(new DateTime(2022, 3, 4, 5, 6, 8, 123, DateTimeKind.Utc), Hello.Modified);
            Assert.Equal("hello hpkg", Encoding.UTF8.GetString(Reader.Read("/hello.txt")));
            Assert.Equal(Encoding.UTF8.GetBytes("text/plain\0"), Hello.Xattrs["BEOS:TYPE"]);
            Assert.Equal(Encoding.UTF8.GetBytes("abc"), Hello.Xattrs["user.small"]);
            Assert.Equal(Pattern(3000), Hello.Xattrs["user.large"]);

            Assert.Empty(Reader.Read("/empty.bin"));
            Assert.Equal("12345678", Encoding.ASCII.GetString(Reader.Read("/inline.bin")));
            Assert.Equal(Pattern(150000), Reader.Read("/big.bin"));

            var DirEntry = Root.Single(E => E.ShortName == "dir");
            Assert.Equal(FilesystemItemType.Directory, DirEntry.NodeType);
            Assert.Equal(0x1E8u, DirEntry.Mode);
            Assert.Equal(new DateTime(2021, 1, 2, 3, 4, 5, DateTimeKind.Utc), DirEntry.Created);
            Assert.Equal(new DateTime(2021, 1, 2, 3, 4, 6, DateTimeKind.Utc), DirEntry.Modified);
            Assert.Equal(Encoding.UTF8.GetBytes("dir attribute"), DirEntry.Xattrs["dir.attr"]);
            Assert.Equal("nested hpkg", Encoding.UTF8.GetString(Reader.Read("/dir/nested.txt")));

            Assert.Equal("../hello.txt", Reader.ReadLink("/link"));
            Assert.Equal("dir", Reader.ReadLink("/dirlink"));
            Assert.Equal(FilesystemItemType.SymLink, Root.Single(E => E.ShortName == "link").NodeType);
            Assert.Equal("unicode", Encoding.UTF8.GetString(Reader.Read("/привет.txt")));
            Assert.Equal("long name", Encoding.UTF8.GetString(Reader.Read("/" + new string('n', 200))));
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Writer_Rejects_Unsupported_Types_And_Names()
        {
            var Plugin = new HpkgFilesystemPlugin();
            var Bad = new LinuxFilesystem();
            Bad.Fs.Root.Items.Add(new FChar("null", 0, 0, 0x1B6) { Major = 1, Minor = 3 });
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Fifo("fifo", 0, 0, 0x1A4));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.Fs.Root.Items.Add(new FFile(new string('x', 256), 0, 0, 0x1A4, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.Fs.Root.Items.Add(new FFile("dup", 0, 0, 0x1A4, new byte[1]));
            Bad.Fs.Root.Items.Add(new FFile("dup", 0, 0, 0x1A4, new byte[2]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            var X = new FFile("x", 0, 0, 0x1A4, new byte[1]);
            X.Xattrs[new string('a', 256)] = new byte[1];
            Bad.Fs.Root.Items.Add(X);
            Assert.False(Plugin.CheckFilesystem(Bad));
        }
    }
}
