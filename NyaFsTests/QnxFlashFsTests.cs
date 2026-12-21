using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFsAncientFs;
using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using FLink = NyaFs.Filesystem.Universal.Items.SymLink;

namespace NyaFsTests
{
    public class QnxFlashFsTests
    {
        private const string HashReadme = "0063a1b6d6e0c63a2ab5484bb162d6a5e002f4f42f1287e6bbe3280f15ce218c";
        private const string HashConfig = "006c22d26b381e2bb30baa0e160edc3e145b677c6d9fc9b6e14f25d6f3361ec5";
        private const string HashCurrent = "76f92494bfd7a92b3ac3193cb58197580ad525692031f33bcfe4a5cef8d8a770";
        private const string HashOnly = "ad307810d30654f894701209ab2a1f23b37983d6ab6d30799d880b424b1f4e5d";

        private static byte[] FixtureGz(string Dir, string Name)
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", Dir, Name);
            Assert.True(System.IO.File.Exists(Path), "Missing fixture " + Path);
            using var Stream = System.IO.File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 29 + 13) & 0xFF)).ToArray();

        private static string Sha256(byte[] Data)
        {
            using var H = SHA256.Create();
            return Convert.ToHexString(H.ComputeHash(Data)).ToLowerInvariant();
        }

        private static Dictionary<string, FilesystemEntry> Flatten(QnxEfsReader Reader)
        {
            var Result = new Dictionary<string, FilesystemEntry>(StringComparer.Ordinal);
            void Walk(string Dir, string Prefix)
            {
                foreach (var E in Reader.ReadDir(Dir))
                {
                    string P = Prefix.Length == 0 ? E.ShortName : Prefix + "/" + E.ShortName;
                    Result[P] = E;
                    if (E.NodeType == FilesystemItemType.Directory)
                        Walk(E.Path, P);
                }
            }
            Walk("/", "");
            return Result;
        }

        private static Dictionary<string, FilesystemEntry> Flatten(QnxEtfsReader Reader)
        {
            var Result = new Dictionary<string, FilesystemEntry>(StringComparer.Ordinal);
            void Walk(string Dir, string Prefix)
            {
                foreach (var E in Reader.ReadDir(Dir))
                {
                    string P = Prefix.Length == 0 ? E.ShortName : Prefix + "/" + E.ShortName;
                    Result[P] = E;
                    if (E.NodeType == FilesystemItemType.Directory)
                        Walk(E.Path, P);
                }
            }
            Walk("/", "");
            return Result;
        }

        private static void CompareWithTar<T>(T Reader, string TarGz, Func<T, string, FilesystemEntry> Find,
            Func<T, string, byte[]> ReadFile, Func<T, string, string> ReadLink) where T : class
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures",
                TarGz.StartsWith("efs") ? "qnxefs" : "qnxetfs", TarGz);
            int Checked = 0;
            using var Stream = System.IO.File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Tar = new TarReader(Gzip);
            TarEntry Entry;
            while ((Entry = Tar.GetNextEntry()) != null)
            {
                string Name = Entry.Name.TrimStart('/').TrimEnd('/');
                var E = Find(Reader, Name);
                Assert.True(E != null, "Missing tar entry " + Name);
                Assert.Equal((uint)((int)Entry.Mode & 0xFFF), E.Mode);
                Assert.Equal((uint)Entry.Uid, E.User);
                Assert.Equal((uint)Entry.Gid, E.Group);
                Assert.Equal(Entry.ModificationTime.ToUnixTimeSeconds(),
                    new DateTimeOffset(E.Modified).ToUnixTimeSeconds());
                switch (Entry.EntryType)
                {
                    case TarEntryType.Directory:
                        Assert.Equal(FilesystemItemType.Directory, E.NodeType);
                        break;
                    case TarEntryType.SymbolicLink:
                        Assert.Equal(FilesystemItemType.SymLink, E.NodeType);
                        Assert.Equal(Entry.LinkName, ReadLink(Reader, Name));
                        break;
                    case TarEntryType.Fifo:
                        Assert.Equal(FilesystemItemType.Fifo, E.NodeType);
                        break;
                    default:
                        Assert.Equal(FilesystemItemType.File, E.NodeType);
                        using (var S = Entry.DataStream)
                        using (var Ms = new MemoryStream())
                        {
                            S?.CopyTo(Ms);
                            byte[] Expected = Ms.ToArray();
                            Assert.Equal((uint)Expected.Length, E.Size);
                            Assert.Equal(Expected, ReadFile(Reader, Name));
                        }
                        break;
                }
                Checked++;
            }
            Assert.True(Checked >= 20, "tar comparison checked too few entries");
        }

        // ---------------- EFS ----------------

        [Fact]
        public void Efs_Reader_MatchesRealQnxImageAgainstTar()
        {
            var Data = FixtureGz("qnxefs", "efs-qnx.img.gz");
            Assert.True(QnxEfsReader.IsQnxEfs(Data));
            var Plugin = new QnxEfsFilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[4096])));

            var Reader = new QnxEfsReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal(1, Reader.PartitionCount);
            Assert.Equal(131072, Reader.UnitSize);
            Assert.False(Reader.BigEndian);
            Assert.Equal(4 * 131072, Reader.VolumeBytes);
            Assert.True(Reader.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0u, U);
            Assert.Equal(0u, G);
            var Map = Flatten(Reader);
            Assert.Equal(11, Reader.ReadDir("/").Length);
            CompareWithTar(Reader, "efs-qnx.tar.gz",
                (R, P) => Map.TryGetValue(P, out var E) ? E : null,
                (R, P) => R.Read("/" + P),
                (R, P) => R.ReadLink("/" + P));

            var Small = Map["this_file_is_small"];
            Assert.Equal(16u, Small.Size);
            Assert.Equal(0x1B4u, Small.Mode); // 0664
            Assert.Equal(16, Reader.Read("/this_file_is_small").Length);
            var Large = Map["this_file_is_large"];
            Assert.Equal(16384u, Large.Size);
            Assert.Equal(16384, Reader.Read("/this_file_is_large").Length);
            Assert.Equal(0x1B4u, Large.Mode);
            Assert.Equal(FilesystemItemType.Fifo, Map["this_is_a_fifo"].NodeType);
            Assert.Equal("directory_1_1/message.txt", Reader.ReadLink("/directory_1/link_message.txt"));
            Assert.Equal("../directory_2", Reader.ReadLink("/link_directory_2"));
            Assert.Equal("This is a test file system!\n", Encoding.ASCII.GetString(Reader.Read("/directory_1/directory_1_1/message.txt")));
            Assert.Equal(0x1B4u, Map["directory_2/another_owner"].Mode);
            Assert.Equal(99u, Map["directory_2/another_owner"].User);
            Assert.Equal(0x124u, Map["directory_2/read_only"].Mode);
            Assert.Equal(0x1FFu, Map["directory_2/full_permission"].Mode);
            Assert.Equal(0x049u, Map["directory_2/executable"].Mode);
            Assert.Equal(0x1F4u, Map["directory_2/descending"].Mode);
            Assert.Equal(0x002u, Map["directory_2/the_weird_one"].Mode);
            Assert.Equal(0x1FDu, Map["directory_1"].Mode);
        }

        [Fact]
        public void Efs_Plugin_ImportsRealQnxImage()
        {
            var Data = FixtureGz("qnxefs", "efs-qnx.img.gz");
            var Fs = new LinuxFilesystem();
            new QnxEfsFilesystemPlugin().GetFilesystemReader(Data).ReadToFs(Fs);
            Assert.Equal(11, Fs.Fs.Root.Items.Count);
            var Small = (FFile)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "this_file_is_small");
            Assert.Equal(16, Small.Content.Length);
            var Dir = (FDir)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "directory_1");
            Assert.Contains(Dir.Items, I => I.ShortFilename == "link_message.txt" && I.ItemType == FilesystemItemType.SymLink);
            var Nested = (FDir)Dir.Items.Single(I => I.ShortFilename == "directory_1_1");
            var Message = (FFile)Nested.Items.Single(I => I.ShortFilename == "message.txt");
            Assert.Equal("This is a test file system!\n", Encoding.ASCII.GetString(Message.Content));
            Assert.Contains(Fs.Fs.Root.Items, I => I.ShortFilename == "this_is_a_fifo" && I.ItemType == FilesystemItemType.Fifo);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Efs_Reader_ReadsSyntheticMultiPartitionAndDeletedHistory(bool BigEndian)
        {
            var Data = FixtureGz("qnxefs", BigEndian ? "efs-be.img.gz" : "efs-le.img.gz");
            Assert.True(QnxEfsReader.IsQnxEfs(Data));
            var Reader = new QnxEfsReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal(2, Reader.PartitionCount);
            Assert.Equal(BigEndian, Reader.BigEndian);
            Assert.Equal(4096, Reader.UnitSize);
            Assert.Equal("partition1", Reader.ReadDir("/")[0].ShortName);
            Assert.Equal("partition2", Reader.ReadDir("/")[1].ShortName);

            var Map = Flatten(Reader);
            Assert.Equal(0x1A4u, Map["partition1/readme.txt"].Mode);
            Assert.Equal(300u, Map["partition1/readme.txt"].Size);
            Assert.Equal(HashReadme, Sha256(Reader.Read("/partition1/readme.txt")));
            Assert.Equal(0x180u, Map["partition1/etc/config.txt"].Mode);
            Assert.Equal(1417u, Map["partition1/etc/config.txt"].Size);
            Assert.Equal(HashConfig, Sha256(Reader.Read("/partition1/etc/config.txt")));
            Assert.Equal(0u, Map["partition1/etc/empty"].Size);
            Assert.Empty(Reader.Read("/partition1/etc/empty"));
            Assert.Equal(0x1A4u, Map["partition1/log/current.log"].Mode);
            Assert.Equal(1150u, Map["partition1/log/current.log"].Size);
            Assert.Equal(HashCurrent, Sha256(Reader.Read("/partition1/log/current.log")));
            Assert.Equal("etc/config.txt", Reader.ReadLink("/partition1/link"));
            Assert.Equal(FilesystemItemType.SymLink, Map["partition1/link"].NodeType);
            Assert.Equal(0x124u, Map["partition2/only.bin"].Mode);
            Assert.Equal(640u, Map["partition2/only.bin"].Size);
            Assert.Equal(HashOnly, Sha256(Reader.Read("/partition2/only.bin")));

            // Deleted/superseded entries are not part of the live namespace.
            Assert.DoesNotContain("partition1/old.log", Map.Keys);
            Assert.DoesNotContain("partition1/gone.bin", Map.Keys);
            Assert.DoesNotContain("partition1/broken.dat", Map.Keys);
            Assert.DoesNotContain("partition1/etc/config.txt.old", Map.Keys);
        }

        private static LinuxFilesystem EfsSampleTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.User = 1000;
            Fs.Fs.Root.Group = 100;
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Created = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            Fs.Fs.Root.Modified = new DateTime(2020, 1, 2, 3, 4, 6, DateTimeKind.Utc);
            var Hello = new FFile("hello.txt", 1234, 56, 0x1B4, Encoding.UTF8.GetBytes("hello efs\n"));
            Hello.Created = new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc);
            Hello.Modified = new DateTime(2021, 5, 6, 7, 8, 10, DateTimeKind.Utc);
            Fs.Fs.Root.Items.Add(Hello);
            Fs.Fs.Root.Items.Add(new FFile("empty.bin", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("pattern.bin", 10, 20, 0x1A4, Pattern(6000)));
            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "subdir/nested.txt"));
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Fifo("pipe", 0, 0, 0x1B6));
            Fs.Fs.Root.Items.Add(new FDir("empty_dir", 0, 0, 0x1ED));
            var Long = new string('L', 100) + ".txt";
            Fs.Fs.Root.Items.Add(new FFile(Long, 0, 0, 0x1A4, Encoding.ASCII.GetBytes("long\n")));
            var Sub = new FDir("subdir", 0, 0, 0x1ED);
            Sub.Items.Add(new FFile("subdir/nested.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("nested\n")));
            var Deep = new FDir("a_directory_with_a_long_name_here", 0, 0, 0x1ED);
            Deep.Items.Add(new FFile("a_directory_with_a_long_name_here/deep.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("deep\n")));
            Sub.Items.Add(Deep);
            Fs.Fs.Root.Items.Add(Sub);
            return Fs;
        }

        [Theory]
        [InlineData(4096, "little")]
        [InlineData(4096, "big")]
        [InlineData(512, "little")]
        public void Efs_Writer_RoundTripsTree(int UnitBytes, string Endian)
        {
            var Fs = EfsSampleTree();
            Fs.SetFilesystemOption("efs", "unit-bytes", UnitBytes.ToString());
            Fs.SetFilesystemOption("efs", "units", UnitBytes == 512 ? "96" : "24");
            Fs.SetFilesystemOption("efs", "spare", "1");
            Fs.SetFilesystemOption("efs", "align", "2");
            Fs.SetFilesystemOption("efs", "endian", Endian);
            var Plugin = new QnxEfsFilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.True(QnxEfsReader.IsQnxEfs(Image));
            bool Be = Endian == "big";
            Assert.Equal(Be, Image[2] == (byte)'B');
            var Reader = new QnxEfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(1, Reader.PartitionCount);
            Assert.Equal(UnitBytes, Reader.UnitSize);
            Assert.Equal(Be, Reader.BigEndian);
            Assert.Equal(UnitBytes == 512 ? 96 : 24, Reader.VolumeBytes / UnitBytes);
            Assert.Equal(0x1EDu, Reader.TryGetRootFsItem(out uint U, out uint G, out uint M) ? M : 0u);
            Assert.Equal(1000u, U);
            Assert.Equal(100u, G);

            var Root = Reader.ReadDir("/");
            Assert.Equal(8, Root.Length);
            var Hello = Root.Single(E => E.ShortName == "hello.txt");
            Assert.Equal(1234u, Hello.User);
            Assert.Equal(56u, Hello.Group);
            Assert.Equal(0x1B4u, Hello.Mode);
            Assert.Equal(new DateTime(2021, 5, 6, 7, 8, 10, DateTimeKind.Utc), Hello.Modified);
            Assert.Equal("hello efs\n", Encoding.UTF8.GetString(Reader.Read("/hello.txt")));
            Assert.Empty(Reader.Read("/empty.bin"));
            Assert.Equal(Pattern(6000), Reader.Read("/pattern.bin"));
            Assert.Equal("subdir/nested.txt", Reader.ReadLink("/link"));
            Assert.Equal(FilesystemItemType.Fifo, Root.Single(E => E.ShortName == "pipe").NodeType);
            Assert.Empty(Reader.ReadDir("/empty_dir"));
            string Long = new string('L', 100) + ".txt";
            Assert.Equal("long\n", Encoding.ASCII.GetString(Reader.Read("/" + Long)));
            Assert.Equal("nested\n", Encoding.ASCII.GetString(Reader.Read("/subdir/nested.txt")));
            Assert.Equal("deep\n", Encoding.ASCII.GetString(Reader.Read("/subdir/a_directory_with_a_long_name_here/deep.txt")));

            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Imported);
            Assert.Equal(8, Imported.Fs.Root.Items.Count);
            Assert.Equal(Pattern(6000), ((FFile)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "pattern.bin")).Content);
        }

        [Fact]
        public void Efs_Writer_RejectsInvalidInput()
        {
            var Plugin = new QnxEfsFilesystemPlugin();
            var Bad = EfsSampleTree();
            Bad.Fs.Root.Items.Add(new FFile("hello.txt", 0, 0, 0x1A4, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.Fs.Root.Items.Add(new FFile(new string('a', 255), 0, 0, 0x1A4, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.SetFilesystemOption("efs", "unit-bytes", "3000");
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.SetFilesystemOption("efs", "units", "2");
            Bad.SetFilesystemOption("efs", "spare", "2");
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.SetFilesystemOption("efs", "units", "4");
            Bad.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, new byte[20000]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = EfsSampleTree();
            Bad.FsSize = 12345;
            Assert.False(Plugin.CheckFilesystem(Bad));
        }

        // ---------------- ETFS ----------------

        [Fact]
        public void Etfs_Reader_MatchesRealQnxImageAgainstTar()
        {
            var Data = FixtureGz("qnxetfs", "etfs-test_image.bin.gz");
            Assert.True(QnxEtfsReader.IsQnxEtfs(Data));
            var Plugin = new QnxEtfsFilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[4096])));

            var Reader = new QnxEtfsReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal(1024, Reader.FileSystemPageSize);
            Assert.Equal(960, Reader.FileSystemPageCount);
            var Map = Flatten(Reader);
            Assert.Equal(12, Reader.ReadDir("/").Length);
            Assert.DoesNotContain(".filetable", Map.Keys);
            Assert.DoesNotContain(".badblks", Map.Keys);
            Assert.DoesNotContain(".counts", Map.Keys);
            Assert.DoesNotContain(".lost+found", Map.Keys);
            Assert.DoesNotContain(".reserved", Map.Keys);
            CompareWithTar(Reader, "etfs-test_image.tar.gz",
                (R, P) => Map.TryGetValue(P, out var E) ? E : null,
                (R, P) => R.Read("/" + P),
                (R, P) => R.ReadLink("/" + P));

            var Large = Map["this_file_is_large"];
            Assert.Equal(16384u, Large.Size);
            Assert.Equal(16384, Reader.Read("/this_file_is_large").Length);
            Assert.True(Map.ContainsKey("this_file_is_32_characters_long_"));
            Assert.Equal(FilesystemItemType.Fifo, Map["this_is_a_fifo"].NodeType);
            Assert.Equal("directory_1/link_message.txt", Reader.ReadLink("/link_link_message.txt"));
            Assert.Equal("../directory_2", Reader.ReadLink("/link_directory_2"));
            Assert.Equal(0x1FFu, Map["directory_2/full_permission"].Mode);
            Assert.Equal(0x002u, Map["directory_2/the_weird_one"].Mode);
            Assert.Equal(99u, Map["directory_2/another_owner"].User);
            Assert.Equal("This is a test file system!\n", Encoding.ASCII.GetString(Reader.Read("/directory_1/directory_1_1/message.txt")));
        }

        [Fact]
        public void Etfs_Plugin_ImportsRealQnxImage()
        {
            var Data = FixtureGz("qnxetfs", "etfs-test_image.bin.gz");
            var Fs = new LinuxFilesystem();
            new QnxEtfsFilesystemPlugin().GetFilesystemReader(Data).ReadToFs(Fs);
            Assert.Equal(12, Fs.Fs.Root.Items.Count);
            var Large = (FFile)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "this_file_is_large");
            Assert.Equal(16384, Large.Content.Length);
            var Dir = (FDir)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "directory_1");
            Assert.Contains(Dir.Items, I => I.ShortFilename == "link_message.txt" && I.ItemType == FilesystemItemType.SymLink);
            Assert.Contains(Fs.Fs.Root.Items, I => I.ShortFilename == "this_is_a_fifo" && I.ItemType == FilesystemItemType.Fifo);
            Assert.Contains(Fs.Fs.Root.Items, I => I.ShortFilename == "this_file_is_32_characters_long_");
        }

        [Fact]
        public void Etfs_Reader_ReadsTransactionReplayImage()
        {
            var Data = FixtureGz("qnxetfs", "etfs-transactions.bin.gz");
            Assert.True(QnxEtfsReader.IsQnxEtfs(Data));
            var Reader = new QnxEtfsReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal(1024, Reader.FileSystemPageSize);
            var Map = Flatten(Reader);
            Assert.Contains("this_file_is_32_characters_long_", Map.Keys);
            Assert.Equal(16384u, Map["this_file_is_large"].Size);
            Assert.Equal(16384, Reader.Read("/this_file_is_large").Length);
            Assert.Equal("This is a test file system!\n", Encoding.ASCII.GetString(Reader.Read("/directory_1/directory_1_1/message.txt")));
            Assert.Equal(99u, Map["directory_2/another_owner"].User);
        }

        private static LinuxFilesystem EtfsSampleTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.User = 1000;
            Fs.Fs.Root.Group = 100;
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Modified = new DateTime(2020, 1, 2, 3, 4, 6, DateTimeKind.Utc);
            var Hello = new FFile("hello.txt", 1234, 56, 0x1B4, Encoding.UTF8.GetBytes("hello etfs\n"));
            Hello.Created = new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc);
            Hello.Modified = new DateTime(2021, 5, 6, 7, 8, 10, DateTimeKind.Utc);
            Fs.Fs.Root.Items.Add(Hello);
            Fs.Fs.Root.Items.Add(new FFile("empty.bin", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("pattern.bin", 10, 20, 0x1A4, Pattern(3000)));
            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "subdir/nested.txt"));
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Fifo("pipe", 0, 0, 0x1B6));
            Fs.Fs.Root.Items.Add(new FDir("empty_dir", 0, 0, 0x1ED));
            string Long = "a_file_name_longer_than_thirty_two_bytes.dat";
            Fs.Fs.Root.Items.Add(new FFile(Long, 0, 0, 0x1A4, Encoding.ASCII.GetBytes("long\n")));
            var Sub = new FDir("subdir", 0, 0, 0x1ED);
            Sub.Items.Add(new FFile("subdir/nested.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("nested\n")));
            var Deep = new FDir("a_directory_with_a_long_name_here", 0, 0, 0x1ED);
            Deep.Items.Add(new FFile("a_directory_with_a_long_name_here/deep.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("deep\n")));
            Sub.Items.Add(Deep);
            Fs.Fs.Root.Items.Add(Sub);
            return Fs;
        }

        [Theory]
        [InlineData(512)]
        [InlineData(1024)]
        [InlineData(2048)]
        public void Etfs_Writer_RoundTripsTree(int PageSize)
        {
            var Fs = EtfsSampleTree();
            Fs.SetFilesystemOption("etfs", "page-size", PageSize.ToString());
            Fs.SetFilesystemOption("etfs", "pages", "128");
            var Plugin = new QnxEtfsFilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.Equal(128L * (PageSize + 16), Image.Length);
            Assert.True(QnxEtfsReader.IsQnxEtfs(Image));
            var Reader = new QnxEtfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(PageSize, Reader.FileSystemPageSize);
            Assert.Equal(128, Reader.FileSystemPageCount);
            Assert.Equal(0x1EDu, Reader.TryGetRootFsItem(out uint U, out uint G, out uint M) ? M : 0u);
            Assert.Equal(1000u, U);
            Assert.Equal(100u, G);

            var Root = Reader.ReadDir("/");
            Assert.Equal(8, Root.Length);
            Assert.DoesNotContain(Root, E => E.ShortName == ".filetable");
            var Hello = Root.Single(E => E.ShortName == "hello.txt");
            Assert.Equal(1234u, Hello.User);
            Assert.Equal(56u, Hello.Group);
            Assert.Equal(0x1B4u, Hello.Mode);
            Assert.Equal(new DateTime(2021, 5, 6, 7, 8, 10, DateTimeKind.Utc), Hello.Modified);
            Assert.Equal("hello etfs\n", Encoding.UTF8.GetString(Reader.Read("/hello.txt")));
            Assert.Empty(Reader.Read("/empty.bin"));
            Assert.Equal(Pattern(3000), Reader.Read("/pattern.bin"));
            Assert.Equal("subdir/nested.txt", Reader.ReadLink("/link"));
            Assert.Equal(FilesystemItemType.Fifo, Root.Single(E => E.ShortName == "pipe").NodeType);
            Assert.Empty(Reader.ReadDir("/empty_dir"));
            string Long = "a_file_name_longer_than_thirty_two_bytes.dat";
            Assert.Equal("long\n", Encoding.ASCII.GetString(Reader.Read("/" + Long)));
            Assert.Equal("nested\n", Encoding.ASCII.GetString(Reader.Read("/subdir/nested.txt")));
            Assert.Equal("deep\n", Encoding.ASCII.GetString(Reader.Read("/subdir/a_directory_with_a_long_name_here/deep.txt")));

            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Imported);
            Assert.Equal(8, Imported.Fs.Root.Items.Count);
            Assert.Equal(Pattern(3000), ((FFile)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "pattern.bin")).Content);
        }

        [Fact]
        public void Etfs_Writer_RejectsInvalidInput()
        {
            var Plugin = new QnxEtfsFilesystemPlugin();
            var Bad = EtfsSampleTree();
            Bad.Fs.Root.Items.Add(new FFile("hello.txt", 0, 0, 0x1A4, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.Fs.Root.Items.Add(new FFile(new string('a', 92), 0, 0, 0x1A4, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.SetFilesystemOption("etfs", "page-size", "300");
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.SetFilesystemOption("etfs", "pages", "4");
            Bad.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, new byte[10000]));
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = EtfsSampleTree();
            Bad.FsSize = 12345;
            Assert.False(Plugin.CheckFilesystem(Bad));

            Bad = new LinuxFilesystem();
            Bad.Fs.Root.Items.Add(new FFile("bad\\name", 0, 0, 0x1A4, new byte[1]));
            Assert.False(Plugin.CheckFilesystem(Bad));
        }
    }
}
