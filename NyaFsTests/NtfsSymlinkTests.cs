using NyaFs.Filesystem.Ntfs;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Types;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using FLink = NyaFs.Filesystem.Universal.Items.SymLink;

namespace NyaFsTests
{
    /// <summary>
    /// NTFS symbolic links: $REPARSE_POINT with the Windows (IO_REPARSE_TAG_SYMLINK) and
    /// WSL (IO_REPARSE_TAG_LX_SYMLINK) tags on write, and reading of both tags plus the
    /// directory-junction tag and the Interix "IntxLNK" layout that ntfs-3g writes.
    /// </summary>
    public class NtfsSymlinkTests
    {
        private const long ImageSize = 16L << 20;

        /// <summary>Target longer than the 16 KiB reparse point limit.</summary>
        private const int TooLongTarget = 20000;

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 29 + 11) & 0xFF)).ToArray();

        private static byte[] Build(LinuxFilesystem Fs, string Tag = null)
        {
            if (Fs.FsSize <= 0)
                Fs.FsSize = ImageSize;

            var Writer = Tag == null
                ? new NtfsWriter(Fs.FsSize, "NYASYM")
                : new NtfsWriter(Fs.FsSize, "NYASYM", Tag);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            return Writer.RawStream;
        }

        private static FilesystemEntry Find(FilesystemEntry[] Entries, string Name) =>
            Entries.Single(E => (E.ShortName == Name) || (E.ShortName == "/" + Name));

        private static LinuxFilesystem Tree()
        {
            var Fs = new LinuxFilesystem { FsSize = 32L << 20 };
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("target.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("target file payload")));
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, Pattern(70000)));

            var Dir = new FDir("dir", 0, 0, 0x1ED);
            Dir.Items.Add(new FFile("dir/inner.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("inner payload")));
            Fs.Fs.Root.Items.Add(Dir);

            var Sub = new FDir("sub", 0, 0, 0x1ED);
            Sub.Items.Add(new FFile("sub/file.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("s")));
            Fs.Fs.Root.Items.Add(Sub);

            Fs.Fs.Root.Items.Add(new FLink("abs_link", 0, 0, 0x1FF, "/target.txt"));
            Fs.Fs.Root.Items.Add(new FLink("rel_link", 0, 0, 0x1FF, "target.txt"));
            Fs.Fs.Root.Items.Add(new FLink("dir_link", 0, 0, 0x1FF, "/dir"));
            Fs.Fs.Root.Items.Add(new FLink("empty_link", 0, 0, 0x1FF, ""));
            Fs.Fs.Root.Items.Add(new FLink("long_link", 0, 0, 0x1FF, "/" + new string('x', 4000)));
            Sub.Items.Add(new FLink("sub/deep_link", 0, 0, 0x1FF, "../../target.txt"));
            Sub.Items.Add(new FLink("sub/sibling_link", 0, 0, 0x1FF, "file.txt"));
            return Fs;
        }

        [Theory]
        [InlineData("windows")]
        [InlineData("lx")]
        public void Ntfs_SymlinkRoundTrip(string Tag)
        {
            var Image = Build(Tree(), Tag);
            Assert.True(NtfsReader.IsNtfs(Image));

            var Reader = new NtfsReader(Image);
            Assert.Equal("/target.txt", Reader.ReadLink("/abs_link"));
            Assert.Equal("target.txt", Reader.ReadLink("/rel_link"));
            Assert.Equal("/" + new string('x', 4000), Reader.ReadLink("/long_link"));
            Assert.Equal("", Reader.ReadLink("/empty_link"));
            Assert.Equal("../../target.txt", Reader.ReadLink("/sub/deep_link"));
            Assert.Equal("file.txt", Reader.ReadLink("/sub/sibling_link"));

            // Regular files are unaffected by the link support.
            Assert.Equal("target file payload",
                Encoding.ASCII.GetString(Reader.Read("/target.txt")));
            Assert.Equal(Pattern(70000), Reader.Read("/big.bin"));

            // A link is an entry of its own: no user data, size 0, mode 0777.
            var Root = Reader.ReadDir("/");
            foreach (var Name in new[] { "abs_link", "rel_link", "long_link", "empty_link" })
            {
                var Entry = Find(Root, Name);
                Assert.Equal(FilesystemItemType.SymLink, Entry.NodeType);
                Assert.Equal(0u, Entry.Size);
                Assert.Equal(0x1FFu, Entry.HexMode);
                Assert.Null(Reader.Read("/" + Name));
            }

            var Sub = Reader.ReadDir("/sub");
            Assert.Equal(FilesystemItemType.SymLink, Find(Sub, "deep_link").NodeType);
            Assert.Equal(FilesystemItemType.SymLink, Find(Sub, "sibling_link").NodeType);

            // A link to a directory stays a directory entry (Windows keeps $I30 for it) but
            // still reports its target.
            Assert.Equal(FilesystemItemType.Directory, Find(Root, "dir_link").NodeType);
            Assert.Equal("/dir", Reader.ReadLink("/dir_link"));
            Assert.Empty(Reader.ReadDir("/dir_link"));
        }

        [Theory]
        [InlineData("windows")]
        [InlineData("lx")]
        public void Ntfs_SymlinkLoadStoreRoundTrip(string Tag)
        {
            var Image = Build(Tree(), Tag);

            var Fs = new LinuxFilesystem();
            new BaseFsReader(FsType.Unknown, new NtfsReader(Image)).ReadToFs(Fs);

            var Links = Fs.Fs.Root.Items.OfType<FLink>().ToDictionary(L => L.Filename, L => L.Target);
            Assert.Equal("/target.txt", Links["abs_link"]);
            Assert.Equal("target.txt", Links["rel_link"]);
            Assert.Equal("/" + new string('x', 4000), Links["long_link"]);
            Assert.Equal("", Links["empty_link"]);

            var Sub = (FDir)Fs.Fs.Root.Items.Single(I => I.Filename == "sub");
            Assert.Equal("../../target.txt",
                Sub.Items.OfType<FLink>().Single(L => L.Filename == "sub/deep_link").Target);

            var Stored = Build(Fs, Tag);
            var Reader = new NtfsReader(Stored);
            Assert.Equal("/target.txt", Reader.ReadLink("/abs_link"));
            Assert.Equal("target.txt", Reader.ReadLink("/rel_link"));
            Assert.Equal("/" + new string('x', 4000), Reader.ReadLink("/long_link"));
            Assert.Equal("../../target.txt", Reader.ReadLink("/sub/deep_link"));
            Assert.Equal(Pattern(70000), Reader.Read("/big.bin"));
        }

        [Fact]
        public void Ntfs_SymlinkTagSelectsOnDiskForm()
        {
            var Windows = Build(Tree(), "windows");
            var Lx = Build(Tree(), "lx");

            // 0xA000000C / 0xA000001D appear in the $REPARSE_POINT values (and nowhere else).
            Assert.True(CountTag(Windows, NtfsReader.TagSymlink) >= 7);
            Assert.Equal(0, CountTag(Windows, NtfsReader.TagLxSymlink));
            Assert.True(CountTag(Lx, NtfsReader.TagLxSymlink) >= 7);
            Assert.Equal(0, CountTag(Lx, NtfsReader.TagSymlink));

            // Both forms are read back identically.
            Assert.Equal("/target.txt", new NtfsReader(Windows).ReadLink("/abs_link"));
            Assert.Equal("/target.txt", new NtfsReader(Lx).ReadLink("/abs_link"));

            // The default is the WSL tag (ntfs-3g/WSL return the target verbatim).
            Assert.Equal(NtfsWriter.DefaultSymlinkTag, "lx");
            var Default = Build(Tree());
            Assert.True(CountTag(Default, NtfsReader.TagLxSymlink) >= 7);
            Assert.Equal(0, CountTag(Default, NtfsReader.TagSymlink));
        }

        private static int CountTag(byte[] Image, uint Tag)
        {
            var Needle = new[] { (byte)Tag, (byte)(Tag >> 8), (byte)(Tag >> 16), (byte)(Tag >> 24) };
            int Count = 0;
            for (int I = 0; I + 4 <= Image.Length; I++)
            {
                if ((Image[I] == Needle[0]) && (Image[I + 1] == Needle[1]) &&
                    (Image[I + 2] == Needle[2]) && (Image[I + 3] == Needle[3]))
                    Count++;
            }
            return Count;
        }

        [Theory]
        [InlineData("windows")]
        [InlineData("lx")]
        public void Ntfs_SymlinkWithHardLink(string Tag)
        {
            const ulong LinkId = 0x77;
            var Fs = new LinuxFilesystem { FsSize = ImageSize };
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("target.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("payload")));
            Fs.Fs.Root.Items.Add(new FLink("first_link", 0, 0, 0x1FF, "/target.txt")
            {
                HardlinkId = LinkId
            });

            var Dir = new FDir("d", 0, 0, 0x1ED);
            Dir.Items.Add(new FLink("d/second_link", 0, 0, 0x1FF, "/target.txt")
            {
                HardlinkId = LinkId
            });
            Fs.Fs.Root.Items.Add(Dir);

            var Reader = new NtfsReader(Build(Fs, Tag));
            Assert.Equal("/target.txt", Reader.ReadLink("/first_link"));
            Assert.Equal("/target.txt", Reader.ReadLink("/d/second_link"));

            var A = Find(Reader.ReadDir("/"), "first_link");
            var B = Find(Reader.ReadDir("/d"), "second_link");
            Assert.Equal(FilesystemItemType.SymLink, A.NodeType);
            Assert.Equal(FilesystemItemType.SymLink, B.NodeType);
            Assert.NotNull(A.InodeId);
            Assert.Equal(A.InodeId, B.InodeId);
            Assert.Equal(2u, A.LinkCount);
            Assert.Equal(2u, B.LinkCount);
            Assert.Equal(0u, A.Size);
        }

        [Theory]
        [InlineData("windows")]
        [InlineData("lx")]
        public void Ntfs_SymlinkRejectsTooLongTarget(string Tag)
        {
            var Fs = new LinuxFilesystem { FsSize = ImageSize };
            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF,
                "/" + new string('z', TooLongTarget)));

            var Writer = new NtfsWriter(ImageSize, "NYASYM", Tag);
            Assert.False(Writer.CheckFilesystem(Fs));
            Assert.Throws<InvalidOperationException>(() => Writer.WriteFs(Fs));

            // A target that still fits the 16 KiB reparse buffer is accepted.
            var Ok = new LinuxFilesystem { FsSize = ImageSize };
            Ok.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "/" + new string('z', 3000)));
            Assert.True(new NtfsWriter(ImageSize, "NYASYM", Tag).CheckFilesystem(Ok));
        }

        [Fact]
        public void Ntfs_SymlinkRejectsUnknownTagAndTypeMismatch()
        {
            var Plain = new LinuxFilesystem { FsSize = ImageSize };
            Plain.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "target"));
            Assert.False(new NtfsWriter(ImageSize, "NYASYM", "amiga").CheckFilesystem(Plain));
            Assert.Throws<InvalidOperationException>(() =>
                new NtfsWriter(ImageSize, "NYASYM", "amiga").WriteFs(Plain));

            // A file and a link cannot share one MFT record.
            var Mixed = new LinuxFilesystem { FsSize = ImageSize };
            Mixed.Fs.Root.Items.Add(new FFile("a.txt", 0, 0, 0x1A4, new byte[1])
            {
                HardlinkId = 0x11
            });
            Mixed.Fs.Root.Items.Add(new FLink("b", 0, 0, 0x1FF, "target")
            {
                HardlinkId = 0x11
            });
            Assert.False(new NtfsWriter(ImageSize, "NYASYM").CheckFilesystem(Mixed));
        }

        [Theory]
        [InlineData("windows")]
        [InlineData("lx")]
        public void Ntfs_SymlinkStoreViaPipeline(string Tag)
        {
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "nyafs_ntfs_symlink.img");
            try
            {
                var Parser = new NyaFs.Processor.Scripting.ScriptParser(
                    new NyaFs.Processor.Scripting.ScriptBaseAll());
                var Proc = new NyaFs.Processor.ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(
                    new NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins.NtfsFilesystemPlugin());

                var Fs = Tree();
                Fs.FsSize = 32L << 20;
                Proc.SetFs(Fs);

                Proc.Process(Parser.ParseScript("t", new[]
                {
                    "set ramfs ntfs.label PIPESYM",
                    "set ramfs ntfs.symlink-tag " + Tag,
                    "store \"" + Path + "\" ramfs ntfs"
                }));

                var Reader = new NtfsReader(System.IO.File.ReadAllBytes(Path));
                Assert.Equal("/target.txt", Reader.ReadLink("/abs_link"));
                Assert.Equal("target.txt", Reader.ReadLink("/rel_link"));
                Assert.Equal("../../target.txt", Reader.ReadLink("/sub/deep_link"));
                Assert.Equal(Pattern(70000), Reader.Read("/big.bin"));
            }
            finally
            {
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
                if (System.IO.File.Exists(Path))
                    System.IO.File.Delete(Path);
            }
        }

        private static byte[] LoadFixture(string Name = "ntfs_symlink")
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "ntfs",
                Name + ".img.gz");
            if (!File.Exists(Path))
                return null;

            using var Stream = System.IO.File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Output = new MemoryStream();
            Gzip.CopyTo(Output);
            return Output.ToArray();
        }

        /// <summary>
        /// Fixture made by ntfs-3g itself (see tools/make_ntfs_symlink_fixture.py):
        /// POSIX "IntxLNK" links, Windows symlink reparse points written through the
        /// system.ntfs_reparse_data xattr, a junction and a WSL link.
        /// </summary>
        [Fact]
        public void Ntfs_RealImageSymlinks()
        {
            var Image = LoadFixture();
            if (Image == null)
                return;

            Assert.True(NtfsReader.IsNtfs(Image));
            var Reader = new NtfsReader(Image);

            // ntfs-3g POSIX links (a plain file with SYSTEM + "IntxLNK" data).
            Assert.Equal("/target.txt", Reader.ReadLink("/abs_link"));
            Assert.Equal("target.txt", Reader.ReadLink("/rel_link"));
            Assert.Equal("/target_dir", Reader.ReadLink("/dir_link"));
            Assert.Equal("../x/y", Reader.ReadLink("/rel_deep"));
            Assert.Equal("/" + new string('u', 4000), Reader.ReadLink("/long_link"));

            // Windows / WSL reparse points (reparse data set as an xattr by ntfs-3g).
            Assert.Equal("/target.txt", Reader.ReadLink("/win_abs"));
            Assert.Equal("target.txt", Reader.ReadLink("/win_rel"));
            Assert.Equal("/" + new string('w', 4000), Reader.ReadLink("/win_long"));
            Assert.Equal("/target_dir", Reader.ReadLink("/lx_link"));

            // Directory reparse points stay directories; the junction reports its target.
            var Root = Reader.ReadDir("/");
            Assert.Equal(FilesystemItemType.Directory, Find(Root, "junction").NodeType);
            Assert.Equal(FilesystemItemType.Directory, Find(Root, "win_dir").NodeType);
            Assert.Equal(FilesystemItemType.Directory, Find(Root, "win_rel_dir").NodeType);
            Assert.Equal(@"C:\target_dir", Reader.ReadLink("/junction"));
            Assert.Equal("/target_dir", Reader.ReadLink("/win_dir"));
            Assert.Equal("target_dir", Reader.ReadLink("/win_rel_dir"));

            // The POSIX link is a file record, so it is a link entry, not a directory.
            Assert.Equal(FilesystemItemType.SymLink, Find(Root, "dir_link").NodeType);
            Assert.Equal(FilesystemItemType.SymLink, Find(Root, "long_link").NodeType);
            Assert.Equal(0u, Find(Root, "win_abs").Size);
            Assert.Equal(0x1FFu, Find(Root, "win_abs").HexMode);

            // Regular data is untouched: 100 KB pattern and the target file.
            Assert.Equal(100000, Reader.Read("/big.bin").Length);
            Assert.Equal("target file payload",
                Encoding.ASCII.GetString(Reader.Read("/target.txt")));
            Assert.Equal("inner payload",
                Encoding.ASCII.GetString(Reader.Read("/target_dir/inner.txt")));

            // None of the links exposes its raw reparse data as file content.
            foreach (var Name in new[] { "abs_link", "win_abs", "lx_link", "long_link",
                "win_long", "junction" })
                Assert.Null(Reader.Read("/" + Name));
        }

        /// <summary>
        /// Second fixture: the same volume mounted read-write, so ntfs-3g itself created the
        /// POSIX symlinks (rw_*) and grew $MFT into two runs, which exercises the multi-run
        /// runlist reader.
        /// </summary>
        [Fact]
        public void Ntfs_RealImageSymlinksCreatedByNtfs3g()
        {
            var Image = LoadFixture("ntfs_symlink_rw");
            if (Image == null)
                return;

            Assert.True(NtfsReader.IsNtfs(Image));
            var Reader = new NtfsReader(Image);

            Assert.Equal("/target.txt", Reader.ReadLink("/rw_abs"));
            Assert.Equal("target.txt", Reader.ReadLink("/rw_rel"));
            Assert.Equal("/target_dir", Reader.ReadLink("/rw_dir"));
            Assert.Equal("../../a/b", Reader.ReadLink("/rw_deep"));

            // The links created before the volume was mounted read-write are still intact.
            Assert.Equal("/target.txt", Reader.ReadLink("/abs_link"));
            Assert.Equal("/target.txt", Reader.ReadLink("/win_abs"));
            Assert.Equal("/target_dir", Reader.ReadLink("/lx_link"));

            // Files written through the (fragmented) MFT are read completely.
            Assert.Equal(100000, Reader.Read("/big.bin").Length);
            Assert.Equal("extra\n", Encoding.ASCII.GetString(Reader.Read("/extra.txt")));
            Assert.Equal("inner payload",
                Encoding.ASCII.GetString(Reader.Read("/target_dir/inner.txt")));

            var Root = Reader.ReadDir("/");
            Assert.Equal(FilesystemItemType.SymLink, Find(Root, "rw_abs").NodeType);
            Assert.Equal(0u, Find(Root, "rw_abs").Size);
            Assert.Equal(20, Root.Length);
        }

        [Fact]
        public void Ntfs_RealImageSymlinkLoadStoreRoundTrip()
        {
            var Image = LoadFixture();
            if (Image == null)
                return;

            var Fs = new LinuxFilesystem();
            new BaseFsReader(FsType.Unknown, new NtfsReader(Image)).ReadToFs(Fs);

            var Links = Fs.Fs.Root.Items.OfType<FLink>().ToDictionary(L => L.Filename, L => L.Target);
            Assert.Equal("/target.txt", Links["abs_link"]);
            Assert.Equal("target.txt", Links["rel_link"]);
            Assert.Equal("../x/y", Links["rel_deep"]);
            Assert.Equal("/" + new string('u', 4000), Links["long_link"]);
            Assert.Equal("/target.txt", Links["win_abs"]);
            Assert.Equal("target.txt", Links["win_rel"]);
            Assert.Equal("/" + new string('w', 4000), Links["win_long"]);
            Assert.Equal("/target_dir", Links["lx_link"]);

            // Store the imported tree and read it back: the POSIX targets survive.
            foreach (var Tag in new[] { "windows", "lx" })
            {
                var Stored = Build(Fs, Tag);
                var Reader = new NtfsReader(Stored);
                Assert.Equal("/target.txt", Reader.ReadLink("/abs_link"));
                Assert.Equal("target.txt", Reader.ReadLink("/rel_link"));
                Assert.Equal("../x/y", Reader.ReadLink("/rel_deep"));
                Assert.Equal("/" + new string('u', 4000), Reader.ReadLink("/long_link"));
                Assert.Equal("/" + new string('w', 4000), Reader.ReadLink("/win_long"));
                Assert.Equal("target file payload",
                    Encoding.ASCII.GetString(Reader.Read("/target.txt")));
            }
        }
    }
}
