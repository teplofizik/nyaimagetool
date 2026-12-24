using NyaFs.Filesystem.Hfs;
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
    /// HFS+ journal replay. The clean base is a 32 MiB NyaFs HfsPlus writer
    /// image (/hello.txt in allocation block 6, /other.txt in block 7). The
    /// dirty fixture adds an in-FS journal (JIB at block 4096, 512 KiB journal
    /// at blocks 4097..4224) with two wrapped big-endian transactions (JNLx):
    /// tx1 updates block 6 to "HFS+ JOURNAL!" and tx2 updates block 7 to
    /// "OTHER FILE!", with block-list and block checksums.
    /// </summary>
    public class HfsPlusJournalTests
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
        public void DirtyFixture_JournalIsReplayed()
        {
            var Data = ReadFixture("hfsplus/hfsplus-journal-dirty.img.gz");
            var Copy = (byte[])Data.Clone();
            var R = new HfsPlusReader(Data);

            Assert.True(R.JournalPresent);
            Assert.True(R.JournalDirty);
            Assert.True(R.JournalReplayed);
            Assert.Equal(2, R.JournalReplayedBlocks);
            Assert.Null(R.JournalError);
            Assert.True(R.IsComplete);

            Assert.Equal("HFS+ JOURNAL!", Encoding.ASCII.GetString(R.Read("/hello.txt")));
            Assert.Equal("OTHER FILE!", Encoding.ASCII.GetString(R.Read("/other.txt")));

            // Replay uses an image copy and leaves the caller's array untouched.
            Assert.Equal(Copy, Data);
        }

        [Fact]
        public void CleanFixture_HasNoJournal()
        {
            var Data = ReadFixture("hfsplus/hfsplus-journal-base.img.gz");
            var R = new HfsPlusReader(Data);
            Assert.False(R.JournalPresent);
            Assert.False(R.JournalDirty);
            Assert.False(R.JournalReplayed);
            Assert.Equal(0, R.JournalReplayedBlocks);
            Assert.Null(R.JournalError);
            Assert.True(R.IsComplete);
            Assert.Equal("hello hfsplus", Encoding.ASCII.GetString(R.Read("/hello.txt")));
            Assert.Equal("second file", Encoding.ASCII.GetString(R.Read("/other.txt")));

            // Existing clean mkfs fixture stays readable as well.
            var Mkfs = new HfsPlusReader(ReadFixture("hfsplus/small.img.gz"));
            Assert.False(Mkfs.JournalDirty);
            Assert.Null(Mkfs.JournalError);
            Assert.True(Mkfs.IsComplete);
        }

        [Fact]
        public void DirtyFixture_ImportsReplayedTreeThroughPlugin()
        {
            var Plugin = new NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins.HfsPlusFilesystemPlugin();
            var Fs = new LinuxFilesystem();
            Plugin.GetFilesystemReader(ReadFixture("hfsplus/hfsplus-journal-dirty.img.gz")).ReadToFs(Fs);
            Assert.True(Fs.ReadComplete);

            var Hello = (NyaFs.Filesystem.Universal.Items.File)Fs.Fs.Root.Items
                .Single(I => I.ShortFilename == "hello.txt");
            Assert.Equal("HFS+ JOURNAL!", Encoding.ASCII.GetString(Hello.Content));
            var Other = (NyaFs.Filesystem.Universal.Items.File)Fs.Fs.Root.Items
                .Single(I => I.ShortFilename == "other.txt");
            Assert.Equal("OTHER FILE!", Encoding.ASCII.GetString(Other.Content));
        }

        [Fact]
        public void CorruptJournal_FallsBackToCommittedTreeAndMarksIncomplete()
        {
            var Data = ReadFixture("hfsplus/hfsplus-journal-dirty.img.gz");
            int JournalOff = -1;
            for (int I = 0; I + 4 <= Data.Length; I++)
            {
                if ((Data[I] == 0x4A) && (Data[I + 1] == 0x4E) &&
                    (Data[I + 2] == 0x4C) && (Data[I + 3] == 0x78))
                {
                    JournalOff = I;
                    break;
                }
            }
            Assert.True(JournalOff >= 0);
            long Start = 0;
            for (int I = 0; I < 8; I++)
                Start = (Start << 8) | Data[JournalOff + 8 + I];
            // Corrupt the first transaction's block_list_header checksum.
            int ChecksumOff = JournalOff + (int)Start + 8;
            Data[ChecksumOff] ^= 0x5A;

            var R = new HfsPlusReader(Data);
            Assert.True(R.JournalPresent);
            Assert.True(R.JournalDirty);
            Assert.False(R.JournalReplayed);
            Assert.Equal(0, R.JournalReplayedBlocks);
            Assert.NotNull(R.JournalError);
            Assert.False(R.IsComplete);

            Assert.Equal("hello hfsplus", Encoding.ASCII.GetString(R.Read("/hello.txt")));
            Assert.Equal("second file", Encoding.ASCII.GetString(R.Read("/other.txt")));
        }
    }
}
