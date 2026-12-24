using NyaFs.Filesystem.Universal;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFsBfs;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    /// <summary>
    /// BFS journal replay. The dirty fixture is the real 8 MiB
    /// bfs_tools_sample image with a spec-shaped journal transaction added by
    /// tools/make_bfs_dirty_fixture.py; Haiku's bfs_shell replays the same
    /// fixture and reports a clean checkfs with the updated file contents.
    /// </summary>
    public class BfsJournalTests
    {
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

        [Fact]
        public void DirtyFixture_ReplaysJournal()
        {
            var Data = ReadFixture("bfs/bfs-log-dirty.img.gz");
            var R = new BfsReader(Data);

            Assert.True(R.JournalPresent);
            Assert.True(R.JournalDirty);
            Assert.True(R.JournalReplayed);
            Assert.Equal(3, R.JournalReplayedBlocks);
            Assert.Null(R.JournalError);
            Assert.True(R.IsComplete);

            Assert.Equal("journal replay works\n", Encoding.UTF8.GetString(R.Read("/hello.txt")));
            Assert.Equal(21u, R.ReadDir("/").Single(E => E.ShortName == "hello.txt").Size);
            Assert.Equal("SECOND DATA\n", Encoding.UTF8.GetString(R.Read("/dir/nested.txt")));

            // Unmodified files and structures still read normally.
            Assert.Equal(9000, R.Read("/big.bin").Length);
            Assert.Equal("../hello.txt", R.ReadLink("/link"));

            // The source image is not modified by replay.
            Assert.True(Data.AsSpan(656 * 2048, 18).SequenceEqual(Encoding.ASCII.GetBytes("hello bfs fixture\n")));
        }

        [Fact]
        public void CleanFixture_HasNoDirtyJournal()
        {
            var R = new BfsReader(ReadFixture("bfs/bfs_tools_sample.img.gz"));
            Assert.True(R.JournalPresent);
            Assert.False(R.JournalDirty);
            Assert.False(R.JournalReplayed);
            Assert.Equal(0, R.JournalReplayedBlocks);
            Assert.Null(R.JournalError);
            Assert.True(R.IsComplete);
            Assert.Equal("hello bfs fixture\n", Encoding.UTF8.GetString(R.Read("/hello.txt")));
            Assert.Equal("nested data\n", Encoding.UTF8.GetString(R.Read("/dir/nested.txt")));
        }

        [Fact]
        public void DirtyFixture_ImportsReplayedTreeThroughPlugin()
        {
            var Plugin = new BfsFilesystemPlugin();
            var Fs = new LinuxFilesystem();
            Plugin.GetFilesystemReader(ReadFixture("bfs/bfs-log-dirty.img.gz")).ReadToFs(Fs);
            Assert.True(Fs.ReadComplete);

            var Root = Fs.Fs.Root;
            var Hello = (NyaFs.Filesystem.Universal.Items.File)Root.Items.Single(I => I.ShortFilename == "hello.txt");
            Assert.Equal("journal replay works\n", Encoding.UTF8.GetString(Hello.Content));
            var Dir = (NyaFs.Filesystem.Universal.Items.Dir)Root.Items.Single(I => I.ShortFilename == "dir");
            var Nested = (NyaFs.Filesystem.Universal.Items.File)Dir.Items.Single(I => I.ShortFilename == "nested.txt");
            Assert.Equal("SECOND DATA\n", Encoding.UTF8.GetString(Nested.Content));
        }

        [Fact]
        public void CorruptJournal_FallsBackToCommittedTreeAndMarksIncomplete()
        {
            var Data = ReadFixture("bfs/bfs-log-dirty.img.gz");
            int Sb = 512;
            uint BlockSize = (uint)(Data[Sb + 0x28] | (Data[Sb + 0x29] << 8) |
                                    (Data[Sb + 0x2A] << 16) | (Data[Sb + 0x2B] << 24));
            long LogStart = BitConverter.ToInt64(Data, Sb + 0x60);
            int LogAg = BitConverter.ToInt32(Data, Sb + 0x58);
            int LogBlock = BitConverter.ToUInt16(Data, Sb + 0x5C);
            int LogSize = BitConverter.ToUInt16(Data, Sb + 0x5E);
            int AgShift = BitConverter.ToInt32(Data, Sb + 0x4C);
            long LogBase = ((long)LogAg << AgShift) | LogBlock;
            int RingPos = (int)(LogStart % LogSize);

            // Corrupt max_runs of the first run_array block.
            long ArrOffset = (LogBase + RingPos) * BlockSize;
            Data[ArrOffset + 4] = 0x34;
            Data[ArrOffset + 5] = 0x12;

            var R = new BfsReader(Data);
            Assert.True(R.JournalPresent);
            Assert.True(R.JournalDirty);
            Assert.False(R.JournalReplayed);
            Assert.Equal(0, R.JournalReplayedBlocks);
            Assert.NotNull(R.JournalError);
            Assert.False(R.IsComplete);

            Assert.Equal("hello bfs fixture\n", Encoding.UTF8.GetString(R.Read("/hello.txt")));
            Assert.Equal("nested data\n", Encoding.UTF8.GetString(R.Read("/dir/nested.txt")));
        }
    }
}
