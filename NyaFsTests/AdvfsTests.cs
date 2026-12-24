using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFsAncientFs;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Xunit;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;

namespace NyaFsTests
{
    public class AdvfsTests
    {
        private static byte[] ReadFixture(string Name)
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory,
                "Fixtures", "advfs", Name);
            Assert.True(File.Exists(Path), "missing fixture " + Path);
            using var Stream = File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static readonly uint[] CksumTable = BuildCksumTable();

        private static uint[] BuildCksumTable()
        {
            var T = new uint[256];
            for (uint I = 0; I < 256; I++)
            {
                uint C = I << 24;
                for (int J = 0; J < 8; J++)
                    C = ((C & 0x80000000u) != 0) ? ((C << 1) ^ 0x04C11DB7u) : (C << 1);
                T[I] = C;
            }
            return T;
        }

        private static uint PosixCksum(byte[] Buf)
        {
            uint Crc = 0;
            for (int I = 0; I < Buf.Length; I++)
                Crc = (Crc << 8) ^ CksumTable[((Crc >> 24) ^ Buf[I]) & 0xFFu];
            ulong N = (ulong)Buf.Length;
            while (N != 0)
            {
                Crc = (Crc << 8) ^ CksumTable[((Crc >> 24) ^ (uint)(N & 0xFFu)) & 0xFFu];
                N >>= 8;
            }
            return ~Crc;
        }

        private static void AssertTree(AdvfsReader Reader, int Version,
            uint Random1k, uint Random4k, uint Nested8k, uint Sparse)
        {
            Assert.Equal(Version, Reader.OdsVersion);
            Assert.Equal("primary", Reader.FilesetName);
            Assert.Equal("primary", Reader.VolumeName);
            Assert.Equal(8192, Reader.FileSystemPageSize);
            Assert.Equal(8192L * 8192L, Reader.VolumeBytes);
            Assert.Contains("primary", Reader.FilesetNames);
            Assert.Contains("primary_snap", Reader.FilesetNames);
            Assert.True(Reader.IsComplete);
            Assert.True(Reader.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0u, U);
            Assert.Equal(0u, G);
            Assert.Equal(0x1EDu, M);
            Assert.Equal("advfs:1:2:0", Reader.GetDirectoryIdentity("/"));
            Assert.NotNull(Reader.GetDirectoryIdentity("/subdir"));
            Assert.NotEqual(Reader.GetDirectoryIdentity("/"), Reader.GetDirectoryIdentity("/subdir"));
            Assert.Null(Reader.GetDirectoryIdentity("/random_1k.bin"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(new[] {
                ".tags", "quota.group", "quota.user", "random_1k.bin",
                "random_4k.bin", "sparse_test.bin", "subdir"
            }, Root.Select(E => E.ShortName).OrderBy(N => N, StringComparer.Ordinal).ToArray());
            Assert.Equal(7, Root.Length);

            var DotTags = Root.Single(E => E.ShortName == ".tags");
            Assert.Equal(FilesystemItemType.Directory, DotTags.NodeType);
            Assert.Equal(0x1C0u, DotTags.Mode); // 0700
            Assert.Equal(0u, DotTags.Size);
            Assert.Empty(Reader.ReadDir("/.tags"));

            var Quota = Root.Single(E => E.ShortName == "quota.user");
            Assert.Equal(FilesystemItemType.File, Quota.NodeType);
            Assert.Equal(0x1A0u, Quota.Mode); // 0640
            Assert.Equal(20u, Quota.User);
            Assert.Equal(0u, Quota.Group);
            Assert.Equal(8192u, Quota.Size);
            Assert.Equal(8192, Reader.Read("/quota.user").Length);

            var SubDir = Root.Single(E => E.ShortName == "subdir");
            Assert.Equal(FilesystemItemType.Directory, SubDir.NodeType);
            Assert.Equal(0x1EDu, SubDir.Mode); // 0755
            Assert.Equal(Version == 3
                ? new DateTime(2026, 7, 7, 9, 51, 28, 992, DateTimeKind.Utc)
                : new DateTime(2026, 7, 7, 9, 41, 40, DateTimeKind.Utc), SubDir.Modified);
            var SubEntries = Reader.ReadDir("/subdir");
            Assert.Single(SubEntries);
            var Nested = SubEntries[0];
            Assert.Equal("nested_8k.bin", Nested.ShortName);
            Assert.Equal(FilesystemItemType.File, Nested.NodeType);
            Assert.Equal(0x1A4u, Nested.Mode);
            Assert.Equal(8192u, Nested.Size);
            byte[] NestedData = Reader.Read("subdir/nested_8k.bin");
            Assert.NotNull(NestedData);
            Assert.Equal(8192, NestedData.Length);
            Assert.Equal(Nested8k, PosixCksum(NestedData));

            var R1 = Root.Single(E => E.ShortName == "random_1k.bin");
            Assert.Equal(1024u, R1.Size);
            Assert.Equal(0x1A4u, R1.Mode);
            var R1Data = Reader.Read("/random_1k.bin");
            Assert.Equal(1024, R1Data.Length);
            Assert.Equal(Random1k, PosixCksum(R1Data));

            var R4Data = Reader.Read("random_4k.bin");
            Assert.Equal(4096, R4Data.Length);
            Assert.Equal(Random4k, PosixCksum(R4Data));

            var SparseEntry = Root.Single(E => E.ShortName == "sparse_test.bin");
            Assert.Equal(66560u, SparseEntry.Size);
            var SparseData = Reader.Read("/sparse_test.bin");
            Assert.Equal(66560, SparseData.Length);
            Assert.Equal(Sparse, PosixCksum(SparseData));

            Assert.Null(Reader.Read("/subdir"));
            Assert.Null(Reader.Read("/missing"));
            Assert.Empty(Reader.ReadDir("/missing"));
            Assert.Null(Reader.ReadLink("/random_1k.bin"));
            Assert.Null(Reader.ReadDevice("/random_1k.bin"));
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Advfs_V3Single_ReadsTreeAndData()
        {
            var Data = ReadFixture("advfs-v3-single.vdisk.gz");
            Assert.True(AdvfsReader.IsAdvfs(Data));
            var Reader = new AdvfsReader(Data);
            Assert.Equal(3, Reader.OdsVersion);
            AssertTree(Reader, 3, 1540616566u, 428563433u, 690244400u, 2881231933u);
        }

        [Fact]
        public void Advfs_V4Single_ReadsTreeAndData()
        {
            var Data = ReadFixture("advfs-v4-single.vdisk.gz");
            Assert.True(AdvfsReader.IsAdvfs(Data));
            var Reader = new AdvfsReader(Data);
            Assert.Equal(4, Reader.OdsVersion);
            AssertTree(Reader, 4, 2943379816u, 1965366879u, 3329289784u, 2421383984u);
        }

        [Fact]
        public void Advfs_Plugin_DetectAndImport()
        {
            foreach (var Name in new[] { "advfs-v3-single.vdisk.gz", "advfs-v4-single.vdisk.gz" })
            {
                var Data = ReadFixture(Name);
                var Plugin = new AdvfsFilesystemPlugin();
                Assert.True(Plugin.DetectFilesystem(new NyaFs.ImageFormat.ImageData(Data, "image.vdisk")));
                Assert.False(Plugin.DetectFilesystem(new NyaFs.ImageFormat.ImageData(new byte[32768], "no.img")));
                Assert.NotEmpty(Plugin.Description);

                var Fs = new LinuxFilesystem();
                Plugin.GetFilesystemReader(Data).ReadToFs(Fs);
                Assert.True(Fs.ReadComplete);
                var R1 = (FFile)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "random_1k.bin");
                Assert.Equal(1024, R1.Content.Length);
                var Sub = (FDir)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "subdir");
                var Nested = (FFile)Sub.Items.Single(I => I.ShortFilename == "nested_8k.bin");
                Assert.Equal(8192, Nested.Content.Length);
                var Sparse = (FFile)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "sparse_test.bin");
                Assert.Equal(66560, Sparse.Content.Length);
            }
        }

        [Fact]
        public void Advfs_CloneFallback_V3AndV4()
        {
            var V3 = ReadFixture("advfs-v3-clone.vdisk.gz");
            var Clone3 = new AdvfsReader(V3, null, "clone_snap");
            Assert.True(Clone3.SelectedFilesetIsClone);
            Assert.Equal("clone_snap", Clone3.FilesetName);
            Assert.Equal(3, Clone3.OdsVersion);
            var Root3 = Clone3.ReadDir("/");
            Assert.Equal(new[] { ".tags", "original_data.bin", "quota.group", "quota.user", "unchanged.bin" },
                Root3.Select(E => E.ShortName).OrderBy(N => N, StringComparer.Ordinal).ToArray());
            var Orig3 = Clone3.Read("/original_data.bin");
            Assert.Equal(16384, Orig3.Length);
            Assert.Equal(531619334u, PosixCksum(Orig3));
            var Unch3 = Clone3.Read("/unchanged.bin");
            Assert.Equal(1024, Unch3.Length);
            Assert.Equal(3870428147u, PosixCksum(Unch3));
            Assert.True(Clone3.IsComplete);

            var V4 = ReadFixture("advfs-v4-clone.vdisk.gz");
            var Clone4 = new AdvfsReader(V4, null, "clone_snap");
            Assert.True(Clone4.SelectedFilesetIsClone);
            Assert.Equal(4, Clone4.OdsVersion);
            var Orig4 = Clone4.Read("/original_data.bin");
            Assert.Equal(16384, Orig4.Length);
            Assert.Equal(2741767821u, PosixCksum(Orig4));
            var Unch4 = Clone4.Read("/unchanged.bin");
            Assert.Equal(1024, Unch4.Length);
            Assert.Equal(3578312582u, PosixCksum(Unch4));
            Assert.True(Clone4.IsComplete);

            // Default selection on clone images picks the original fileset.
            var Primary3 = new AdvfsReader(V3);
            Assert.False(Primary3.SelectedFilesetIsClone);
            Assert.Equal("primary", Primary3.FilesetName);
        }

        [Fact]
        public void Advfs_RejectsBadMagicOrVersion()
        {
            var Data = ReadFixture("advfs-v3-single.vdisk.gz");
            Assert.False(AdvfsReader.IsAdvfs(new byte[4096]));
            Assert.False(AdvfsReader.IsAdvfs(new byte[65536]));
            Assert.Throws<InvalidOperationException>(() => new AdvfsReader(new byte[4096]));

            var BadMagic = (byte[])Data.Clone();
            BadMagic[(int)AdvfsReader.MagicAbsoluteOffset] ^= 0xFF;
            Assert.False(AdvfsReader.IsAdvfs(BadMagic));
            Assert.Throws<InvalidOperationException>(() => new AdvfsReader(BadMagic));

            var BadVersion = (byte[])Data.Clone();
            BigEndianWrite(BadVersion, AdvfsReader.FirstBmtPage * AdvfsReader.PageSize + 12, 0u);
            Assert.False(AdvfsReader.IsAdvfs(BadVersion));
            Assert.Throws<InvalidOperationException>(() => new AdvfsReader(BadVersion));

            Assert.Throws<InvalidOperationException>(() =>
                new AdvfsReader(Data, null, "does-not-exist"));
        }

        private static void BigEndianWrite(byte[] B, int O, uint V)
        {
            B[O] = (byte)(V & 0xFF);
            B[O + 1] = (byte)((V >> 8) & 0xFF);
            B[O + 2] = (byte)((V >> 16) & 0xFF);
            B[O + 3] = (byte)((V >> 24) & 0xFF);
        }
    }
}
