using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Xfs;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    /// <summary>
    /// XFS internal log replay. Fixture: real 320 MiB XFS v5 image captured
    /// while mounted after fsync-only changes (see
    /// tools/make_xfs_logtree_fixture.py); generated with mkfs.xfs 6.18 and
    /// kernel 6.18 in WSL. Expected state was verified by mounting the
    /// dirty snapshot with the kernel (which replayed its log).
    /// </summary>
    public class XfsLogTests
    {
        private static readonly Lazy<byte[]> Dirty = new Lazy<byte[]>(() =>
            ReadFixture("xfs/xfs-log-dirty.img.gz"));

        private static byte[] ReadFixture(string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", Name);
            Assert.True(File.Exists(Path), "missing fixture " + Path);
            using (var Stream = File.OpenRead(Path))
            using (var Gzip = new GZipStream(Stream, CompressionMode.Decompress))
            using (var Output = new MemoryStream())
            {
                Gzip.CopyTo(Output);
                return Output.ToArray();
            }
        }

        private static byte[] Pattern(int Seed, int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 37 + Seed) & 0xFF)).ToArray();

        private static uint Be32(byte[] Data, long Offset) =>
            (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) |
                   (Data[Offset + 2] << 8) | Data[Offset + 3]);

        private static ulong Be64(byte[] Data, long Offset) =>
            ((ulong)Be32(Data, Offset) << 32) | Be32(Data, Offset + 4);

        [Fact]
        public void DirtySnapshot_LogIsReplayed()
        {
            var R = new XfsReader(Dirty.Value);
            Assert.True(R.LogPresent);
            Assert.True(R.LogDirty);
            Assert.Null(R.LogError);
            Assert.True(R.LogReplayed);
            Assert.True(R.IsComplete);
            Assert.True(R.LogReplayedItems > 0);

            var Root = R.ReadDir("/");
            var Names = Root.Select(E => E.ShortName).ToArray();
            Assert.Contains("keep.txt", Names);
            Assert.Contains("modify.txt", Names);
            Assert.Contains("new.txt", Names);
            Assert.Contains("newdir", Names);
            Assert.Contains("renamed.txt", Names);
            Assert.Contains("sym", Names);
            Assert.DoesNotContain("delete.txt", Names);
            Assert.DoesNotContain("rename.txt", Names);
            Assert.DoesNotContain("dirA", Names);
            Assert.Contains("dirB", Names);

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
            Assert.Equal(Pattern(3, 20000).Concat(Encoding.ASCII.GetBytes("+APPEND-DATA+")).ToArray(),
                R.Read("/big.bin"));
            Assert.Equal("0123456789" + "0123456789" + "0123456789" + "0123456789" + "0123456789",
                Encoding.ASCII.GetString(R.Read("/trunc.txt")));
            Assert.Equal("keep.txt", R.ReadLink("/sym"));

            var Keep = Root.Single(E => E.ShortName == "keep.txt");
            Assert.NotNull(Keep.Xattrs);
            Assert.Equal("xval", Encoding.UTF8.GetString(Keep.Xattrs["user.test"]));
            Assert.Equal("oldval", Encoding.UTF8.GetString(Keep.Xattrs["user.old"]));
        }

        [Fact]
        public void DirtySnapshot_ImportsReplayedTreeThroughPlugin()
        {
            var Plugin = new XfsFilesystemPlugin();
            var Fs = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Dirty.Value).ReadToFs(Fs);
            Assert.True(Fs.ReadComplete);

            var Root = Fs.Fs.Root;
            Assert.DoesNotContain(Root.Items, I => I.ShortFilename == "delete.txt");
            Assert.DoesNotContain(Root.Items, I => I.ShortFilename == "rename.txt");
            Assert.Contains(Root.Items, I => I.ShortFilename == "new.txt");
            var NewDir = (NyaFs.Filesystem.Universal.Items.Dir)Root.Items.Single(I => I.ShortFilename == "newdir");
            Assert.Contains(NewDir.Items, I => I.ShortFilename == "inside.txt");
            var DirB = (NyaFs.Filesystem.Universal.Items.Dir)Root.Items.Single(I => I.ShortFilename == "dirB");
            Assert.Contains(DirB.Items, I => I.ShortFilename == "added.txt");
            Assert.Contains(DirB.Items, I => I.ShortFilename == "large_inside.bin");
        }

        [Fact]
        public void CleanFixtures_HaveNoDirtyLog()
        {
            foreach (var Data in new[]
            {
                ReadFixture("xfs_v5_sample.img.gz"),
                ReadFixture("xfs/xfs-attrs-sparse.img.gz")
            })
            {
                var R = new XfsReader(Data);
                Assert.False(R.LogDirty);
                Assert.False(R.LogReplayed);
                Assert.Equal(0, R.LogReplayedItems);
                Assert.Null(R.LogError);
                Assert.True(R.IsComplete);
                Assert.NotEmpty(R.ReadDir("/"));
            }
        }

        [Fact]
        public void CorruptLog_FallsBackToCommittedTreeAndMarksIncomplete()
        {
            var Data = (byte[])Dirty.Value.Clone();
            uint Bs = Be32(Data, 4);
            uint AgBlocks = Be32(Data, 0x54);
            uint LogBlocks = Be32(Data, 0x60);
            int AgBlkLog = Data[0x7C];
            ulong LogStart = Be64(Data, 0x30);
            ulong Agno = LogStart >> AgBlkLog;
            ulong Agbno = LogStart & ((1UL << AgBlkLog) - 1);
            long LogOffset = (long)((Agno * AgBlocks + Agbno) * Bs);
            long LogLength = (long)LogBlocks * Bs;
            int LogBlocks512 = (int)(LogLength / 512);

            const uint Magic = 0xFEEDBABE;
            ulong MaxLsn = 0;
            int HeadBlk = -1;
            for (int Blk = 0; Blk < LogBlocks512; Blk++)
            {
                long Off = LogOffset + (long)Blk * 512;
                if (Be32(Data, Off) != Magic)
                    continue;
                if ((Be32(Data, Off + 300) & 0xFFFF) != 1)
                    continue;
                uint NumOps = Be32(Data, Off + 40);
                if (NumOps == 0)
                    continue;
                ulong Lsn = Be64(Data, Off + 16);
                if ((Lsn & 0xFFFFFFFFUL) != (ulong)Blk)
                    continue;
                if (Lsn > MaxLsn)
                {
                    MaxLsn = Lsn;
                    HeadBlk = Blk;
                }
            }
            Assert.True(HeadBlk >= 0);

            // The head record's data starts after its one 512-byte header
            // block; corrupt the type of its first redo item to an
            // unsupported value.
            long DataStart = LogOffset + (long)(HeadBlk + 1) * 512;
            int Pos = 0;
            long Payload = -1;
            for (int Op = 0; Op < 3; Op++)
            {
                uint Len = Be32(Data, DataStart + Pos + 4);
                if (Op == 2)
                    Payload = DataStart + Pos + 12;
                Pos += 12 + (int)Len;
            }
            Assert.True(Payload > 0);
            Data[Payload] = 0x99;
            Data[Payload + 1] = 0x99;

            var R = new XfsReader(Data);
            Assert.True(R.LogPresent);
            Assert.True(R.LogDirty);
            Assert.False(R.LogReplayed);
            Assert.NotNull(R.LogError);
            Assert.False(R.IsComplete);

            // Committed tree is still visible: base entries are unchanged.
            var Names = R.ReadDir("/").Select(E => E.ShortName).ToArray();
            Assert.Contains("delete.txt", Names);
            Assert.Contains("rename.txt", Names);
            Assert.Contains("dirA", Names);
            Assert.DoesNotContain("new.txt", Names);
            Assert.DoesNotContain("newdir", Names);
            Assert.DoesNotContain("dirB", Names);
            Assert.DoesNotContain("renamed.txt", Names);
            Assert.Null(R.ReadLink("/sym"));
        }
    }
}

