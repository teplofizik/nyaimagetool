using NyaFs.Filesystem.Apfs;
using NyaFs.Filesystem.Ext2;
using NyaFs.Filesystem.Fat;
using NyaFs.Filesystem.ExFat;
using NyaFs.Filesystem.Gfs2;
using NyaFs.Filesystem.Hfs;
using NyaFs.Filesystem.Jfs;
using NyaFs.Filesystem.Ntfs;
using NyaFs.Filesystem.Ocfs2;
using NyaFs.Filesystem.Reiserfs;
using NyaFs.Filesystem.SquashFs;
using NyaFs.Filesystem.SquashFs.Types;
using NyaFs.Filesystem.Ufs;
using NyaFs.Filesystem.UbiFs;
using NyaFs.Filesystem.UbiFs.Ubifs;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.Filesystem.Xfs;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using NyaBtrfsReader = NyaFsBtrfs.BtrfsReader;
using NyaBtrfsWriter = NyaFsBtrfs.BtrfsWriter;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using System;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    /// <summary>
    /// load -> universal model -> store must preserve the timestamps that the on-disk
    /// format can represent (instead of writers stamping DateTime.Now / the build time).
    /// </summary>
    public class TimestampRoundTripTests
    {
        private static readonly DateTime Created = new DateTime(2021, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        private static readonly DateTime Modified = new DateTime(2021, 6, 7, 8, 9, 10, DateTimeKind.Utc);

        private static LinuxFilesystem Tree(long Size)
        {
            var Fs = new LinuxFilesystem { FsSize = Size };
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Created = Created;
            Fs.Fs.Root.Modified = Modified;

            var File = new FFile("file.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("timestamps"))
            {
                Created = Created,
                Modified = Modified
            };
            Fs.Fs.Root.Items.Add(File);

            var Dir = new FDir("dir", 0, 0, 0x1ED) { Created = Created, Modified = Modified };
            Dir.Items.Add(new FFile("dir/inner.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("inner"))
            {
                Created = Created,
                Modified = Modified
            });
            Fs.Fs.Root.Items.Add(Dir);

            return Fs;
        }

        private static byte[] Build(IFilesystemBuilder Builder, LinuxFilesystem Fs)
        {
            BaseFsWriter.Populate(Builder, Fs);
            return Builder.GetFilesystemImage();
        }

        private static FilesystemEntry Entry(FilesystemEntry[] Entries, string Name) =>
            Entries.Single(E => E.Path.TrimEnd('/').Split('/').Last() == Name);

        private static void CheckRoot(FilesystemEntry[] Entries, bool ExpectCreated = true)
        {
            var File = Entry(Entries, "file.txt");
            Assert.Equal(Modified, File.Modified);
            if (ExpectCreated)
                Assert.Equal(Created, File.Created);

            var Dir = Entry(Entries, "dir");
            Assert.Equal(FilesystemItemType.Directory, Dir.NodeType);
            Assert.Equal(Modified, Dir.Modified);
            if (ExpectCreated)
                Assert.Equal(Created, Dir.Created);
        }

        [Fact]
        public void Ext4_PreservesTimestamps()
        {
            var Fs = Tree(8L << 20);
            var Data = Build(new Ext4FsBuilder(8u << 20), Fs);

            var Reader = new Ext4FsReader(Data);
            // The ext builder writes 128-byte inodes (no i_crtime), so only the
            // modification time can come back; Created is mapped onto i_ctime on write.
            CheckRoot(Reader.ReadDir("/"), ExpectCreated: false);
            Assert.Equal(Modified, Entry(Reader.ReadDir("/dir"), "inner.txt").Modified);
        }

        [Fact]
        public void Xfs_PreservesTimestamps()
        {
            var Fs = Tree(32L << 20);
            var Writer = new XfsWriter(XfsWriter.ImageSize(Fs));
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            var Reader = new XfsReader(Writer.RawStream);
            CheckRoot(Reader.ReadDir("/"));
            Assert.Equal(Modified, Entry(Reader.ReadDir("/dir"), "inner.txt").Modified);
        }

        [Fact]
        public void Btrfs_PreservesTimestamps()
        {
            var Fs = Tree(32L << 20);
            var Writer = new NyaBtrfsWriter(Fs.FsSize, "TIMES", 4096);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            var Reader = new NyaBtrfsReader(Writer.RawStream);
            CheckRoot(Reader.ReadDir("/"));
            Assert.Equal(Modified, Entry(Reader.ReadDir("/dir"), "inner.txt").Modified);
        }

        [Fact]
        public void Ntfs_PreservesTimestamps()
        {
            var Fs = Tree(16L << 20);
            var Writer = new NtfsWriter(Fs.FsSize, "TIMES");
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            var Reader = new NtfsReader(Writer.RawStream);
            CheckRoot(Reader.ReadDir("/"));
            Assert.Equal(Modified, Entry(Reader.ReadDir("/dir"), "inner.txt").Modified);
        }

        [Fact]
        public void Apfs_PreservesTimestamps()
        {
            var Fs = Tree(8L << 20);
            var Data = Build(new ApfsFsBuilder(8L << 20), Fs);

            var Reader = new ApfsReader(Data);
            CheckRoot(Reader.ReadDir("/"));
            Assert.Equal(Modified, Entry(Reader.ReadDir("/dir"), "inner.txt").Modified);
        }

        [Fact]
        public void Ufs1_PreservesModificationTime()
        {
            var Fs = Tree(32L << 20);
            var Data = Build(new UfsFsBuilder(Fs.FsSize, "TIMES", 1), Fs);

            var Reader = new UfsReader(Data);
            // UFS1 has no birth time, so only the modification time is expected.
            var File = Entry(Reader.ReadDir("/"), "file.txt");
            Assert.Equal(Modified, File.Modified);

            var Dir = Entry(Reader.ReadDir("/"), "dir");
            Assert.Equal(Modified, Dir.Modified);
        }

        [Fact]
        public void Ufs2_PreservesTimestamps()
        {
            var Fs = Tree(32L << 20);
            var Data = Build(new UfsFsBuilder(Fs.FsSize, "TIMES", 2), Fs);

            var Reader = new UfsReader(Data);
            CheckRoot(Reader.ReadDir("/"));
            Assert.Equal(Modified, Entry(Reader.ReadDir("/dir"), "inner.txt").Modified);
        }

        [Fact]
        public void Reiserfs_PreservesTimestamps()
        {
            var Fs = Tree(64L << 20);
            var Data = Build(new ReiserfsFsBuilder(Fs.FsSize, "TIMES"), Fs);

            var Reader = new ReiserfsReader(Data);
            CheckRoot(Reader.ReadDir("/"));
            Assert.Equal(Modified, Entry(Reader.ReadDir("/dir"), "inner.txt").Modified);
        }

        [Fact]
        public void Gfs2_PreservesTimestamps()
        {
            var Fs = Tree(32L << 20);
            var Data = Build(new Gfs2FsBuilder(Fs.FsSize, "TIMES"), Fs);

            var Reader = new Gfs2Reader(Data);
            CheckRoot(Reader.ReadDir("/"));
            Assert.Equal(Modified, Entry(Reader.ReadDir("/dir"), "inner.txt").Modified);
        }

        [Fact]
        public void Ocfs2_PreservesTimestamps()
        {
            var Fs = Tree(16L << 20);
            var Data = Build(new Ocfs2FsBuilder(Fs.FsSize, "TIMES"), Fs);

            var Reader = new Ocfs2Reader(Data);
            CheckRoot(Reader.ReadDir("/"));
            Assert.Equal(Modified, Entry(Reader.ReadDir("/dir"), "inner.txt").Modified);
        }

        [Fact]
        public void Jfs_PreservesTimestamps()
        {
            var Fs = Tree(16L << 20);
            var Data = Build(new JfsFsBuilder(Fs.FsSize, 1), Fs);

            var Reader = new JfsReader(Data);
            CheckRoot(Reader.ReadDir("/"));
            Assert.Equal(Modified, Entry(Reader.ReadDir("/dir"), "inner.txt").Modified);
        }

        [Fact]
        public void HfsPlus_PreservesTimestamps()
        {
            var Fs = Tree(32L << 20);
            var Data = Build(new HfsPlusFsBuilder(Fs.FsSize, "TIMES"), Fs);

            var Reader = new HfsPlusReader(Data);
            CheckRoot(Reader.ReadDir("/"));
            Assert.Equal(Modified, Entry(Reader.ReadDir("/dir"), "inner.txt").Modified);
        }

        [Fact]
        public void Hfs_PreservesTimestamps()
        {
            var Fs = Tree(4L << 20);
            var Data = Build(new HfsFsBuilder(Fs.FsSize, "TIMES"), Fs);

            var Reader = new HfsReader(Data);
            CheckRoot(Reader.ReadDir("/"));
            Assert.Equal(Modified, Entry(Reader.ReadDir("/dir"), "inner.txt").Modified);
        }

        [Fact]
        public void Fat_PreservesTimestamps()
        {
            var Fs = Tree(4L << 20);
            var Data = Build(new FatFsBuilder(Fs.FsSize), Fs);

            var Reader = new FatFsReader(Data);
            CheckRoot(Reader.ReadDir("/"));
            Assert.Equal(Modified, Entry(Reader.ReadDir("/dir"), "inner.txt").Modified);
        }

        [Fact]
        public void ExFat_PreservesTimestamps()
        {
            var Fs = Tree(16L << 20);
            var Data = Build(new ExFatBuilder(Fs.FsSize), Fs);

            var Reader = new ExFatReader(Data);
            CheckRoot(Reader.ReadDir("/"));
            Assert.Equal(Modified, Entry(Reader.ReadDir("/dir"), "inner.txt").Modified);
        }

        [Fact]
        public void SquashFs_PreservesModificationTime()
        {
            var Fs = Tree(0);
            var Data = Build(new SquashFsBuilder(SqCompressionType.Gzip), Fs);

            var Reader = new SquashFsReader(Data);
            var File = Entry(Reader.ReadDir("/"), "file.txt");
            Assert.Equal(Modified, File.Modified);

            var Dir = Entry(Reader.ReadDir("/"), "dir");
            Assert.Equal(Modified, Dir.Modified);
            Assert.Equal(Modified, Entry(Reader.ReadDir("/dir"), "inner.txt").Modified);
        }

        [Fact]
        public void Ubifs_PreservesModificationTime()
        {
            const int PageSize = 0x800;
            const int PebSize = 0x20000;
            const int LebSize = PebSize - 2 * PageSize;

            var Fs = Tree(0);
            var Builder = new UbifsBuilder(LebSize, 1, PageSize) { Compression = UbifsCompression.None };
            BaseFsWriter.Populate(Builder, Fs);

            var Image = new UbiFsBuilder(Builder, PebSize, PageSize) { VolumeName = "rootfs" }
                .GetFilesystemImage();
            var Ubi = new UbiFsReader(Image);
            var Volume = Ubi.FindVolume("rootfs");
            Assert.NotNull(Volume);

            var Reader = new UbifsReader(Ubi, Volume);
            var File = Entry(Reader.ReadDir("/"), "file.txt");
            Assert.Equal(Modified, File.Modified);

            var Dir = Entry(Reader.ReadDir("/"), "dir");
            Assert.Equal(Modified, Dir.Modified);
            Assert.Equal(Modified, Entry(Reader.ReadDir("/dir"), "inner.txt").Modified);
        }

        [Fact]
        public void Fat_RoundsToTwoSecondResolution()
        {
            var Fs = new LinuxFilesystem { FsSize = 4L << 20 };
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("odd.txt", 0, 0, 0x1A4, Array.Empty<byte>())
            {
                Created = new DateTime(2021, 2, 3, 4, 5, 7),
                Modified = new DateTime(2021, 2, 3, 4, 5, 7)
            });

            var Data = Build(new FatFsBuilder(Fs.FsSize), Fs);
            var Entry = new FatFsReader(Data).ReadDir("/").Single(E => E.Path.TrimEnd('/').Split('/').Last() == "odd.txt");

            // DOS timestamps only store even seconds.
            Assert.Equal(6, Entry.Modified.Second);
            Assert.Equal(6, Entry.Created.Second);
        }

        [Fact]
        public void Ext4_LoadStore_PreservesTimestamps()
        {
            var Fs = Tree(8L << 20);
            var Data = Build(new Ext4FsBuilder(8u << 20), Fs);

            var Loaded = new LinuxFilesystem();
            new NyaFs.ImageFormat.Elements.Fs.Reader.BaseFsReader(
                NyaFs.ImageFormat.Types.FsType.Ext4, new Ext4FsReader(Data)).ReadToFs(Loaded);

            var Writer = new BaseFsWriter(new Ext4FsBuilder(8u << 20));
            Writer.WriteFs(Loaded);

            var Reader = new Ext4FsReader(Writer.RawStream);
            CheckRoot(Reader.ReadDir("/"), ExpectCreated: false);
            Assert.Equal(Modified, Entry(Reader.ReadDir("/dir"), "inner.txt").Modified);
        }

        [Fact]
        public void Xfs_LoadStore_PreservesTimestamps()
        {
            var Fs = Tree(32L << 20);
            var First = new XfsWriter(XfsWriter.ImageSize(Fs));
            First.WriteFs(Fs);

            var Loaded = new LinuxFilesystem();
            new NyaFs.ImageFormat.Elements.Fs.Reader.BaseFsReader(
                NyaFs.ImageFormat.Types.FsType.Xfs, new XfsReader(First.RawStream)).ReadToFs(Loaded);

            var Second = new XfsWriter(XfsWriter.ImageSize(Loaded));
            Second.WriteFs(Loaded);

            var Reader = new XfsReader(Second.RawStream);
            CheckRoot(Reader.ReadDir("/"));
            Assert.Equal(Modified, Entry(Reader.ReadDir("/dir"), "inner.txt").Modified);
        }

        [Fact]
        public void DefaultTimes_AreNotReplacedWithEpoch()
        {
            // A tree built without timestamps must keep the writers' historical default
            // (build time) instead of writing 1970-01-01.
            var Fs = new LinuxFilesystem { FsSize = 8L << 20 };
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("plain.txt", 0, 0, 0x1A4, Array.Empty<byte>())
            {
                Created = DateTime.MinValue,
                Modified = DateTime.MinValue
            });

            var Data = Build(new Ext4FsBuilder(8u << 20), Fs);
            var Entry = new Ext4FsReader(Data).ReadDir("/").Single(E => E.ShortName == "plain.txt");

            Assert.True(Entry.Modified.Year >= 2024);
        }
    }
}
