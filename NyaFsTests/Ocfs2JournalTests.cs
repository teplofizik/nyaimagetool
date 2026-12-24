using NyaFs.Filesystem.Ocfs2;
using NyaFs.ImageFormat.Elements.Fs;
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
    /// OCFS2 slot JBD2 journal replay. The clean base is a 12 MiB NyaFs OCFS2
    /// writer image with /hello.txt ("hello ocfs2 base", block 1307),
    /// /other.txt ("second ocfs2 file", block 1308) and the 4 MiB JBD2
    /// journal:0000 file starting at block 281. The dirty fixture contains a
    /// committed legacy JBD2 transaction replacing the /hello.txt data block
    /// and an uncommitted tail targeting /other.txt.
    /// </summary>
    public class Ocfs2JournalTests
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
            var Data = ReadFixture("ocfs2/ocfs2-journal-dirty.img.gz");
            var Copy = (byte[])Data.Clone();
            var Reader = new Ocfs2Reader(Data);

            Assert.True(Reader.JournalPresent);
            Assert.True(Reader.JournalDirty);
            Assert.True(Reader.JournalReplayed);
            Assert.Equal(1, Reader.JournalReplayedBlocks);
            Assert.Null(Reader.JournalError);
            Assert.True(Reader.IsComplete);

            Assert.Equal("OCFS2 REPLAYED!!", Encoding.UTF8.GetString(Reader.Read("/hello.txt")));
            Assert.Equal("second ocfs2 file", Encoding.UTF8.GetString(Reader.Read("/other.txt")));
            Assert.Equal(Copy, Data);
        }

        [Fact]
        public void CleanFixture_HasCleanJournal()
        {
            var Base = new Ocfs2Reader(ReadFixture("ocfs2/ocfs2-journal-base.img.gz"));
            Assert.True(Base.JournalPresent);
            Assert.False(Base.JournalDirty);
            Assert.False(Base.JournalReplayed);
            Assert.Equal(0, Base.JournalReplayedBlocks);
            Assert.Null(Base.JournalError);
            Assert.True(Base.IsComplete);
            Assert.Equal("hello ocfs2 base", Encoding.UTF8.GetString(Base.Read("/hello.txt")));
            Assert.Equal("second ocfs2 file", Encoding.UTF8.GetString(Base.Read("/other.txt")));

            // Existing real mkfs fixture also has a clean OCFS2 journal.
            var Existing = new Ocfs2Reader(ReadFixture("ocfs2/ocfs2-compat.img.gz"));
            Assert.True(Existing.JournalPresent);
            Assert.False(Existing.JournalDirty);
            Assert.False(Existing.JournalReplayed);
            Assert.Null(Existing.JournalError);
            Assert.True(Existing.IsComplete);
        }

        [Fact]
        public void DirtyFixture_ImportsReplayedTreeThroughPlugin()
        {
            var Data = ReadFixture("ocfs2/ocfs2-journal-dirty.img.gz");
            var Plugin = FilesystemDetector.DetectFilesystemPlugin(Data);
            var Fs = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Data).ReadToFs(Fs);
            Assert.True(Fs.ReadComplete);

            var Hello = (FFile)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "hello.txt");
            Assert.Equal("OCFS2 REPLAYED!!", Encoding.UTF8.GetString(Hello.Content));
            var Other = (FFile)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "other.txt");
            Assert.Equal("second ocfs2 file", Encoding.UTF8.GetString(Other.Content));
        }

        [Fact]
        public void CorruptJournal_FallsBackToCommittedTreeAndMarksIncomplete()
        {
            var Data = ReadFixture("ocfs2/ocfs2-journal-dirty.img.gz");
            // Corrupt the first JBD2 superblock magic (block 281 in the fixture).
            int Magic = -1;
            var Pattern = new byte[] { 0xC0, 0x3B, 0x39, 0x98 };
            for (int I = 0; I + Pattern.Length <= Data.Length; I++)
            {
                if ((Data[I] == Pattern[0]) && (Data[I + 1] == Pattern[1]) &&
                    (Data[I + 2] == Pattern[2]) && (Data[I + 3] == Pattern[3]))
                {
                    Magic = I;
                    break;
                }
            }
            Assert.True(Magic >= 0);
            Data[Magic] ^= 0xFF;

            var Reader = new Ocfs2Reader(Data);
            Assert.True(Reader.JournalPresent);
            Assert.False(Reader.JournalReplayed);
            Assert.Equal(0, Reader.JournalReplayedBlocks);
            Assert.NotNull(Reader.JournalError);
            Assert.False(Reader.IsComplete);

            Assert.Equal("hello ocfs2 base", Encoding.UTF8.GetString(Reader.Read("/hello.txt")));
            Assert.Equal("second ocfs2 file", Encoding.UTF8.GetString(Reader.Read("/other.txt")));
        }
    }
}
