using NyaFs.Filesystem.Gfs2;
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
    /// GFS2 journal replay. The clean 32 MiB base is a NyaFs writer image with
    /// /hello.bin (6000 bytes, blocks 2342/2343, dinode 2340) and /other.bin
    /// (6000 bytes, blocks 2344/2345, dinode 2341), plus the 8 MiB journal0
    /// (dinode 18). The dirty fixture has an active log [tail=0, head=9):
    /// metadata replay of the hello dinode (uid 1234, gid 5678, mode 0640),
    /// a metadata update of the other dinode revoked by a later revoke
    /// descriptor, a JDATA replay of hello block 2342 with GFS2 magic escaping,
    /// and a JDATA replay of other block 2344.
    /// </summary>
    public class Gfs2JournalTests
    {
        private const int FileSize = 6000;

        private static byte[] ReadFixture(string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "gfs2", Name);
            Assert.True(File.Exists(Path), "missing fixture " + Path);
            using (var Stream = File.OpenRead(Path))
            using (var Gzip = new GZipStream(Stream, CompressionMode.Decompress))
            using (var Output = new MemoryStream())
            {
                Gzip.CopyTo(Output);
                return Output.ToArray();
            }
        }

        private static byte[] Expected(int Mul, int Add, byte[] Prefix)
        {
            var Result = new byte[FileSize];
            for (int I = 0; I < FileSize; I++)
                Result[I] = (byte)((I * Mul + Add) & 0xFF);
            Array.Copy(Prefix, 0, Result, 0, Prefix.Length);
            return Result;
        }

        private static byte[] MagicPrefix(string Text)
        {
            var Result = new byte[4 + Text.Length];
            Result[0] = 0x01;
            Result[1] = 0x16;
            Result[2] = 0x19;
            Result[3] = 0x70;
            Encoding.ASCII.GetBytes(Text).CopyTo(Result, 4);
            return Result;
        }

        private static byte[] HelloBase => Expected(7, 3, Encoding.ASCII.GetBytes("HELLO GFS2 BASE!"));
        private static byte[] HelloReplayed => Expected(7, 3, MagicPrefix("GFS2REPLAY!!"));
        private static byte[] OtherBase => Expected(11, 5, Encoding.ASCII.GetBytes("OTHER GFS2 FILE!"));
        private static byte[] OtherReplayed => Expected(11, 5, Encoding.ASCII.GetBytes("OTHER REPLAYED!!"));

        [Fact]
        public void DirtyFixture_JournalIsReplayed()
        {
            var Data = ReadFixture("gfs2-journal-dirty.img.gz");
            var Copy = (byte[])Data.Clone();
            var Reader = new Gfs2Reader(Data);

            Assert.True(Reader.JournalPresent);
            Assert.True(Reader.JournalDirty);
            Assert.True(Reader.JournalReplayed);
            Assert.Equal(3, Reader.JournalReplayedBlocks);
            Assert.Null(Reader.JournalError);
            Assert.True(Reader.IsComplete);

            Assert.Equal(HelloReplayed, Reader.Read("/hello.bin"));
            Assert.Equal(OtherReplayed, Reader.Read("/other.bin"));

            var Entries = Reader.ReadDir("/");
            var Hello = Entries.Single(E => E.Path == "/hello.bin");
            Assert.Equal(1234u, Hello.User);
            Assert.Equal(5678u, Hello.Group);
            Assert.Equal(0x1A0u, Hello.Mode);
            // The metadata update of /other.bin was revoked by the later revoke tag.
            var Other = Entries.Single(E => E.Path == "/other.bin");
            Assert.Equal(0u, Other.User);
            Assert.Equal(0x1A4u, Other.Mode);

            Assert.Equal(Copy, Data);
        }

        [Fact]
        public void CleanFixture_HasCleanJournal()
        {
            var Base = new Gfs2Reader(ReadFixture("gfs2-journal-base.img.gz"));
            Assert.True(Base.JournalPresent);
            Assert.False(Base.JournalDirty);
            Assert.False(Base.JournalReplayed);
            Assert.Equal(0, Base.JournalReplayedBlocks);
            Assert.Null(Base.JournalError);
            Assert.True(Base.IsComplete);
            Assert.Equal(HelloBase, Base.Read("/hello.bin"));
            Assert.Equal(OtherBase, Base.Read("/other.bin"));

            // Real mkfs.gfs2 fixture with a clean journal.
            var Existing = new Gfs2Reader(ReadFixture("gfs2-64m.img.gz"));
            Assert.True(Existing.JournalPresent);
            Assert.False(Existing.JournalDirty);
            Assert.False(Existing.JournalReplayed);
            Assert.Null(Existing.JournalError);
            Assert.True(Existing.IsComplete);
        }

        [Fact]
        public void DirtyFixture_ImportsReplayedTreeThroughPlugin()
        {
            var Data = ReadFixture("gfs2-journal-dirty.img.gz");
            var Plugin = FilesystemDetector.DetectFilesystemPlugin(Data);
            var Fs = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Data).ReadToFs(Fs);
            Assert.True(Fs.ReadComplete);

            var Hello = (FFile)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "hello.bin");
            Assert.Equal(HelloReplayed, Hello.Content);
            var Other = (FFile)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "other.bin");
            Assert.Equal(OtherReplayed, Other.Content);
        }

        [Fact]
        public void CorruptJournal_FallsBackToCommittedTreeAndMarksIncomplete()
        {
            var Data = ReadFixture("gfs2-journal-dirty.img.gz");
            // Corrupt the metadata log descriptor block in the active journal.
            int Desc = -1;
            for (int Off = 0; Off + 4096 <= Data.Length; Off += 4096)
            {
                if ((Data[Off] == 0x01) && (Data[Off + 1] == 0x16) &&
                    (Data[Off + 2] == 0x19) && (Data[Off + 3] == 0x70) &&
                    (Data[Off + 4] == 0x00) && (Data[Off + 5] == 0x00) &&
                    (Data[Off + 6] == 0x00) && (Data[Off + 7] == 0x09) &&
                    (Data[Off + 24] == 0x00) && (Data[Off + 25] == 0x00) &&
                    (Data[Off + 26] == 0x01) && (Data[Off + 27] == 0x2C))
                {
                    Desc = Off;
                    break;
                }
            }
            Assert.True(Desc >= 0);
            Data[Desc] ^= 0xFF;

            var Reader = new Gfs2Reader(Data);
            Assert.True(Reader.JournalPresent);
            Assert.True(Reader.JournalDirty);
            Assert.False(Reader.JournalReplayed);
            Assert.Equal(0, Reader.JournalReplayedBlocks);
            Assert.NotNull(Reader.JournalError);
            Assert.False(Reader.IsComplete);

            Assert.Equal(HelloBase, Reader.Read("/hello.bin"));
            Assert.Equal(OtherBase, Reader.Read("/other.bin"));
        }
    }
}
