using NyaFs.Filesystem.Ntfs;
using NyaFs.Filesystem.Universal;
using NyaFs.ImageFormat.Elements.Fs;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    /// <summary>
    /// NTFS $LogFile replay. ntfs-log-base.img.gz is a 16 MiB volume written by
    /// NtfsWriter; ntfs-log-dirty.img.gz adds a spec-shaped version 1.1 log
    /// (restart pages + RCRD page) with two committed transactions (resident
    /// value update of hello.txt, raw cluster update of big.bin) and one
    /// uncommitted transaction. Verified with ntfsrecover, which replays the
    /// same fixture to "WORLD NTFS" and leaves the uncommitted file untouched.
    /// </summary>
    public class NtfsLogTests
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
        public void DirtyFixture_LogIsReplayed()
        {
            var Data = ReadFixture("ntfs/ntfs-log-dirty.img.gz");
            var Copy = (byte[])Data.Clone();
            var R = new NtfsReader(Data);

            Assert.True(R.LogPresent);
            Assert.True(R.LogDirty);
            Assert.True(R.LogReplayed);
            Assert.Equal(2, R.LogReplayedActions);
            Assert.Null(R.LogError);
            Assert.True(R.IsComplete);

            Assert.Equal("WORLD NTFS", Encoding.UTF8.GetString(R.Read("/hello.txt")));
            Assert.Equal("nested note", Encoding.UTF8.GetString(R.Read("/dir/sub/note.txt")));

            var Base = ReadFixture("ntfs/ntfs-log-base.img.gz");
            var BaseReader = new NtfsReader(Base);
            Assert.Equal("hello ntfs", Encoding.UTF8.GetString(BaseReader.Read("/hello.txt")));
            var BaseBig = BaseReader.Read("/big.bin");
            var ExpectedBig = (byte[])BaseBig.Clone();
            Encoding.ASCII.GetBytes("WORLD").CopyTo(ExpectedBig, 0);
            Assert.Equal(ExpectedBig, R.Read("/big.bin"));

            // Replay works on a copy and never mutates the caller's image.
            Assert.Equal(Copy, Data);
        }

        [Fact]
        public void CleanFixtures_HaveNoDirtyLog()
        {
            foreach (var Data in new[]
            {
                ReadFixture("ntfs/ntfs-log-base.img.gz"),
                ReadFixture("ntfs_sample.img.gz")
            })
            {
                var R = new NtfsReader(Data);
                Assert.False(R.LogDirty);
                Assert.False(R.LogReplayed);
                Assert.Equal(0, R.LogReplayedActions);
                Assert.Null(R.LogError);
                Assert.True(R.IsComplete);
                Assert.NotEmpty(R.ReadDir("/"));
            }

            var Base = new NtfsReader(ReadFixture("ntfs/ntfs-log-base.img.gz"));
            Assert.Equal("hello ntfs", Encoding.UTF8.GetString(Base.Read("/hello.txt")));
        }

        [Fact]
        public void DirtyFixture_ImportsReplayedTreeThroughPlugin()
        {
            var Plugin = new NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins.NtfsFilesystemPlugin();
            var Fs = new LinuxFilesystem();
            Plugin.GetFilesystemReader(ReadFixture("ntfs/ntfs-log-dirty.img.gz")).ReadToFs(Fs);
            Assert.True(Fs.ReadComplete);

            var Fixed = (NyaFs.Filesystem.Universal.Items.File)Fs.Fs.Root.Items
                .Single(I => I.ShortFilename == "hello.txt");
            Assert.Equal("WORLD NTFS", Encoding.UTF8.GetString(Fixed.Content));
            var Big = (NyaFs.Filesystem.Universal.Items.File)Fs.Fs.Root.Items
                .Single(I => I.ShortFilename == "big.bin");
            Assert.Equal("WORLD", Encoding.ASCII.GetString(((byte[])Big.Content).Take(5).ToArray()));
        }

        [Fact]
        public void CorruptLog_FallsBackToCommittedTreeAndMarksIncomplete()
        {
            var Data = ReadFixture("ntfs/ntfs-log-dirty.img.gz");
            int LogStart = -1;
            for (int I = 0; I + 4 <= Data.Length; I += 512)
            {
                if ((Data[I] == (byte)'R') && (Data[I + 1] == (byte)'S') &&
                    (Data[I + 2] == (byte)'T') && (Data[I + 3] == (byte)'R'))
                {
                    LogStart = I;
                    break;
                }
            }
            Assert.True(LogStart >= 0);
            // Record page at log block 4, first record at +0x40; corrupt its
            // client_data_length to an invalid value.
            int RecOff = LogStart + 4 * 4096 + 0x40 + 24;
            Data[RecOff] = 0x00;
            Data[RecOff + 1] = 0x00;
            Data[RecOff + 2] = 0x02;
            Data[RecOff + 3] = 0x00;

            var R = new NtfsReader(Data);
            Assert.True(R.LogPresent);
            Assert.True(R.LogDirty);
            Assert.False(R.LogReplayed);
            Assert.Equal(0, R.LogReplayedActions);
            Assert.NotNull(R.LogError);
            Assert.False(R.IsComplete);

            // Committed on-disk tree is visible: hello.txt has the old content.
            Assert.Equal("hello ntfs", Encoding.UTF8.GetString(R.Read("/hello.txt")));
            Assert.Equal("nested note", Encoding.UTF8.GetString(R.Read("/dir/sub/note.txt")));
        }
    }
}
