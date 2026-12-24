using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFsAncientFs;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class QnxRecoveryTests
    {
        private const string HashOldLog = "68beedf4721f5e7262a0a85f6379b695982684b22905bdaef95d4b5cb9926951";
        private const string HashGone = "ca4819a9103f0f0aa1e0e8fabed09f7c33cbcae4f16fb72bbbc2e1124fe1c773";
        private const string HashGoneOld = "13e233bbb13dfb0c55e97a7d87dbc6933bae31576d23f5b924d8a3b0869cab24";
        private const string HashCurrentOld = "8e531d1c9c48fd33497725c2e4b981d7d9e14ccfbef205098f8dbc90b3e52474";
        private const string HashUnnamed = "0f6057c095a415664832266a35e0699782ec517c6ef4e54569dc4a3d4911945b";
        private const string HashReadme = "0063a1b6d6e0c63a2ab5484bb162d6a5e002f4f42f1287e6bbe3280f15ce218c";
        private const string HashCurrent = "76f92494bfd7a92b3ac3193cb58197580ad525692031f33bcfe4a5cef8d8a770";
        private const string HashOnly = "ad307810d30654f894701209ab2a1f23b37983d6ab6d30799d880b424b1f4e5d";

        private static byte[] FixtureGz(string Dir, string Name)
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", Dir, Name);
            Assert.True(System.IO.File.Exists(Path), "Missing fixture " + Path);
            using var Stream = System.IO.File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static string Sha256(byte[] Data)
        {
            using var H = SHA256.Create();
            return Convert.ToHexString(H.ComputeHash(Data)).ToLowerInvariant();
        }

        private static FilesystemEntry[] Entries(QnxEfsReader Reader, string Path) => Reader.ReadDir(Path);
        private static FilesystemEntry[] Entries(QnxEtfsReader Reader, string Path) => Reader.ReadDir(Path);

        private static FilesystemEntry Find(QnxEfsReader Reader, string Path) =>
            Reader.ReadDir(Path.Substring(0, Math.Max(1, Path.LastIndexOf('/'))))
                .Single(E => E.ShortName == Path.Substring(Path.LastIndexOf('/') + 1));

        private static FilesystemEntry Find(QnxEtfsReader Reader, string Path) =>
            Reader.ReadDir(Path.Substring(0, Math.Max(1, Path.LastIndexOf('/'))))
                .Single(E => E.ShortName == Path.Substring(Path.LastIndexOf('/') + 1));

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Efs_Recovery_ExposesDeletedHistoryOnlyInRecoveryMode(bool BigEndian)
        {
            var Data = FixtureGz("qnxefs", BigEndian ? "efs-be.img.gz" : "efs-le.img.gz");
            var Copy = (byte[])Data.Clone();

            var Live = new QnxEfsReader(Data);
            Assert.False(Live.RecoverDeleted);
            Assert.False(Live.RecoveryIncomplete);
            Assert.Equal(0, Live.RecoveredFileCount);
            Assert.DoesNotContain(Live.ReadDir("/partition1"), E => E.ShortName == "lost+found");
            Assert.DoesNotContain(Live.ReadDir("/partition2"), E => E.ShortName == "lost+found");

            var Reader = new QnxEfsReader(Data, null, true);
            Assert.True(Reader.RecoverDeleted);
            Assert.True(Reader.RecoveryIncomplete);
            Assert.Equal(6, Reader.RecoveredFileCount);
            Assert.True(Reader.IsComplete);
            Assert.Equal(Copy, Data);

            // Live tree remains intact in recovery mode.
            Assert.Equal(HashReadme, Sha256(Reader.Read("/partition1/readme.txt")));
            Assert.Equal(HashCurrent, Sha256(Reader.Read("/partition1/log/current.log")));
            Assert.Equal(HashOnly, Sha256(Reader.Read("/partition2/only.bin")));
            Assert.DoesNotContain(Reader.ReadDir("/partition2"), E => E.ShortName == "lost+found");

            // Deleted files with a directory entry.
            var OldLog = Find(Reader, "/partition1/lost+found/deleted/log/old.log");
            Assert.Equal(FilesystemItemType.File, OldLog.NodeType);
            Assert.Equal(0x1A0u, OldLog.Mode);
            Assert.Equal(1333u, OldLog.Size);
            Assert.Equal(1700000008, new DateTimeOffset(OldLog.Modified).ToUnixTimeSeconds());
            Assert.Equal(HashOldLog, Sha256(Reader.Read("/partition1/lost+found/deleted/log/old.log")));

            var Gone = Find(Reader, "/partition1/lost+found/deleted/gone.bin");
            Assert.Equal(0x180u, Gone.Mode);
            Assert.Equal(400u, Gone.Size);
            Assert.Equal(1700000009, new DateTimeOffset(Gone.Modified).ToUnixTimeSeconds());
            Assert.Equal(HashGone, Sha256(Reader.Read("/partition1/lost+found/deleted/gone.bin")));

            // Deleted file whose chain cannot be resolved.
            var Broken = Find(Reader, "/partition1/lost+found/unrecoverable/broken.dat");
            Assert.Equal(0x1A4u, Broken.Mode);
            Assert.Equal(0u, Broken.Size);
            Assert.Empty(Reader.Read("/partition1/lost+found/unrecoverable/broken.dat"));

            // Leftover superseded/deleted extents attributed to a known file.
            var GoneOld = Find(Reader, "/partition1/lost+found/old/gone.bin");
            Assert.Equal(0x180u, GoneOld.Mode);
            Assert.Equal(256u, GoneOld.Size);
            Assert.Equal(HashGoneOld, Sha256(Reader.Read("/partition1/lost+found/old/gone.bin")));

            var CurrentOld = Find(Reader, "/partition1/lost+found/old/log/current.log");
            Assert.Equal(0x1A4u, CurrentOld.Mode);
            Assert.Equal(400u, CurrentOld.Size);
            Assert.Equal(1700000040, new DateTimeOffset(CurrentOld.Modified).ToUnixTimeSeconds());
            Assert.Equal(HashCurrentOld, Sha256(Reader.Read("/partition1/lost+found/old/log/current.log")));

            // Extent run with no directory entry: synthetic deterministic name.
            var UnnamedDir = Reader.ReadDir("/partition1/lost+found/unnamed");
            Assert.Single(UnnamedDir);
            var Unnamed = UnnamedDir[0];
            Assert.Equal(FilesystemItemType.File, Unnamed.NodeType);
            Assert.Equal(0x1A4u, Unnamed.Mode);
            Assert.Equal(296u, Unnamed.Size);
            Assert.Matches(@"^unit\d+_extent\d+$", Unnamed.ShortName);
            Assert.Equal(HashUnnamed, Sha256(Reader.Read("/partition1/lost+found/unnamed/" + Unnamed.ShortName)));
        }

        [Fact]
        public void Efs_Recovery_RealQnxImageRecoversRemovedAndSupersededFiles()
        {
            var Data = FixtureGz("qnxefs", "efs-qnx.img.gz");
            var Reader = new QnxEfsReader(Data, null, true);
            Assert.True(Reader.RecoverDeleted);
            Assert.Equal(2, Reader.RecoveredFileCount);
            Assert.False(Reader.RecoveryIncomplete);

            Assert.Contains(Reader.ReadDir("/"), E => E.ShortName == "lost+found");
            var LostFound = Reader.ReadDir("/lost+found");
            Assert.Contains(LostFound, E => E.ShortName == "deleted");
            Assert.Contains(LostFound, E => E.ShortName == "old");

            var Removed = Find(Reader, "/lost+found/deleted/this_file_is_removed");
            Assert.Equal(16u, Removed.Size);
            Assert.Equal(0x1B4u, Removed.Mode);
            var RemovedContent = Reader.Read("/lost+found/deleted/this_file_is_removed");
            Assert.Equal(16, RemovedContent.Length);
            // The QNX test script copied this_file_is_removed to this_file_is_a_copy
            // before deleting it, so the live copy is an in-image content oracle.
            Assert.Equal(Reader.Read("/this_file_is_a_copy"), RemovedContent);

            // The original 10 KiB written range of this_file_is_large was later
            // overwritten; the superseded 10240-byte extent is still on flash.
            var LargeOld = Find(Reader, "/lost+found/old/this_file_is_large");
            Assert.Equal(10240u, LargeOld.Size);
            Assert.Equal(0x1B4u, LargeOld.Mode);
            var LargeOldContent = Reader.Read("/lost+found/old/this_file_is_large");
            Assert.Equal(10240, LargeOldContent.Length);
            Assert.Contains(LargeOldContent, B => B != 0xFF);

            // The live tree still has the original 11 entries plus lost+found.
            Assert.Equal(12, Reader.ReadDir("/").Length);
        }

        private static byte[] EtfsPageData(byte[] Data, int PageSize, int PageIndex)
        {
            int Unit = PageSize + 16;
            var Result = new byte[PageSize];
            Buffer.BlockCopy(Data, PageIndex * Unit, Result, 0, PageSize);
            return Result;
        }

        private static int FirstActiveEtfsPageForFid(byte[] Data, int PageSize, uint Fid)
        {
            int Unit = PageSize + 16;
            int Count = Data.Length / Unit;
            for (int I = 0; I < Count; I++)
            {
                int Off = I * Unit + PageSize;
                uint PageFid = (uint)(Data[Off] | (Data[Off + 1] << 8) | (Data[Off + 2] << 16) | (Data[Off + 3] << 24));
                byte Ta = Data[Off + 10];
                if ((PageFid == Fid) && (((Ta & 0x0F) == 0) || ((Ta & 0x0F) == 1)))
                    return I;
            }
            return -1;
        }

        [Fact]
        public void Etfs_Recovery_RecoversRemovedFileFromHistoricalFileTableAndPages()
        {
            var Data = FixtureGz("qnxetfs", "etfs-test_image.bin.gz");
            var Copy = (byte[])Data.Clone();

            var Live = new QnxEtfsReader(Data);
            Assert.False(Live.RecoverDeleted);
            Assert.False(Live.RecoveryIncomplete);
            Assert.Equal(0, Live.RecoveredFileCount);
            Assert.DoesNotContain(Live.ReadDir("/"), E => E.ShortName == "lost+found");
            Assert.Null(Live.Read("/this_file_is_removed"));

            var Reader = new QnxEtfsReader(Data, null, true);
            Assert.True(Reader.RecoverDeleted);
            Assert.False(Reader.RecoveryIncomplete);
            Assert.Equal(1, Reader.RecoveredFileCount);
            Assert.Equal(Copy, Data);

            // Live tree remains available.
            Assert.Equal(16, Reader.Read("/this_file_is_small").Length);
            Assert.Equal(16384, Reader.Read("/this_file_is_large").Length);
            Assert.Equal(12, Reader.ReadDir("/").Count(E => E.ShortName != "lost+found"));

            var LostFound = Reader.ReadDir("/lost+found");
            Assert.Contains(LostFound, E => E.ShortName == "deleted");
            Assert.DoesNotContain(LostFound, E => E.ShortName == "incomplete");
            var Deleted = Reader.ReadDir("/lost+found/deleted");
            var Removed = Deleted.Single(E => E.ShortName == "this_file_is_removed");
            Assert.Equal(FilesystemItemType.File, Removed.NodeType);
            Assert.Equal(0x1B4u, Removed.Mode);
            Assert.Equal(16u, Removed.Size);
            Assert.Equal(1660884347, new DateTimeOffset(Removed.Modified).ToUnixTimeSeconds());

            int HistoricalPage = FirstActiveEtfsPageForFid(Data, Reader.FileSystemPageSize, 8);
            Assert.True(HistoricalPage >= 0);
            byte[] Expected = EtfsPageData(Data, Reader.FileSystemPageSize, HistoricalPage)
                .Take((int)Removed.Size).ToArray();
            Assert.Equal(Expected, Reader.Read("/lost+found/deleted/this_file_is_removed"));
        }

        [Fact]
        public void Etfs_Recovery_MarksIncompleteWhenHistoricalDataPageWasReusedOrLost()
        {
            var Data = FixtureGz("qnxetfs", "etfs-test_image.bin.gz");
            var Probe = new QnxEtfsReader(Data);
            int PageSize = Probe.FileSystemPageSize;
            int LostPage = FirstActiveEtfsPageForFid(Data, PageSize, 8);
            Assert.True(LostPage >= 0);

            // Invalidate the historical transaction record of the removed file's
            // data page (the live file uses a later page, so the live tree stays intact).
            int Unit = PageSize + 16;
            for (int I = 0; I < 16; I++)
                Data[LostPage * Unit + PageSize + I] = 0xFF;

            var Reader = new QnxEtfsReader(Data, null, true);
            Assert.True(Reader.RecoverDeleted);
            Assert.True(Reader.RecoveryIncomplete);
            Assert.Equal(1, Reader.RecoveredFileCount);
            Assert.Equal(12, Reader.ReadDir("/").Count(E => E.ShortName != "lost+found"));

            var LostFound = Reader.ReadDir("/lost+found");
            Assert.Contains(LostFound, E => E.ShortName == "incomplete");
            Assert.DoesNotContain(LostFound, E => E.ShortName == "deleted");
            var Incomplete = Reader.ReadDir("/lost+found/incomplete");
            var Removed = Incomplete.Single(E => E.ShortName == "this_file_is_removed");
            Assert.Equal(16u, Removed.Size);
            var Content = Reader.Read("/lost+found/incomplete/this_file_is_removed");
            Assert.Equal(16, Content.Length);
            Assert.All(Content, B => Assert.Equal(0xFF, B));
        }
    }
}
