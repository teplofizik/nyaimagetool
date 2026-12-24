using NyaFs.Filesystem.UbiFs.Ubifs;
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
    /// UBIFS journal replay. The 19-LEB raw base image has /hello.txt,
    /// /other.txt and /cut.txt (6000 bytes each); the dirty fixture marks the
    /// newest master dirty and supplies a CS + two bud references in the log,
    /// replaying metadata/data updates, a new file, a deletion and truncation.
    /// </summary>
    public class UbifsJournalTests
    {
        private const int LebSize = 126976;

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

        private static byte[] Pattern(int Length, int Mul, int Add, string Prefix = null)
        {
            var Result = new byte[Length];
            for (int I = 0; I < Length; I++)
                Result[I] = (byte)((I * Mul + Add) & 0xFF);
            if (Prefix != null)
            {
                var P = Encoding.ASCII.GetBytes(Prefix);
                Array.Copy(P, 0, Result, 0, P.Length);
            }
            return Result;
        }

        private static byte[] HelloBase => Pattern(6000, 7, 3, "HELLO UBIFS BASE");
        private static byte[] OtherBase => Pattern(6000, 11, 5, "OTHER UBIFS FILE");
        private static byte[] CutBase => Pattern(6000, 13, 7, "CUT UBIFS BASE!!");
        private static byte[] CutTruncated => Pattern(4096, 13, 7, "CUT UBIFS BASE!!");
        private static byte[] HelloReplayed
        {
            get
            {
                var Result = Pattern(6000, 7, 3, "HELLO UBIFS BASE");
                var Blk = Pattern(4096, 17, 9, "UBIFS REPLAYED!!");
                Array.Copy(Blk, 0, Result, 0, Blk.Length);
                return Result;
            }
        }
        private static byte[] NewReplayed => Pattern(5000, 23, 1, "NEW UBIFS FILE!!");

        [Fact]
        public void DirtyFixture_JournalIsReplayed()
        {
            var Data = ReadFixture("ubifs/ubifs-journal-dirty.img.gz");
            var Copy = (byte[])Data.Clone();
            var Reader = new UbifsReader(Data, LebSize);

            Assert.True(Reader.JournalPresent);
            Assert.True(Reader.JournalDirty);
            Assert.True(Reader.JournalReplayed);
            Assert.Equal(2, Reader.JournalReplayedBlocks);
            Assert.Null(Reader.JournalError);
            Assert.True(Reader.IsComplete);

            Assert.Equal(HelloReplayed, Reader.Read("/hello.txt"));
            Assert.Null(Reader.Read("/other.txt"));
            Assert.Equal(CutTruncated, Reader.Read("/cut.txt"));
            Assert.Equal(NewReplayed, Reader.Read("/new.txt"));

            var Entries = Reader.ReadDir("/");
            Assert.DoesNotContain(Entries, E => E.ShortName == "other.txt");
            var Hello = Entries.Single(E => E.ShortName == "hello.txt");
            Assert.Equal(1234u, Hello.User);
            Assert.Equal(5678u, Hello.Group);
            Assert.Equal(0x1A0u, Hello.Mode);
            Assert.Equal(6000u, Hello.Size);
            var Cut = Entries.Single(E => E.ShortName == "cut.txt");
            Assert.Equal(4096u, Cut.Size);
            var New = Entries.Single(E => E.ShortName == "new.txt");
            Assert.Equal(222u, New.User);
            Assert.Equal(333u, New.Group);
            Assert.Equal(0x1A4u, New.Mode);
            Assert.Equal(5000u, New.Size);

            Assert.Equal(Copy, Data);
        }

        [Fact]
        public void CleanFixture_HasCleanJournal()
        {
            var Base = new UbifsReader(ReadFixture("ubifs/ubifs-journal-base.img.gz"), LebSize);
            Assert.True(Base.JournalPresent);
            Assert.False(Base.JournalDirty);
            Assert.False(Base.JournalReplayed);
            Assert.Equal(0, Base.JournalReplayedBlocks);
            Assert.Null(Base.JournalError);
            Assert.True(Base.IsComplete);
            Assert.Equal(HelloBase, Base.Read("/hello.txt"));
            Assert.Equal(OtherBase, Base.Read("/other.txt"));
            Assert.Equal(CutBase, Base.Read("/cut.txt"));
            Assert.Null(Base.Read("/new.txt"));
        }

        [Fact]
        public void DirtyFixture_ImportsReplayedTreeThroughPlugin()
        {
            var Data = ReadFixture("ubifs/ubifs-journal-dirty.img.gz");
            var Plugin = FilesystemDetector.DetectFilesystemPlugin(Data);
            var Fs = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Data).ReadToFs(Fs);
            Assert.True(Fs.ReadComplete);

            Assert.DoesNotContain(Fs.Fs.Root.Items, I => I.ShortFilename == "other.txt");
            var Hello = (FFile)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "hello.txt");
            Assert.Equal(HelloReplayed, Hello.Content);
            var Cut = (FFile)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "cut.txt");
            Assert.Equal(CutTruncated, Cut.Content);
            var New = (FFile)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "new.txt");
            Assert.Equal(NewReplayed, New.Content);
        }

        [Fact]
        public void CorruptJournal_FallsBackToCommittedTreeAndMarksIncomplete()
        {
            var Data = ReadFixture("ubifs/ubifs-journal-dirty.img.gz");
            // Corrupt the commit start node at the beginning of log LEB 3.
            Data[3 * LebSize] ^= 0xFF;

            var Reader = new UbifsReader(Data, LebSize);
            Assert.True(Reader.JournalPresent);
            Assert.True(Reader.JournalDirty);
            Assert.False(Reader.JournalReplayed);
            Assert.Equal(0, Reader.JournalReplayedBlocks);
            Assert.NotNull(Reader.JournalError);
            Assert.False(Reader.IsComplete);

            Assert.Equal(HelloBase, Reader.Read("/hello.txt"));
            Assert.Equal(OtherBase, Reader.Read("/other.txt"));
            Assert.Equal(CutBase, Reader.Read("/cut.txt"));
            Assert.Null(Reader.Read("/new.txt"));
        }
    }
}
