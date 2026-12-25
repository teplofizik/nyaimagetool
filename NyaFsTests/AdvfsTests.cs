using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFsAncientFs;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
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

        [Fact]
        public void Advfs_Writer_RoundTrip()
        {
            var Large = new byte[3 * 8192 + 123];
            for (int I = 0; I < Large.Length; I++)
                Large[I] = (byte)((I * 31 + 7) & 0xFF);
            var Nested = new byte[10000];
            for (int I = 0; I < Nested.Length; I++)
                Nested[Nested.Length - 1 - I] = (byte)((I * 13 + 3) & 0xFF);
            var Stamp = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc);

            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.User = 0;
            Fs.Fs.Root.Group = 0;
            Fs.Fs.Root.Modified = Stamp;
            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 1000, 1001, 0x1A4, Encoding.ASCII.GetBytes("hello advfs\n"))
            {
                Modified = Stamp
            });
            Fs.Fs.Root.Items.Add(new FFile("large.bin", 0, 0, 0x180, Large) { Modified = Stamp });
            Fs.Fs.Root.Items.Add(new FFile("empty.bin", 0, 0, 0x1A4, Array.Empty<byte>()) { Modified = Stamp });
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.SymLink("link", 0, 0, 0x1FF, "../target")
            {
                Modified = Stamp
            });
            var Sub = new FDir("subdir", 0, 0, 0x1ED) { Modified = Stamp };
            Sub.Items.Add(new FFile("nested.dat", 0, 0, 0x1A4, Nested) { Modified = Stamp });
            Fs.Fs.Root.Items.Add(Sub);
            Fs.Fs.Root.Items.Add(new FDir("emptydir", 0, 0, 0x1ED) { Modified = Stamp });

            var Writer = new AdvfsWriter { FilesetName = "testfs", VolumeSize = 4 * 1024 * 1024 };
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.Equal(4 * 1024 * 1024, Image.Length);
            Assert.True(AdvfsReader.IsAdvfs(Image));

            var Reader = new AdvfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(4, Reader.OdsVersion);
            Assert.Equal("testfs", Reader.FilesetName);
            Assert.Equal("testfs", Reader.VolumeName);
            Assert.Equal(4L * 1024 * 1024, Reader.VolumeBytes);
            Assert.Equal(1u, Reader.DeclaredVolumeCount);
            Assert.True(Reader.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0u, U);
            Assert.Equal(0u, G);
            Assert.Equal(0x1EDu, M);
            Assert.NotNull(Reader.GetDirectoryIdentity("/"));
            Assert.NotEqual(Reader.GetDirectoryIdentity("/"), Reader.GetDirectoryIdentity("/subdir"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(new[] { "empty.bin", "emptydir", "hello.txt", "large.bin", "link", "subdir" },
                Root.Select(E => E.ShortName).OrderBy(N => N, StringComparer.Ordinal).ToArray());
            var Hello = Root.Single(E => E.ShortName == "hello.txt");
            Assert.Equal(FilesystemItemType.File, Hello.NodeType);
            Assert.Equal(0x1A4u, Hello.Mode);
            Assert.Equal(1000u, Hello.User);
            Assert.Equal(1001u, Hello.Group);
            Assert.Equal(12u, Hello.Size);
            Assert.Equal(Stamp, Hello.Modified);
            Assert.Equal("hello advfs\n", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Equal(Large, Reader.Read("/large.bin"));
            Assert.Empty(Reader.Read("/empty.bin"));
            var Link = Root.Single(E => E.ShortName == "link");
            Assert.Equal(FilesystemItemType.SymLink, Link.NodeType);
            Assert.Equal(0x1FFu, Link.Mode);
            Assert.Equal("../target", Reader.ReadLink("/link"));
            Assert.Null(Reader.ReadLink("/hello.txt"));
            var SubEntries = Reader.ReadDir("/subdir");
            Assert.Single(SubEntries);
            Assert.Equal("nested.dat", SubEntries[0].ShortName);
            Assert.Equal(Nested, Reader.Read("/subdir/nested.dat"));
            Assert.Empty(Reader.ReadDir("/emptydir"));
            Assert.Null(Reader.Read("/missing"));
            Assert.True(Reader.IsComplete);

            var Plugin = new AdvfsFilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new NyaFs.ImageFormat.ImageData(Image, "out.vdisk")));
            Fs.SetFilesystemOption("advfs", "name", "PLUGVOL");
            Fs.SetFilesystemOption("advfs", "size", "4m");
            Assert.True(Plugin.CheckFilesystem(Fs));
            var PWriter = Plugin.GetFilesystemWriter(Fs);
            PWriter.WriteFs(Fs);
            byte[] PImage = PWriter.RawStream;
            Assert.Equal(4 * 1024 * 1024, PImage.Length);
            var PReader = new AdvfsReader(PImage);
            Assert.Equal("PLUGVOL", PReader.FilesetName);
            Assert.Equal(Large, PReader.Read("/large.bin"));
            Assert.Equal("../target", PReader.ReadLink("/link"));

            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(PImage).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(Large, ((FFile)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "large.bin")).Content);
            Assert.Equal("../target",
                ((NyaFs.Filesystem.Universal.Items.SymLink)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "link")).Target);
        }

        [Fact]
        public void Advfs_Writer_ManyEntriesAndMultiPageDir()
        {
            const int Count = 260;
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Modified = new DateTime(2024, 6, 7, 8, 9, 10, DateTimeKind.Utc);
            for (int I = 0; I < Count; I++)
            {
                string Name = "file_" + I.ToString("000") + ".bin";
                Fs.Fs.Root.Items.Add(new FFile(Name, 0, 0, 0x1A4,
                    Encoding.ASCII.GetBytes("content-" + I)) { Modified = Fs.Fs.Root.Modified });
            }
            Fs.FsSize = 4 * 1024 * 1024;
            var Writer = new AdvfsWriter { FilesetName = "many", VolumeSize = 4 * 1024 * 1024 };
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Reader = new AdvfsReader(Writer.RawStream);
            Assert.True(Reader.IsComplete);
            Assert.Equal("many", Reader.FilesetName);
            var Entries = Reader.ReadDir("/");
            Assert.Equal(Count, Entries.Length);
            Assert.Equal(Count, Entries.Select(E => E.ShortName).Distinct().Count());
            foreach (var N in new[] { 0, 1, 127, 255, Count - 1 })
            {
                string Name = "file_" + N.ToString("000") + ".bin";
                Assert.Equal(Encoding.ASCII.GetBytes("content-" + N), Reader.Read("/" + Name));
            }
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Advfs_MultiVolume_StripedV3AndV4()
        {
            foreach (int Ver in new[] { 3, 4 })
            {
                byte[] V1 = ReadFixture("advfs-v" + Ver + "-stripe-vol1.vdisk.gz");
                byte[] V2 = ReadFixture("advfs-v" + Ver + "-stripe-vol2.vdisk.gz");
                Assert.True(AdvfsReader.IsAdvfs(V1));
                Assert.True(AdvfsReader.IsAdvfs(V2));
                var Reader = new AdvfsReader(new[] { V1, V2 });
                Assert.True(Reader.IsComplete);
                Assert.Equal(Ver, Reader.OdsVersion);
                Assert.Equal(2, Reader.VolumeCount);
                Assert.Equal(2u, Reader.DeclaredVolumeCount);
                Assert.Equal(2L * 64L * 1024L * 1024L, Reader.TotalVolumeBytes);
                Assert.Equal("striped_fs", Reader.FilesetName);
                var Root = Reader.ReadDir("/");
                Assert.Equal(new[] { ".tags", "quota.group", "quota.user", "stripe_small.bin", "stripe_test.bin" },
                    Root.Select(E => E.ShortName).OrderBy(N => N, StringComparer.Ordinal).ToArray());
                var Big = Reader.Read("/stripe_test.bin");
                var Small = Reader.Read("/stripe_small.bin");
                Assert.NotNull(Big);
                Assert.NotNull(Small);
                Assert.Equal(32768, Big.Length);
                Assert.Equal(2048, Small.Length);
                Assert.Equal(Ver == 3 ? 617454444u : 2909353797u, PosixCksum(Big));
                Assert.Equal(Ver == 3 ? 4101904063u : 731383727u, PosixCksum(Small));
                Assert.True(Reader.IsComplete);

                // Concatenated member volumes are auto-split and exposed through the
                // normal single-image plugin entry point.
                byte[] Concat = new byte[V1.Length + V2.Length];
                Buffer.BlockCopy(V1, 0, Concat, 0, V1.Length);
                Buffer.BlockCopy(V2, 0, Concat, V1.Length, V2.Length);
                var Plugin = new AdvfsFilesystemPlugin();
                Assert.True(Plugin.DetectFilesystem(new NyaFs.ImageFormat.ImageData(Concat, "domain.bin")));
                var ConcatReader = new AdvfsReader(Concat);
                Assert.True(ConcatReader.IsComplete);
                Assert.Equal(2, ConcatReader.VolumeCount);
                Assert.Equal(Ver == 3 ? 617454444u : 2909353797u,
                    PosixCksum(ConcatReader.Read("/stripe_test.bin")));
                var Imported = new LinuxFilesystem();
                Plugin.GetFilesystemReader(Concat).ReadToFs(Imported);
                Assert.True(Imported.ReadComplete);
                var ImportedBig = (FFile)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "stripe_test.bin");
                Assert.Equal(Ver == 3 ? 617454444u : 2909353797u, PosixCksum(ImportedBig.Content));
                var ImportedSmall = (FFile)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "stripe_small.bin");
                Assert.Equal(Ver == 3 ? 4101904063u : 731383727u, PosixCksum(ImportedSmall.Content));
            }

            // Mixing volumes from different domains/versions must be rejected.
            byte[] V3a = ReadFixture("advfs-v3-stripe-vol1.vdisk.gz");
            byte[] V4b = ReadFixture("advfs-v4-stripe-vol2.vdisk.gz");
            Assert.Throws<InvalidOperationException>(() => new AdvfsReader(new[] { V3a, V4b }));
            Assert.Throws<ArgumentException>(() => new AdvfsReader(Array.Empty<byte[]>()));
        }

        [Fact]
        public void Advfs_Writer_SparseAndFragTails()
        {
            const int Page = AdvfsWriter.PageSize;
            var SparseMulti = new byte[8 * Page];
            for (int P = 0; P < 8; P += 2)
                for (int I = 0; I < Page; I++)
                    SparseMulti[P * Page + I] = (byte)((P * 37 + I * 7 + 3) & 0xFF);
            var GenZeros = new byte[3 * Page];
            for (int I = 0; I < Page; I++)
            {
                GenZeros[I] = (byte)(I + 1);
                GenZeros[2 * Page + I] = (byte)(255 - I);
            }
            var AllHole = new byte[3 * Page];
            var FragSmall = new byte[5000];
            for (int I = 0; I < FragSmall.Length; I++)
                FragSmall[I] = (byte)((I * 11 + 5) & 0xFF);
            var FragPartial = new byte[12000];
            for (int I = 0; I < FragPartial.Length; I++)
                FragPartial[I] = (byte)((I * 13 + 7) & 0xFF);
            var TailLarge = new byte[Page + 7500];
            for (int I = 0; I < TailLarge.Length; I++)
                TailLarge[I] = (byte)((I * 5 + 1) & 0xFF);

            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;
            var SMulti = new FFile("sparse_multi.bin", 0, 0, 0x1A4, SparseMulti);
            for (int P = 1; P < 8; P += 2)
                SMulti.FileRanges.Add(new FileRange(P * Page, Page, FileRangeKind.Hole));
            Fs.Fs.Root.Items.Add(SMulti);
            var AHole = new FFile("allhole.bin", 0, 0, 0x1A4, AllHole);
            AHole.FileRanges.Add(new FileRange(0, 3 * Page, FileRangeKind.Hole));
            Fs.Fs.Root.Items.Add(AHole);
            Fs.Fs.Root.Items.Add(new FFile("genzeros.bin", 0, 0, 0x1A4, GenZeros));
            Fs.Fs.Root.Items.Add(new FFile("fragsmall.txt", 0, 0, 0x1A4, FragSmall));
            Fs.Fs.Root.Items.Add(new FFile("fragpartial.bin", 0, 0, 0x180, FragPartial));
            Fs.Fs.Root.Items.Add(new FFile("taillarge.bin", 0, 0, 0x1A4, TailLarge));
            Fs.Fs.Root.Items.Add(new FFile("empty.bin", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.SymLink("sym", 0, 0, 0x1FF, "../tiny"));
            string LongTarget = new string('a', 300);
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.SymLink("longlink", 0, 0, 0x1FF, LongTarget));

            var Writer = new AdvfsWriter
            {
                FilesetName = "sparsefs",
                VolumeSize = 4 * 1024 * 1024,
                FragTails = true,
                SparseFiles = SparsePolicy.Generate
            };
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            var Reader = new AdvfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal("sparsefs", Reader.FilesetName);

            Assert.Equal(SparseMulti, Reader.Read("/sparse_multi.bin"));
            Assert.Equal(AllHole, Reader.Read("/allhole.bin"));
            Assert.Equal(GenZeros, Reader.Read("/genzeros.bin"));
            Assert.Equal(FragSmall, Reader.Read("/fragsmall.txt"));
            Assert.Equal(FragPartial, Reader.Read("/fragpartial.bin"));
            Assert.Equal(TailLarge, Reader.Read("/taillarge.bin"));
            Assert.Empty(Reader.Read("/empty.bin"));
            Assert.Equal("../tiny", Reader.ReadLink("/sym"));
            Assert.Equal(LongTarget, Reader.ReadLink("/longlink"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(new[] {
                new FileRange(Page, Page, FileRangeKind.Hole),
                new FileRange(3 * Page, Page, FileRangeKind.Hole),
                new FileRange(5 * Page, Page, FileRangeKind.Hole),
                new FileRange(7 * Page, Page, FileRangeKind.Hole)
            }, Root.Single(E => E.ShortName == "sparse_multi.bin").FileRanges.ToArray());
            Assert.Equal(new[] { new FileRange(0, 3 * Page, FileRangeKind.Hole) },
                Root.Single(E => E.ShortName == "allhole.bin").FileRanges.ToArray());
            Assert.Equal(new[] { new FileRange(Page, Page, FileRangeKind.Hole) },
                Root.Single(E => E.ShortName == "genzeros.bin").FileRanges.ToArray());

            // Frag tails: small (5000B -> 5 KiB), partial (3808B tail -> 4 KiB, page 1),
            // large tail 7500B (>7 KiB) stays dense in extents, empty has none.
            Assert.True(Reader.TryGetFragInfo("/fragsmall.txt", out uint Slot1, out uint Type1, out uint PageOff1));
            Assert.Equal(5u, Type1);
            Assert.Equal(0u, PageOff1);
            Assert.True(Reader.TryGetFragInfo("/fragpartial.bin", out uint Slot2, out uint Type2, out uint PageOff2));
            Assert.Equal(4u, Type2);
            Assert.Equal(1u, PageOff2);
            Assert.True(Reader.TryGetFragInfo("/taillarge.bin", out _, out uint Type3, out _));
            Assert.Equal(0u, Type3);
            Assert.True(Reader.TryGetFragInfo("/empty.bin", out _, out uint Type4, out _));
            Assert.Equal(0u, Type4);
            Assert.True(Reader.HasInlineData("/sym"));
            Assert.True(Reader.TryGetFragInfo("/sym", out _, out uint TypeSym, out uint PageSym));
            Assert.Equal(0u, TypeSym); // inline BMTR_FS_DATA
            Assert.Equal(0u, PageSym);
            Assert.False(Reader.HasInlineData("/longlink"));
            Assert.True(Reader.TryGetFragInfo("/longlink", out _, out uint TypeLong, out uint PageLong));
            Assert.Equal(1u, TypeLong); // 300 bytes > 256 -> 1 KiB frag
            Assert.Equal(0u, PageLong);
            Assert.True(Reader.IsComplete);

            // Dense mode ignores ranges and frag tails.
            var DenseWriter = new AdvfsWriter
            {
                FilesetName = "densefs",
                VolumeSize = 4 * 1024 * 1024,
                FragTails = false,
                SparseFiles = SparsePolicy.Dense
            };
            Assert.True(DenseWriter.CheckFilesystem(Fs));
            DenseWriter.WriteFs(Fs);
            var DenseReader = new AdvfsReader(DenseWriter.RawStream);
            Assert.Equal(SparseMulti, DenseReader.Read("/sparse_multi.bin"));
            Assert.Equal(GenZeros, DenseReader.Read("/genzeros.bin"));
            Assert.Equal(FragSmall, DenseReader.Read("/fragsmall.txt"));
            Assert.Equal(FragPartial, DenseReader.Read("/fragpartial.bin"));
            var DenseRoot = DenseReader.ReadDir("/");
            Assert.Empty(DenseRoot.Single(E => E.ShortName == "sparse_multi.bin").FileRanges);
            Assert.Empty(DenseRoot.Single(E => E.ShortName == "genzeros.bin").FileRanges);
            Assert.True(DenseReader.TryGetFragInfo("/fragsmall.txt", out _, out uint DenseFrag, out _));
            Assert.Equal(0u, DenseFrag);
            Assert.True(DenseReader.IsComplete);

            // Plugin options and validation.
            var Plugin = new AdvfsFilesystemPlugin();
            Fs.SetFilesystemOption("advfs", "name", "OPTFS");
            Fs.SetFilesystemOption("advfs", "size", "4m");
            Fs.SetFilesystemOption("advfs", "version", "4");
            Fs.SetFilesystemOption("advfs", "sparse-files", "true");
            Fs.SetFilesystemOption("advfs", "frag-tails", "true");
            Assert.True(Plugin.CheckFilesystem(Fs));
            var PWriter = Plugin.GetFilesystemWriter(Fs);
            PWriter.WriteFs(Fs);
            var PReader = new AdvfsReader(PWriter.RawStream);
            Assert.Equal(SparseMulti, PReader.Read("/sparse_multi.bin"));
            Assert.True(PReader.TryGetFragInfo("/fragpartial.bin", out _, out uint PType, out uint PPage));
            Assert.Equal(4u, PType);
            Assert.Equal(1u, PPage);
            Assert.True(Plugin.TryApplyOption(Fs, "advfs.sparse-files", "auto", out _));
            Assert.True(Plugin.TryApplyOption(Fs, "advfs.sparse-files", "false", out _));
            Assert.False(Plugin.TryApplyOption(Fs, "advfs.sparse-files", "bad", out _));
            Assert.True(Plugin.TryApplyOption(Fs, "advfs.frag-tails", "false", out _));
            Assert.False(Plugin.TryApplyOption(Fs, "advfs.frag-tails", "maybe", out _));
        }

        [Fact]
        public void Advfs_Writer_InlineHardlinksSpecial()
        {
            var Stamp = new DateTime(2025, 2, 3, 4, 5, 6, DateTimeKind.Utc);
            byte[] Pattern(int Len, int Seed)
            {
                var B = new byte[Len];
                for (int I = 0; I < Len; I++)
                    B[I] = (byte)((I * 29 + Seed) & 0xFF);
                return B;
            }
            var In50 = Pattern(50, 1);
            var In88 = Pattern(88, 2);
            var In89 = Pattern(89, 3);
            var In256 = Pattern(256, 4);
            var In257 = Pattern(257, 5);
            var Linked = Pattern(500, 6);

            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Modified = Stamp;
            Fs.Fs.Root.Items.Add(new FFile("in50.txt", 111, 222, 0x1A4, In50) { Modified = Stamp });
            Fs.Fs.Root.Items.Add(new FFile("in88.bin", 0, 0, 0x1A4, In88) { Modified = Stamp });
            Fs.Fs.Root.Items.Add(new FFile("in89.bin", 0, 0, 0x1A4, In89) { Modified = Stamp });
            Fs.Fs.Root.Items.Add(new FFile("in256.bin", 0, 0, 0x1A4, In256) { Modified = Stamp });
            Fs.Fs.Root.Items.Add(new FFile("in257.bin", 0, 0, 0x1A4, In257) { Modified = Stamp });
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.SymLink("inlink", 0, 0, 0x1FF, "in50.txt") { Modified = Stamp });
            Fs.Fs.Root.Items.Add(new FFile("linkA.bin", 333, 444, 0x1A4, Linked)
            {
                HardlinkId = 0x1234,
                Modified = Stamp
            });
            var LinksDir = new FDir("links", 0, 0, 0x1ED) { Modified = Stamp };
            LinksDir.Items.Add(new NyaFs.Filesystem.Universal.Items.Char("tty", 0, 0, 0x1A4)
            {
                Major = 1,
                Minor = 3,
                Modified = Stamp
            });
            LinksDir.Items.Add(new NyaFs.Filesystem.Universal.Items.Block("disk", 0, 0, 0x180)
            {
                Major = 8,
                Minor = 1,
                Modified = Stamp
            });
            LinksDir.Items.Add(new FFile("linkB.bin", 333, 444, 0x1A4, Linked)
            {
                HardlinkId = 0x1234,
                Modified = Stamp
            });
            Fs.Fs.Root.Items.Add(LinksDir);
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Fifo("pipe", 0, 0, 0x1A4) { Modified = Stamp });
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Socket("sock", 0, 0, 0x1FF) { Modified = Stamp });

            foreach (int Ver in new[] { 4, 3 })
            {
                var Writer = new AdvfsWriter
                {
                    FilesetName = "richv" + Ver,
                    VolumeSize = 4 * 1024 * 1024,
                    OdsVersion = Ver,
                    InlineData = true,
                    FragTails = true
                };
                Assert.True(Writer.CheckFilesystem(Fs));
                Writer.WriteFs(Fs);
                var Reader = new AdvfsReader(Writer.RawStream);
                Assert.True(Reader.IsComplete);
                Assert.Equal(Ver, Reader.OdsVersion);
                Assert.Equal("richv" + Ver, Reader.FilesetName);

                // Inline BMTR_FS_DATA for 1..256 bytes (primary mcell <=88, extra chain cell 89..256).
                Assert.Equal(In50, Reader.Read("/in50.txt"));
                Assert.Equal(In88, Reader.Read("/in88.bin"));
                Assert.Equal(In89, Reader.Read("/in89.bin"));
                Assert.Equal(In256, Reader.Read("/in256.bin"));
                Assert.True(Reader.HasInlineData("/in50.txt"));
                Assert.True(Reader.HasInlineData("/in88.bin"));
                Assert.True(Reader.HasInlineData("/in89.bin"));
                Assert.True(Reader.HasInlineData("/in256.bin"));
                Assert.True(Reader.HasInlineData("/inlink"));
                Assert.Equal("in50.txt", Reader.ReadLink("/inlink"));
                Assert.False(Reader.HasInlineData("/in257.bin"));
                Assert.Equal(In257, Reader.Read("/in257.bin"));
                Assert.True(Reader.TryGetFragInfo("/in257.bin", out _, out uint T257, out uint P257));
                Assert.Equal(1u, T257);
                Assert.Equal(0u, P257);

                // Hardlink identity: same tag, nlink=2, one canonical content.
                var Root = Reader.ReadDir("/");
                var A = Root.Single(E => E.ShortName == "linkA.bin");
                var BEntry = Reader.ReadDir("/links").Single(E => E.ShortName == "linkB.bin");
                Assert.Equal(FilesystemItemType.File, A.NodeType);
                Assert.True(A.InodeId.HasValue);
                Assert.Equal(A.InodeId.Value, BEntry.InodeId.Value);
                Assert.Equal(2u, A.LinkCount);
                Assert.Equal(2u, BEntry.LinkCount);
                Assert.Equal(333u, A.User);
                Assert.Equal(444u, A.Group);
                Assert.Equal(Linked, Reader.Read("/linkA.bin"));
                Assert.Equal(Linked, Reader.Read("/links/linkB.bin"));

                // Special nodes and rdev.
                var LinkEntries = Reader.ReadDir("/links");
                var Tty = LinkEntries.Single(E => E.ShortName == "tty");
                var Disk = LinkEntries.Single(E => E.ShortName == "disk");
                var Pipe = Root.Single(E => E.ShortName == "pipe");
                var Sock = Root.Single(E => E.ShortName == "sock");
                Assert.Equal(FilesystemItemType.Character, Tty.NodeType);
                Assert.Equal(0x1A4u, Tty.Mode);
                Assert.Equal(FilesystemItemType.Block, Disk.NodeType);
                Assert.Equal(0x180u, Disk.Mode);
                Assert.Equal(FilesystemItemType.Fifo, Pipe.NodeType);
                Assert.Equal(0x1A4u, Pipe.Mode);
                Assert.Equal(FilesystemItemType.Socket, Sock.NodeType);
                Assert.Equal(0x1FFu, Sock.Mode);
                var DevTty = Reader.ReadDevice("/links/tty");
                var DevDisk = Reader.ReadDevice("/links/disk");
                Assert.NotNull(DevTty);
                Assert.Equal(1u, DevTty.Major);
                Assert.Equal(3u, DevTty.Minor);
                Assert.NotNull(DevDisk);
                Assert.Equal(8u, DevDisk.Major);
                Assert.Equal(1u, DevDisk.Minor);
                Assert.Null(Reader.ReadDevice("/pipe"));
                Assert.Null(Reader.ReadDevice("/sock"));
                Assert.Null(Reader.ReadDevice("/in50.txt"));
            }

            // Inline disabled: small files and symlinks fall back to frag tails.
            var NoInline = new AdvfsWriter
            {
                FilesetName = "noinline",
                VolumeSize = 4 * 1024 * 1024,
                InlineData = false,
                FragTails = true
            };
            Assert.True(NoInline.CheckFilesystem(Fs));
            NoInline.WriteFs(Fs);
            var NoInlineReader = new AdvfsReader(NoInline.RawStream);
            Assert.False(NoInlineReader.HasInlineData("/in50.txt"));
            Assert.Equal(In50, NoInlineReader.Read("/in50.txt"));
            Assert.True(NoInlineReader.TryGetFragInfo("/in50.txt", out _, out uint NT, out _));
            Assert.Equal(1u, NT);
            Assert.Equal("in50.txt", NoInlineReader.ReadLink("/inlink"));

            var Plugin = new AdvfsFilesystemPlugin();
            Fs.SetFilesystemOption("advfs", "name", "PLUGINLINE");
            Fs.SetFilesystemOption("advfs", "size", "4m");
            Fs.SetFilesystemOption("advfs", "inline-data", "false");
            Assert.True(Plugin.TryApplyOption(Fs, "advfs.inline-data", "false", out _));
            Assert.True(Plugin.TryApplyOption(Fs, "advfs.inline-data", "true", out _));
            Assert.False(Plugin.TryApplyOption(Fs, "advfs.inline-data", "maybe", out _));
            Fs.SetFilesystemOption("advfs", "inline-data", "false");
            Assert.True(Plugin.CheckFilesystem(Fs));
            var PWriter = Plugin.GetFilesystemWriter(Fs);
            PWriter.WriteFs(Fs);
            var PReader = new AdvfsReader(PWriter.RawStream);
            Assert.False(PReader.HasInlineData("/in50.txt"));
            Assert.Equal(In50, PReader.Read("/in50.txt"));
            Assert.Equal(Linked, PReader.Read("/links/linkB.bin"));
            Assert.Equal(1u, PReader.ReadDevice("/links/tty").Major);
        }

        [Fact]
        public void Advfs_Writer_OptionsAndRejects()
        {
            var Plugin = new AdvfsFilesystemPlugin();
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("ok.txt", 0, 0, 0x1A4, new byte[] { 1, 2, 3 }));
            Fs.SetFilesystemOption("advfs", "name", "VALID");
            Fs.SetFilesystemOption("advfs", "size", "auto");
            Assert.True(Plugin.CheckFilesystem(Fs));
            Assert.True(Plugin.TryApplyOption(Fs, "advfs.name", "A_B-1", out _));
            Assert.True(Plugin.TryApplyOption(Fs, "advfs.size", "2m", out _));
            Assert.True(Plugin.TryApplyOption(Fs, "advfs.size", "auto", out _));
            Assert.False(Plugin.TryApplyOption(Fs, "advfs.name", "BAD/NAME", out _));
            Assert.False(Plugin.TryApplyOption(Fs, "advfs.name", new string('A', 32), out _));
            Assert.False(Plugin.TryApplyOption(Fs, "advfs.size", "12345", out _));
            Assert.False(Plugin.TryApplyOption(Fs, "advfs.size", "not-a-size", out _));

            // Duplicate name rejected.
            var Dup = new LinuxFilesystem();
            Dup.Fs.Root.Mode = 0x1ED;
            Dup.Fs.Root.Items.Add(new FFile("same", 0, 0, 0x1A4, new byte[] { 1 }));
            Dup.Fs.Root.Items.Add(new FFile("same", 0, 0, 0x1A4, new byte[] { 2 }));
            Assert.False(Plugin.CheckFilesystem(Dup));

            // Unsupported node type and too-small explicit volume rejected.
            var Bad = new LinuxFilesystem();
            Bad.Fs.Root.Mode = 0x1ED;
            Bad.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Char("baddev", 0, 0, 0x1A4)
            {
                Major = 0x1000000,
                Minor = 0
            });
            Assert.False(Plugin.CheckFilesystem(Bad));
            var BadMinor = new LinuxFilesystem();
            BadMinor.Fs.Root.Mode = 0x1ED;
            BadMinor.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Block("badblk", 0, 0, 0x1A4)
            {
                Major = 1,
                Minor = 256
            });
            Assert.False(Plugin.CheckFilesystem(BadMinor));
            var TooSmall = new LinuxFilesystem();
            TooSmall.Fs.Root.Mode = 0x1ED;
            TooSmall.Fs.Root.Items.Add(new FFile("a", 0, 0, 0x1A4, new byte[1]));
            var SmallWriter = new AdvfsWriter { VolumeSize = 1024 * 1024 };
            Assert.False(SmallWriter.CheckFilesystem(TooSmall));
            Assert.Throws<InvalidOperationException>(() => SmallWriter.WriteFs(TooSmall));

            // Long name (>255 UTF-8 bytes) rejected.
            var LongName = new LinuxFilesystem();
            LongName.Fs.Root.Mode = 0x1ED;
            LongName.Fs.Root.Items.Add(new FFile(new string('x', 256), 0, 0, 0x1A4, new byte[] { 1 }));
            Assert.False(Plugin.CheckFilesystem(LongName));
        }

        [Fact]
        public void Advfs_Writer_V3RoundTrip()
        {
            var Big = new byte[10000];
            for (int I = 0; I < Big.Length; I++)
                Big[I] = (byte)((I * 17 + 11) & 0xFF);
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Modified = new DateTime(2024, 3, 4, 5, 6, 7, DateTimeKind.Utc);
            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 10, 20, 0x1A4,
                Encoding.ASCII.GetBytes("v3 hello")) { Modified = Fs.Fs.Root.Modified });
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x180, Big) { Modified = Fs.Fs.Root.Modified });
            Fs.Fs.Root.Items.Add(new FFile("empty.bin", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.SymLink("sym", 0, 0, 0x1FF, "hello.txt"));
            var Sub = new FDir("sub", 0, 0, 0x1ED);
            Sub.Items.Add(new FFile("nested.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("nested v3")));
            Fs.Fs.Root.Items.Add(Sub);

            var Plugin = new AdvfsFilesystemPlugin();
            Fs.SetFilesystemOption("advfs", "name", "V3VOL");
            Fs.SetFilesystemOption("advfs", "size", "4m");
            Fs.SetFilesystemOption("advfs", "version", "3");
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.Equal(4 * 1024 * 1024, Image.Length);
            Assert.True(AdvfsReader.IsAdvfs(Image));

            var Reader = new AdvfsReader(Image);
            Assert.True(Reader.IsComplete);
            Assert.Equal(3, Reader.OdsVersion);
            Assert.Equal("V3VOL", Reader.FilesetName);
            var Root = Reader.ReadDir("/");
            Assert.Equal(new[] { "big.bin", "empty.bin", "hello.txt", "sub", "sym" },
                Root.Select(E => E.ShortName).OrderBy(N => N, StringComparer.Ordinal).ToArray());
            Assert.Equal(10u, Root.Single(E => E.ShortName == "hello.txt").User);
            Assert.Equal(20u, Root.Single(E => E.ShortName == "hello.txt").Group);
            Assert.Equal("v3 hello", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Equal(Big, Reader.Read("/big.bin"));
            Assert.Empty(Reader.Read("/empty.bin"));
            Assert.Equal("hello.txt", Reader.ReadLink("/sym"));
            Assert.Equal("nested v3", Encoding.ASCII.GetString(Reader.Read("/sub/nested.txt")));
            Assert.True(Reader.IsComplete);

            // Plugin import of v3 generated image.
            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(Big, ((FFile)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "big.bin")).Content);

            Assert.True(Plugin.TryApplyOption(Fs, "advfs.version", "4", out _));
            Assert.True(Plugin.TryApplyOption(Fs, "advfs.version", "3", out _));
            Assert.False(Plugin.TryApplyOption(Fs, "advfs.version", "2", out _));
            Assert.False(Plugin.TryApplyOption(Fs, "advfs.version", "5", out _));
            var BadWriter = new AdvfsWriter { OdsVersion = 5, VolumeSize = 4 * 1024 * 1024 };
            Assert.False(BadWriter.CheckFilesystem(Fs));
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
