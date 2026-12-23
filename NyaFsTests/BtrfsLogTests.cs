using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFsBtrfs;
using Xunit;

namespace NyaFsTests
{
    /// <summary>
    /// Btrfs tree-log replay: a real dirty snapshot taken while mounted (after fsyncs,
    /// before unmount) plus the clean fixtures (which must not claim a pending log).
    /// </summary>
    public class BtrfsLogTests
    {
        private static byte[] Fixture(string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "btrfs", Name);
            using (var Stream = File.OpenRead(Path))
            using (var Gzip = new GZipStream(Stream, CompressionMode.Decompress))
            using (var Output = new MemoryStream())
            {
                Gzip.CopyTo(Output);
                return Output.ToArray();
            }
        }

        private static byte[] Pattern(int Seed, int Length)
        {
            var Res = new byte[Length];
            for (int I = 0; I < Length; I++)
                Res[I] = (byte)((I * 37 + Seed) & 0xFF);
            return Res;
        }

        [Fact]
        public void DirtySnapshot_TreeLogIsReplayed()
        {
            var Data = Fixture("btrfs-logtree-dirty.img.gz");
            var R = new BtrfsReader(Data);

            Assert.True(R.LogTreePresent);
            Assert.True(R.LogTreeReplayed, R.LogTreeError);
            Assert.Null(R.LogTreeError);
            Assert.True(R.LogTreeReplayedItems > 0);
            Assert.True(R.IsComplete);

            var Root = R.ReadDir("/");
            var Names = Root.Select(E => E.Path.TrimStart('/')).OrderBy(N => N, StringComparer.Ordinal).ToArray();
            Assert.Contains("keep.txt", Names);
            Assert.Contains("modify.txt", Names);
            Assert.Contains("new.txt", Names);
            Assert.Contains("newdir", Names);
            Assert.Contains("renamed.txt", Names);
            Assert.Contains("trunc.txt", Names);
            Assert.Contains("dir1", Names);
            Assert.Contains("dirB", Names);
            Assert.Contains("big.bin", Names);
            Assert.Contains("truncbig.bin", Names);
            Assert.Contains("large_new.bin", Names);
            Assert.Contains("sym", Names);
            Assert.DoesNotContain("delete.txt", Names);
            Assert.DoesNotContain("rename.txt", Names);
            Assert.DoesNotContain("dirA", Names);

            Assert.Equal("keep-old", Encoding.ASCII.GetString(R.Read("/keep.txt")));
            Assert.Equal("MODIFY-NEW", Encoding.ASCII.GetString(R.Read("/modify.txt")));
            Assert.Equal("brand new file", Encoding.ASCII.GetString(R.Read("/new.txt")));
            Assert.Equal("inside newdir", Encoding.ASCII.GetString(R.Read("/newdir/inside.txt")));
            Assert.Equal("rename-me", Encoding.ASCII.GetString(R.Read("/renamed.txt")));
            Assert.Equal("child-old", Encoding.ASCII.GetString(R.Read("/dir1/child.txt")));
            Assert.Equal("added in dirB", Encoding.ASCII.GetString(R.Read("/dirB/added.txt")));
            Assert.Equal(Pattern(9, 16000), R.Read("/dirB/large_inside.bin"));
            Assert.Equal(Pattern(11, 9000), R.Read("/large_new.bin"));
            Assert.Equal(Pattern(5, 20000).Take(5000).ToArray(), R.Read("/truncbig.bin"));
            var ExpectedBig = Pattern(3, 20000).Concat(Encoding.ASCII.GetBytes("+APPEND-DATA+")).ToArray();
            Assert.Equal(ExpectedBig, R.Read("/big.bin"));
            Assert.Equal(("0123456789" + "0123456789" + "0123456789" + "0123456789" + "0123456789"),
                Encoding.ASCII.GetString(R.Read("/trunc.txt")));
            Assert.Equal("keep.txt", R.ReadLink("/sym"));

            var Keep = Root.Single(E => E.Path == "/keep.txt");
            Assert.NotNull(Keep.Xattrs);
            Assert.Equal("xval", Encoding.UTF8.GetString(Keep.Xattrs["user.test"]));
        }

        [Fact]
        public void CleanFixtures_HaveNoPendingTreeLog()
        {
            foreach (var Name in new[] { "btrfs-basic.img.gz", "btrfs-mixed.img.gz", "btrfs-hardlink.img.gz" })
            {
                var Data = Fixture(Name);
                var R = new BtrfsReader(Data);
                Assert.False(R.LogTreePresent);
                Assert.False(R.LogTreeReplayed);
                Assert.Equal(0, R.LogTreeReplayedItems);
                Assert.Null(R.LogTreeError);
                Assert.True(R.IsComplete);
                Assert.NotNull(R.ReadDir("/"));
            }
        }

        [Fact]
        public void CorruptTreeLog_FallsBackToCommittedTreeAndMarksIncomplete()
        {
            var Data = Fixture("btrfs-logtree-dirty.img.gz");
            int Sb = BtrfsFormat.SuperblockOffset;
            Data[Sb + BtrfsFormat.SbLogRoot + 0] = 0xEF;
            Data[Sb + BtrfsFormat.SbLogRoot + 1] = 0xBE;
            Data[Sb + BtrfsFormat.SbLogRoot + 2] = 0xAD;
            Data[Sb + BtrfsFormat.SbLogRoot + 3] = 0xDE;
            for (int I = 4; I < 8; I++) Data[Sb + BtrfsFormat.SbLogRoot + I] = 0;
            uint Crc = BtrfsTreeReader.Crc32c(Data, Sb + 32, 4096 - 32);
            Data[Sb + 0] = (byte)Crc;
            Data[Sb + 1] = (byte)(Crc >> 8);
            Data[Sb + 2] = (byte)(Crc >> 16);
            Data[Sb + 3] = (byte)(Crc >> 24);

            var R = new BtrfsReader(Data);
            Assert.True(R.LogTreePresent);
            Assert.False(R.LogTreeReplayed);
            Assert.NotNull(R.LogTreeError);
            Assert.False(R.IsComplete);

            // Committed tree still visible: delete.txt present, modify.txt not updated.
            Assert.Contains(R.ReadDir("/"), E => E.Path == "/delete.txt");
            Assert.Equal("modify-old", Encoding.ASCII.GetString(R.Read("/modify.txt")));
            Assert.Equal("keep-old", Encoding.ASCII.GetString(R.Read("/keep.txt")));
        }

        [Fact]
        public void DirtySnapshot_ImportsReplayedTreeThroughPlugin()
        {
            var Data = Fixture("btrfs-logtree-dirty.img.gz");
            var Plugin = new BtrfsFilesystemPlugin();
            var Fs = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Data).ReadToFs(Fs);
            Assert.True(Fs.ReadComplete);

            var Root = Fs.Fs.Root;
            Assert.DoesNotContain(Root.Items, I => I.ShortFilename == "delete.txt");
            Assert.Contains(Root.Items, I => I.ShortFilename == "new.txt");
            var NewDir = (NyaFs.Filesystem.Universal.Items.Dir)Root.Items.Single(I => I.ShortFilename == "newdir");
            Assert.Contains(NewDir.Items, I => I.ShortFilename == "inside.txt");
        }
    }
}
