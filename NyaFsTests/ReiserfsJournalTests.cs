using NyaFs.Filesystem.Reiserfs;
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
    /// ReiserFS 3.6 internal journal replay. The clean 64 MiB base is a NyaFs
    /// writer image with 6000-byte /hello.bin (first block 8211) and
    /// /other.bin (first block 8212), plus the standard 8192-block journal at
    /// blocks 18..8209 and its header at 8210. The dirty fixture starts with
    /// last_flush=9/first_unflushed=0/mount=10, has two committed transactions
    /// replacing both first blocks and an uncommitted tail (ignored).
    /// </summary>
    public class ReiserfsJournalTests
    {
        private const int FileSize = 6000;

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

        private static byte[] Expected(int Mul, int Add, string Prefix)
        {
            var Result = new byte[FileSize];
            for (int I = 0; I < FileSize; I++)
                Result[I] = (byte)((I * Mul + Add) & 0xFF);
            var P = Encoding.ASCII.GetBytes(Prefix);
            Array.Copy(P, 0, Result, 0, P.Length);
            return Result;
        }

        [Fact]
        public void DirtyFixture_JournalIsReplayed()
        {
            var Data = ReadFixture("reiserfs/reiserfs-journal-dirty.img.gz");
            var Copy = (byte[])Data.Clone();
            var Reader = new ReiserfsReader(Data);

            Assert.True(Reader.JournalPresent);
            Assert.True(Reader.JournalDirty);
            Assert.True(Reader.JournalReplayed);
            Assert.Equal(2, Reader.JournalReplayedBlocks);
            Assert.Null(Reader.JournalError);
            Assert.True(Reader.IsComplete);

            Assert.Equal(Expected(7, 3, "REISERFS REPLAYED!"), Reader.Read("/hello.bin"));
            Assert.Equal(Expected(11, 5, "OTHER REISER3 LOG!!"), Reader.Read("/other.bin"));
            Assert.Equal(Copy, Data);
        }

        [Fact]
        public void CleanFixture_HasNoJournalReplay()
        {
            var Base = new ReiserfsReader(ReadFixture("reiserfs/reiserfs-journal-base.img.gz"));
            Assert.True(Base.JournalPresent);
            Assert.False(Base.JournalDirty);
            Assert.False(Base.JournalReplayed);
            Assert.Equal(0, Base.JournalReplayedBlocks);
            Assert.Null(Base.JournalError);
            Assert.True(Base.IsComplete);
            Assert.Equal(Expected(7, 3, "hello reiser3 base"), Base.Read("/hello.bin"));
            Assert.Equal(Expected(11, 5, "second reiser3 file"), Base.Read("/other.bin"));

            var Populated = new ReiserfsReader(ReadFixture("reiserfs/reiserfs-populated.img.gz"));
            Assert.True(Populated.JournalPresent);
            Assert.False(Populated.JournalDirty);
            Assert.False(Populated.JournalReplayed);
            Assert.Null(Populated.JournalError);
            Assert.True(Populated.IsComplete);
        }

        [Fact]
        public void DirtyFixture_ImportsReplayedTreeThroughPlugin()
        {
            var Data = ReadFixture("reiserfs/reiserfs-journal-dirty.img.gz");
            var Plugin = FilesystemDetector.DetectFilesystemPlugin(Data);
            var Fs = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Data).ReadToFs(Fs);
            Assert.True(Fs.ReadComplete);

            var Hello = (FFile)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "hello.bin");
            Assert.Equal(Expected(7, 3, "REISERFS REPLAYED!"), Hello.Content);
            var Other = (FFile)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "other.bin");
            Assert.Equal(Expected(11, 5, "OTHER REISER3 LOG!!"), Other.Content);
        }

        [Fact]
        public void CorruptJournal_FallsBackToCommittedTreeAndMarksIncomplete()
        {
            var Data = ReadFixture("reiserfs/reiserfs-journal-dirty.img.gz");
            const int Sb = 64 * 1024;
            uint JournalFirst = BitConverter.ToUInt32(Data, Sb + 12);
            int Desc = (int)(JournalFirst * 4096);
            // Point tx1 at a block outside the filesystem -> fatal replay error.
            BitConverter.GetBytes(999999u).CopyTo(Data, Desc + 12);

            var Reader = new ReiserfsReader(Data);
            Assert.True(Reader.JournalPresent);
            Assert.False(Reader.JournalReplayed);
            Assert.Equal(0, Reader.JournalReplayedBlocks);
            Assert.NotNull(Reader.JournalError);
            Assert.False(Reader.IsComplete);
            Assert.Equal(Expected(7, 3, "hello reiser3 base"), Reader.Read("/hello.bin"));
            Assert.Equal(Expected(11, 5, "second reiser3 file"), Reader.Read("/other.bin"));
        }
    }
}
