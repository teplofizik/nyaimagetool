using NyaFs.Filesystem.Jfs;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;
using FFile = NyaFs.Filesystem.Universal.Items.File;

namespace NyaFsTests
{
    /// <summary>
    /// JFS inline journal replay. The clean base is a 16 MiB NyaFs JFS writer
    /// volume (/hello.txt in data block 34 and inode page block 30 slot 5,
    /// /other.txt in data block 35). The dirty fixture adds inline-log
    /// transactions (two committed data updates, a NoRedoPage filter that
    /// cancels an older update, a LOG_INODE metadata update, and an
    /// uncommitted record) and marks the aggregate dirty.
    /// </summary>
    public class JfsJournalTests
    {
        private static byte[] ReadFixture(string Name)
        {
            var Data = TryReadFixture(Name);
            Assert.True(Data != null, "missing fixture " + Name);
            return Data;
        }

        private static byte[] TryReadFixture(string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", Name);
            if (!File.Exists(Path))
                return null;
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
            var Data = ReadFixture("jfs/jfs-journal-dirty.img.gz");
            var Copy = (byte[])Data.Clone();
            var Reader = new JfsReader(Data);

            Assert.True(Reader.JournalPresent);
            Assert.True(Reader.JournalDirty);
            Assert.True(Reader.JournalReplayed);
            Assert.Equal(3, Reader.JournalReplayedBlocks);
            Assert.Null(Reader.JournalError);
            Assert.True(Reader.IsComplete);

            Assert.Equal("JFS REPLAYED!!", Encoding.UTF8.GetString(Reader.Read("/hello.txt")));
            Assert.Equal("OTHER REPLAYED!", Encoding.UTF8.GetString(Reader.Read("/other.txt")));

            var Entries = Reader.ReadDir("/");
            var Hello = Entries.First(E => E.Path == "hello.txt");
            Assert.Equal(1234u, Hello.User);
            Assert.Equal(5678u, Hello.Group);
            Assert.Equal(0x1A0u, Hello.Mode);
            var Other = Entries.First(E => E.Path == "other.txt");
            Assert.Equal(0u, Other.User);
            Assert.Equal(0u, Other.Group);
            Assert.Equal(0x1A4u, Other.Mode);

            // Replay works on an image copy; the caller's array stays untouched.
            Assert.Equal(Copy, Data);
        }

        [Fact]
        public void CleanFixture_HasJournalButNoReplay()
        {
            var Base = new JfsReader(ReadFixture("jfs/jfs-journal-base.img.gz"));
            Assert.True(Base.JournalPresent);
            Assert.False(Base.JournalDirty);
            Assert.False(Base.JournalReplayed);
            Assert.Equal(0, Base.JournalReplayedBlocks);
            Assert.Null(Base.JournalError);
            Assert.True(Base.IsComplete);
            Assert.Equal("hello jfs base", Encoding.UTF8.GetString(Base.Read("/hello.txt")));
            Assert.Equal("second jfs file", Encoding.UTF8.GetString(Base.Read("/other.txt")));

            var PopulatedData = TryReadFixture("jfs/jfs_populated.img.gz");
            if (PopulatedData != null)
            {
                var Populated = new JfsReader(PopulatedData);
                Assert.True(Populated.JournalPresent);
                Assert.False(Populated.JournalDirty);
                Assert.False(Populated.JournalReplayed);
                Assert.Null(Populated.JournalError);
                Assert.True(Populated.IsComplete);
                Assert.Equal("Hello, JFS!\n", Encoding.UTF8.GetString(Populated.Read("/hello.txt")));
            }
        }

        [Fact]
        public void DirtyFixture_ImportsReplayedTreeThroughPlugin()
        {
            var Plugin = new JfsFilesystemPlugin();
            var Fs = new LinuxFilesystem();
            Plugin.GetFilesystemReader(ReadFixture("jfs/jfs-journal-dirty.img.gz")).ReadToFs(Fs);
            Assert.True(Fs.ReadComplete);

            var Hello = (FFile)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "hello.txt");
            Assert.Equal("JFS REPLAYED!!", Encoding.UTF8.GetString(Hello.Content));
            Assert.Equal(1234u, Hello.User);
            Assert.Equal(5678u, Hello.Group);
            Assert.Equal(0x1A0u, Hello.Mode);
            var Other = (FFile)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "other.txt");
            Assert.Equal("OTHER REPLAYED!", Encoding.UTF8.GetString(Other.Content));
        }

        [Fact]
        public void CorruptJournal_FallsBackToCommittedTreeAndMarksIncomplete()
        {
            var Data = ReadFixture("jfs/jfs-journal-dirty.img.gz");
            uint Launch = BitConverter.ToUInt32(Data, 0x8000 + 0x48);
            ulong LogAddr = ((ulong)(Launch >> 24) << 32) | BitConverter.ToUInt32(Data, 0x8000 + 0x4C);
            int LogOffset = (int)(LogAddr * 4096);
            // Break the log page 2 trailer eor so the journal cannot be scanned.
            int TrailerEor = LogOffset + 2 * 4096 + 4096 - 2;
            Data[TrailerEor] = 0;
            Data[TrailerEor + 1] = 0;

            var Reader = new JfsReader(Data);
            Assert.True(Reader.JournalPresent);
            Assert.True(Reader.JournalDirty);
            Assert.False(Reader.JournalReplayed);
            Assert.Equal(0, Reader.JournalReplayedBlocks);
            Assert.NotNull(Reader.JournalError);
            Assert.False(Reader.IsComplete);

            // Committed (un-replayed) image is still readable.
            Assert.Equal("hello jfs base", Encoding.UTF8.GetString(Reader.Read("/hello.txt")));
            Assert.Equal("second jfs file", Encoding.UTF8.GetString(Reader.Read("/other.txt")));
            var Hello = Reader.ReadDir("/").First(E => E.Path == "hello.txt");
            Assert.Equal(0u, Hello.User);
            Assert.Equal(0u, Hello.Group);
        }
    }
}
