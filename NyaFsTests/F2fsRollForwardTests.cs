using NyaFs.Filesystem.F2fs;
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
    /// F2FS roll-forward recovery. The clean 64 MiB base is a NyaFs F2FS writer
    /// volume (/hello.txt "hello f2fs base" nid 4 block 5633, /other.txt
    /// "second f2fs file" nid 5 block 5634). The dirty fixture clears
    /// CP_UMOUNT_FLAG (with CRC recovery), writes fsync-marked node blocks in
    /// the warm-node current segment and new data blocks in the warm-data
    /// segment: nid 4 gets a new data block (F2FS REPLAYED!!) and dentry marked
    /// inode nid 6 adds /new.txt (F2FS NEW FILE!!).
    /// </summary>
    public class F2fsRollForwardTests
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
        public void DirtyFixture_RollForwardIsReplayed()
        {
            var Data = ReadFixture("f2fs/f2fs-rollforward-dirty.img.gz");
            var Copy = (byte[])Data.Clone();
            var Reader = new F2fsFsReader(Data);

            Assert.True(Reader.RollForwardPresent);
            Assert.True(Reader.RollForwardDirty);
            Assert.True(Reader.RollForwardReplayed);
            Assert.Equal(2, Reader.RollForwardReplayedNodes);
            Assert.Null(Reader.RollForwardError);
            Assert.True(Reader.IsComplete);

            Assert.Equal("F2FS REPLAYED!!", Encoding.UTF8.GetString(Reader.Read("/hello.txt")));
            Assert.Equal("second f2fs file", Encoding.UTF8.GetString(Reader.Read("/other.txt")));
            Assert.Equal("F2FS NEW FILE!!", Encoding.UTF8.GetString(Reader.Read("/new.txt")));

            var Entries = Reader.ReadDir("/");
            Assert.NotNull(Entries);
            Assert.Contains(Entries, E => E.Path.TrimStart('/') == "new.txt");

            // Replay maps nodes in memory; the caller's array is untouched.
            Assert.Equal(Copy, Data);
        }

        [Fact]
        public void CleanFixture_HasNoRollForwardReplay()
        {
            var Reader = new F2fsFsReader(ReadFixture("f2fs/f2fs-base.img.gz"));
            Assert.True(Reader.RollForwardPresent);
            Assert.False(Reader.RollForwardDirty);
            Assert.False(Reader.RollForwardReplayed);
            Assert.Equal(0, Reader.RollForwardReplayedNodes);
            Assert.Null(Reader.RollForwardError);
            Assert.True(Reader.IsComplete);

            Assert.Equal("hello f2fs base", Encoding.UTF8.GetString(Reader.Read("/hello.txt")));
            Assert.Equal("second f2fs file", Encoding.UTF8.GetString(Reader.Read("/other.txt")));
            Assert.Null(Reader.Read("/new.txt"));
        }

        [Fact]
        public void DirtyFixture_ImportsRecoveredTreeThroughPlugin()
        {
            var Data = ReadFixture("f2fs/f2fs-rollforward-dirty.img.gz");
            var Plugin = FilesystemDetector.DetectFilesystemPlugin(Data);
            var Fs = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Data).ReadToFs(Fs);
            Assert.True(Fs.ReadComplete);

            var Hello = (FFile)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "hello.txt");
            Assert.Equal("F2FS REPLAYED!!", Encoding.UTF8.GetString(Hello.Content));
            var NewFile = (FFile)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "new.txt");
            Assert.Equal("F2FS NEW FILE!!", Encoding.UTF8.GetString(NewFile.Content));
            var Other = (FFile)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "other.txt");
            Assert.Equal("second f2fs file", Encoding.UTF8.GetString(Other.Content));
        }

        [Fact]
        public void CorruptChain_FallsBackToCommittedTreeAndMarksIncomplete()
        {
            var Data = ReadFixture("f2fs/f2fs-rollforward-dirty.img.gz");
            uint CpBlock = BitConverter.ToUInt32(Data, 1024 + 0x4C);
            int CpOff = (int)(CpBlock * 4096);
            uint Bps = BitConverter.ToUInt32(Data, 1024 + 0x14);
            uint MainBlock = BitConverter.ToUInt32(Data, 1024 + 0x5C);
            uint WarmSeg = BitConverter.ToUInt32(Data, CpOff + 0x28);
            ushort WarmOff = BitConverter.ToUInt16(Data, CpOff + 0x46);
            uint FirstNode = MainBlock + WarmSeg * (1u << (int)Bps) + WarmOff;
            int NextField = (int)(FirstNode * 4096 + 0xFE8 + 20);
            // Point the first fsync node at itself -> chain loop error.
            BitConverter.GetBytes(FirstNode).CopyTo(Data, NextField);

            var Reader = new F2fsFsReader(Data);
            Assert.True(Reader.RollForwardPresent);
            Assert.True(Reader.RollForwardDirty);
            Assert.False(Reader.RollForwardReplayed);
            Assert.Equal(0, Reader.RollForwardReplayedNodes);
            Assert.NotNull(Reader.RollForwardError);
            Assert.False(Reader.IsComplete);

            Assert.Equal("hello f2fs base", Encoding.UTF8.GetString(Reader.Read("/hello.txt")));
            Assert.Equal("second f2fs file", Encoding.UTF8.GetString(Reader.Read("/other.txt")));
            Assert.Null(Reader.Read("/new.txt"));
        }
    }
}
