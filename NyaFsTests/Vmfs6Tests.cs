using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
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
    public class Vmfs6Tests
    {
        private const int MIB = 1 << 20;
        private static readonly DateTime FixedTime =
            new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        private sealed class PartialStore : IRandomAccessStore
        {
            public sealed class Range
            {
                public long Offset;
                public long Length;
                public long PartOffset;
            }

            private readonly byte[] Parts;
            private readonly List<Range> Ranges;
            public long Length { get; }
            public long UncapturedReads { get; private set; }

            public PartialStore(long Size, byte[] Parts, List<Range> Ranges)
            {
                Length = Size;
                this.Parts = Parts;
                this.Ranges = Ranges;
            }

            public void Read(long Offset, byte[] Buffer, int BufferOffset, int Count)
            {
                if (Offset < 0 || Count < 0 || Offset + Count > Length)
                    throw new ArgumentOutOfRangeException(nameof(Offset));
                Array.Clear(Buffer, BufferOffset, Count);
                long End = Offset + Count;
                bool Covered = false;
                foreach (Range R in Ranges)
                {
                    long A = Math.Max(Offset, R.Offset);
                    long B = Math.Min(End, R.Offset + R.Length);
                    if (B <= A)
                        continue;
                    Covered = true;
                    int Src = (int)(R.PartOffset + (A - R.Offset));
                    int Dst = BufferOffset + (int)(A - Offset);
                    System.Buffer.BlockCopy(Parts, Src, Buffer, Dst, (int)(B - A));
                }
                if (!Covered)
                    UncapturedReads++;
            }

            public void Write(long Offset, byte[] Buffer, int BufferOffset, int Count) =>
                throw new NotSupportedException();
            public void Dispose() { }
        }

        private static Tuple<long, byte[], List<PartialStore.Range>> LoadFixture(string Prefix)
        {
            string Dir = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "vmfs6");
            string PartsPath = System.IO.Path.Combine(Dir, Prefix + ".parts.gz");
            string RangesPath = System.IO.Path.Combine(Dir, Prefix + ".ranges");
            Assert.True(System.IO.File.Exists(PartsPath), "Missing fixture " + PartsPath);
            byte[] Parts;
            using (var Stream = System.IO.File.OpenRead(PartsPath))
            using (var Gz = new GZipStream(Stream, CompressionMode.Decompress))
            using (var Out = new MemoryStream())
            {
                Gz.CopyTo(Out);
                Parts = Out.ToArray();
            }
            string[] Lines = System.IO.File.ReadAllLines(RangesPath);
            long Size = Int64.Parse(Lines[0].Substring("size ".Length));
            var Ranges = new List<PartialStore.Range>();
            long PartOff = 0;
            foreach (string Line in Lines.Skip(1))
            {
                string[] P = Line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                long Off = Int64.Parse(P[0]);
                long Len = Int64.Parse(P[1]);
                Ranges.Add(new PartialStore.Range { Offset = Off, Length = Len, PartOffset = PartOff });
                PartOff += Len;
            }
            Assert.Equal(Parts.Length, PartOff);
            return Tuple.Create(Size, Parts, Ranges);
        }

        private static readonly Lazy<Tuple<long, byte[], List<PartialStore.Range>>> Fixture =
            new Lazy<Tuple<long, byte[], List<PartialStore.Range>>>(() => LoadFixture("fixture-pb2-v1"));
        private static readonly Lazy<Tuple<long, byte[], List<PartialStore.Range>>> Synthetic =
            new Lazy<Tuple<long, byte[], List<PartialStore.Range>>>(() => LoadFixture("synthetic-fixture"));

        private static PartialStore NewStore(byte[] Parts = null,
            Lazy<Tuple<long, byte[], List<PartialStore.Range>>> Which = null)
        {
            var F = (Which ?? Fixture).Value;
            return new PartialStore(F.Item1, Parts ?? F.Item2, F.Item3);
        }

        private static byte[] RepeatHash(string Text)
        {
            byte[] Hash = SHA256.HashData(Encoding.UTF8.GetBytes(Text));
            byte[] Result = new byte[8192];
            for (int I = 0; I < Result.Length; I += 32)
                Buffer.BlockCopy(Hash, 0, Result, I, 32);
            return Result;
        }

        private static byte[] Pattern(int Length, int Mul, int Add) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * Mul + Add) & 255)).ToArray();

        private static void AssertSegment(byte[] Data, int Offset, int Length, byte Value)
        {
            for (int I = 0; I < Length; I++)
                Assert.Equal(Value, Data[Offset + I]);
        }

        private static int PartIndexFor(List<PartialStore.Range> Ranges, long DiskOffset)
        {
            foreach (var R in Ranges)
                if (DiskOffset >= R.Offset && DiskOffset < R.Offset + R.Length)
                    return (int)(R.PartOffset + (DiskOffset - R.Offset));
            return -1;
        }

        private static void Patch(byte[] Parts, long DiskOffset, int Relative, params byte[] Values)
        {
            int At = PartIndexFor(Synthetic.Value.Item3, DiskOffset + Relative);
            Assert.True(At >= 0, $"synthetic fixture does not capture disk offset 0x{DiskOffset + Relative:x}");
            Assert.True(At + Values.Length <= Parts.Length);
            for (int I = 0; I < Values.Length; I++)
                Parts[At + I] = Values[I];
        }

        private static byte[] SyntheticParts() => (byte[])Synthetic.Value.Item2.Clone();

        private const long SyntheticVolumeToDisk = 0x100000 + 0x1100000;
        private const long SyntheticFsDescriptor = SyntheticVolumeToDisk + 0x200000;
        private const long SyntheticLvmHeader = 0x100000 + 0x100000;
        private const long SyntheticVolumeDescriptor = SyntheticLvmHeader + 0x1000;
        private const long SyntheticRootDescriptor = SyntheticVolumeToDisk + 0x720000;

        [Fact]
        public void Reader_ReadsOpenVmfsPb2PointerBlockFixture()
        {
            var Store = NewStore();
            var Image = new ImageData(Store);
            Assert.True(Vmfs6Reader.IsVmfs6(Image));
            Assert.False(Vmfs6Reader.IsVmfs6(new ImageData(new byte[4096])));

            var Plugin = new Vmfs6FilesystemPlugin();
            Assert.Equal("vmfs6", Plugin.Format);
            Assert.True(Plugin.SupportRead);
            Assert.False(Plugin.SupportWrite);
            Assert.Contains("vmware-vmfs6", Plugin.Aliases);
            Assert.True(Plugin.DetectFilesystem(Image));
            Assert.False(string.IsNullOrWhiteSpace(Plugin.Description));

            var R = new Vmfs6Reader(Image);
            Assert.True(R.IsComplete);
            Assert.Equal("f2", R.Label);
            Assert.Equal("6.82", R.Version);
            Assert.Equal(274609471488L, R.Capacity);
            Assert.NotEqual("", R.Uuid);
            Assert.True(R.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0u, U);
            Assert.Equal(0u, G);
            Assert.Equal(0x3EDu, M);
            Assert.Equal("vmfs6:4", R.GetDirectoryIdentity("/"));

            var Root = R.ReadDir("/");
            Assert.Contains(Root, E => E.ShortName == "pb2");
            Assert.Equal(449, R.ReadDir("/pb2").Length);
            Assert.Equal(600, R.ReadDir("pb2/r000").Length);
            Assert.Equal(508, R.ReadDir("pb2/r447").Length);

            foreach (var P in new[] { (0, 0), (30, 100), (445, 0), (445, 400), (447, 0), (447, 250), (447, 506), (448, 1) })
            {
                string Path = $"pb2/r{P.Item1:D3}/f{P.Item2:D3}";
                byte[] Content = R.Read(Path);
                Assert.NotNull(Content);
                Assert.Equal(8192, Content.Length);
                Assert.Equal(RepeatHash($"openvmfs-pb2-{P.Item1}-{P.Item2}"), Content);
            }
            Assert.Null(R.Read("pb2/r000/f999"));
            Assert.Null(R.Read("pb2"));
            Assert.Null(R.Read("missing"));

            var Big = R.ReadDir("pb2/r447").SingleOrDefault(E => E.ShortName == "big");
            Assert.NotNull(Big);
            Assert.Equal(400u << 20, Big.Size);
        }

        [Fact]
        public void Reader_OpensBarePartitionWindow()
        {
            var F = Fixture.Value;
            var Full = NewStore();
            long PartStart = 0x100000;
            var Image = new ImageData(Full).Window(PartStart, Full.Length - PartStart);
            Assert.True(Vmfs6Reader.IsVmfs6(Image));
            var R = new Vmfs6Reader(Image);
            Assert.True(R.IsComplete);
            Assert.Equal("f2", R.Label);
            Assert.Equal(0L, R.PartitionOffset);
            Assert.Equal(449, R.ReadDir("/pb2").Length);
            Assert.Equal(RepeatHash("openvmfs-pb2-0-0"), R.Read("pb2/r000/f000"));
        }

        [Fact]
        public void Reader_HandlesDamagedStructures()
        {
            var F = Fixture.Value;
            Assert.Throws<InvalidOperationException>(() => new Vmfs6Reader(new byte[4096]));

            // Corrupt LVM magic at disk offset partition 0x100000 + header 0x100000.
            byte[] BadLvm = (byte[])F.Item2.Clone();
            int At = PartIndexFor(F.Item3, 0x200000);
            Assert.True(At >= 0);
            BadLvm[At] = 0;
            Assert.False(Vmfs6Reader.IsVmfs6(new ImageData(NewStore(BadLvm))));
            Assert.Throws<InvalidOperationException>(() => new Vmfs6Reader(new ImageData(NewStore(BadLvm))));

            // Corrupt filesystem descriptor magic at disk offset 0x100000 + 0x1100000 + 0x200000.
            byte[] BadFs = (byte[])F.Item2.Clone();
            At = PartIndexFor(F.Item3, 0x1400000);
            Assert.True(At >= 0);
            BadFs[At] = 0;
            Assert.True(Vmfs6Reader.IsVmfs6(new ImageData(NewStore(BadFs))));
            Assert.Throws<InvalidOperationException>(() => new Vmfs6Reader(new ImageData(NewStore(BadFs))));

            // Corrupt root descriptor lock type at volume 0x720000.
            byte[] BadRoot = (byte[])F.Item2.Clone();
            At = PartIndexFor(F.Item3, 0x100000 + 0x1100000 + 0x720000);
            Assert.True(At >= 0);
            BadRoot[At] = 0;
            Assert.Throws<InvalidOperationException>(() => new Vmfs6Reader(new ImageData(NewStore(BadRoot))));

            // Corrupt root directory header version (root content at volume 0x800000).
            byte[] BadDir = (byte[])F.Item2.Clone();
            At = PartIndexFor(F.Item3, 0x100000 + 0x1100000 + 0x800000);
            if (At >= 0)
            {
                BadDir[At] = 0;
                var R = new Vmfs6Reader(new ImageData(NewStore(BadDir)));
                Assert.Empty(R.ReadDir("/"));
                Assert.False(R.IsComplete);
            }
        }

        [Fact]
        public void Reader_ReadsSyntheticFixtureAllBlockMapModesAndMetadata()
        {
            var Image = new ImageData(NewStore(null, Synthetic));
            Assert.True(Vmfs6Reader.IsVmfs6(Image));
            var R = new Vmfs6Reader(Image);
            Assert.True(R.IsComplete);
            Assert.Equal("VMFS6TEST", R.Label);
            Assert.Equal("6.82", R.Version);
            Assert.Equal(1073741824L, R.Capacity);
            Assert.Equal(0x100000L, R.PartitionOffset);
            Assert.Equal(0u, R.ActiveHeartbeats);
            Assert.Equal(new Vmfs6UuidValue(0x13121110, 0x17161514, 0x1918, "1a1b1c1d1e1f").Text, R.Uuid);
            Assert.True(R.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0u, U);
            Assert.Equal(0u, G);
            Assert.Equal(0x1EDu, M);
            Assert.Equal("vmfs6:4", R.GetDirectoryIdentity("/"));
            Assert.NotEqual("vmfs6:4", R.GetDirectoryIdentity("/files"));
            Assert.Null(R.GetDirectoryIdentity("/files/hello.txt"));

            var Root = R.ReadDir("/");
            Assert.Equal(new[] { "files", "many", "hard1.txt", "hard2.txt" },
                Root.Select(E => E.ShortName).ToArray());
            Assert.Equal(12, R.ReadDir("/files").Length);
            Assert.Equal(20, R.ReadDir("/many").Length);
            Assert.Equal(new[] { "leaf.txt" }, R.ReadDir("/files/deep").Select(E => E.ShortName).ToArray());

            var Files = R.ReadDir("/files");
            var Resident = Files.Single(E => E.ShortName == "resident.txt");
            Assert.Equal("hello from resident\n", Encoding.ASCII.GetString(R.Read("files/resident.txt")));
            Assert.Equal(0x1A0u, Resident.Mode);
            Assert.Equal(100u, Resident.User);
            Assert.Equal(200u, Resident.Group);
            Assert.Equal(FixedTime, Resident.Modified);
            Assert.Empty(R.Read("files/empty.bin"));
            Assert.Equal(Pattern(3000, 37, 11), R.Read("files/hello.txt"));
            Assert.Equal(0x1A4u, Files.Single(E => E.ShortName == "hello.txt").Mode);
            Assert.Equal(Pattern(100000, 13, 7), R.Read("files/sub.bin"));
            byte[] Sparse = R.Read("files/sparse.bin");
            Assert.Equal(131072, Sparse.Length);
            Assert.Equal(Pattern(65536, 7, 3), Sparse.Take(65536).ToArray());
            AssertSegment(Sparse, 65536, 65536, 0);

            byte[] Lazy = R.Read("files/lazy.bin");
            Assert.Equal(2 * MIB, Lazy.Length);
            AssertSegment(Lazy, 0, MIB, 0);
            Assert.Equal(Pattern(MIB, 5, 1), Lazy.Skip(MIB).ToArray());

            byte[] Indirect = R.Read("files/indirect.bin");
            Assert.Equal(3 * MIB, Indirect.Length);
            AssertSegment(Indirect, 0, MIB, 0xB9);
            AssertSegment(Indirect, MIB, MIB, 0x73);
            AssertSegment(Indirect, 2 * MIB, MIB, 0x2D);
            Assert.Equal(Pattern(MIB, 19, 5), R.Read("files/double.bin"));
            Assert.Equal(Pattern(MIB, 23, 9), R.Read("files/pb2.bin"));
            Assert.Equal(Pattern(2 * MIB, 29, 13), R.Read("files/lfb.bin"));

            var Link = Files.Single(E => E.ShortName == "link");
            Assert.Equal(FilesystemItemType.SymLink, Link.NodeType);
            Assert.Equal("resident.txt", R.ReadLink("files/link"));
            Assert.Null(R.Read("files/link"));
            Assert.Equal("deep leaf\n", Encoding.ASCII.GetString(R.Read("files/deep/leaf.txt")));
            Assert.Null(R.Read("files/deep/missing"));
            Assert.Empty(R.ReadDir("/files/deep/missing"));

            for (int I = 0; I < 20; I++)
                Assert.Equal($"many-{I:D2}\n", Encoding.ASCII.GetString(R.Read($"many/f{I:D2}.txt")));
            Assert.Null(R.Read("many/f20.txt"));

            var Hard1 = Root.Single(E => E.ShortName == "hard1.txt");
            var Hard2 = Root.Single(E => E.ShortName == "hard2.txt");
            Assert.Equal(Hard1.InodeId, Hard2.InodeId);
            Assert.Equal(2u, Hard1.LinkCount);
            Assert.Equal(2u, Hard2.LinkCount);
            Assert.Equal("hard link\n", Encoding.ASCII.GetString(R.Read("hard1.txt")));
            Assert.Equal("hard link\n", Encoding.ASCII.GetString(R.Read("hard2.txt")));

            Assert.True(R.IsComplete);
            var Imported = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            new Vmfs6FilesystemPlugin().GetFilesystemReader(Image).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(Pattern(2 * MIB, 29, 13),
                ((NyaFs.Filesystem.Universal.Items.File)Imported.Fs.GetElement("/files/lfb.bin")).Content);
            Assert.Equal(Pattern(MIB, 19, 5),
                ((NyaFs.Filesystem.Universal.Items.File)Imported.Fs.GetElement("/files/double.bin")).Content);
            Assert.Equal("resident.txt",
                ((NyaFs.Filesystem.Universal.Items.SymLink)Imported.Fs.GetElement("/files/link")).Target);
            var IH1 = Imported.Fs.GetElement("/hard1.txt");
            var IH2 = Imported.Fs.GetElement("/hard2.txt");
            Assert.NotNull(IH1.HardlinkId);
            Assert.Equal(IH1.HardlinkId, IH2.HardlinkId);
        }

        private sealed class Vmfs6UuidValue
        {
            public readonly string Text;
            public Vmfs6UuidValue(uint Seconds, uint Fraction, ushort Rand, string Tail)
            {
                Text = Seconds.ToString("x8") + "-" + Fraction.ToString("x8") + "-" +
                    Rand.ToString("x4") + "-" + Tail;
            }
        }

        [Fact]
        public void Reader_RejectsUnsupportedFilesystemVariants()
        {
            Assert.Throws<InvalidOperationException>(() => new Vmfs6Reader((byte[])null));
            Assert.Throws<InvalidOperationException>(() => new Vmfs6Reader(new byte[4096]));
            Assert.False(Vmfs6Reader.IsVmfs6(null));
            Assert.False(Vmfs6Reader.IsVmfs6(new ImageData(new byte[4096])));

            // VMFS-L magic 0x2FABF15F is explicitly rejected.
            byte[] VmfsL = SyntheticParts();
            Patch(VmfsL, SyntheticFsDescriptor, 0, 0x5F, 0xF1, 0xAB, 0x2F);
            Assert.True(Vmfs6Reader.IsVmfs6(new ImageData(NewStore(VmfsL, Synthetic))));
            var Ex = Assert.Throws<InvalidOperationException>(() =>
                new Vmfs6Reader(new ImageData(NewStore(VmfsL, Synthetic))));
            Assert.Contains("VMFS-L", Ex.Message);

            // Only major 24 / minor 82 is accepted.
            byte[] BadMinor = SyntheticParts();
            Patch(BadMinor, SyntheticFsDescriptor, 8, 81);
            Ex = Assert.Throws<InvalidOperationException>(() =>
                new Vmfs6Reader(new ImageData(NewStore(BadMinor, Synthetic))));
            Assert.Contains("24.81", Ex.Message);

            byte[] BadMajor = SyntheticParts();
            Patch(BadMajor, SyntheticFsDescriptor, 4, 23, 0, 0, 0);
            Assert.Throws<InvalidOperationException>(() =>
                new Vmfs6Reader(new ImageData(NewStore(BadMajor, Synthetic))));

            // Geometry fields: pointer block shift and small block address bits.
            byte[] BadPointerShift = SyntheticParts();
            Patch(BadPointerShift, SyntheticFsDescriptor, 0x13E, 17, 0);
            Assert.Throws<InvalidOperationException>(() =>
                new Vmfs6Reader(new ImageData(NewStore(BadPointerShift, Synthetic))));

            byte[] BadBits = SyntheticParts();
            Patch(BadBits, SyntheticFsDescriptor, 0x140, 43, 0);
            Assert.Throws<InvalidOperationException>(() =>
                new Vmfs6Reader(new ImageData(NewStore(BadBits, Synthetic))));

            // Geometry mismatch in LVM descriptor (physical sector size, alignment).
            byte[] BadVolume = SyntheticParts();
            Patch(BadVolume, SyntheticVolumeDescriptor, 0x10, 2, 0, 0, 0);
            Ex = Assert.Throws<InvalidOperationException>(() =>
                new Vmfs6Reader(new ImageData(NewStore(BadVolume, Synthetic))));
            Assert.Contains("state", Ex.Message);

            byte[] MultiDevice = SyntheticParts();
            Patch(MultiDevice, SyntheticVolumeDescriptor, 0x90, 2, 0, 0, 0);
            Ex = Assert.Throws<InvalidOperationException>(() =>
                new Vmfs6Reader(new ImageData(NewStore(MultiDevice, Synthetic))));
            Assert.Contains("multi-device", Ex.Message);

            byte[] BadLvmFlags = SyntheticParts();
            Patch(BadLvmFlags, SyntheticLvmHeader, 0xD2, 1, 0, 0, 0);
            Assert.Throws<InvalidOperationException>(() =>
                new Vmfs6Reader(new ImageData(NewStore(BadLvmFlags, Synthetic))));

            byte[] BadExtent = SyntheticParts();
            Patch(BadExtent, SyntheticLvmHeader, 0xCA, 0, 2, 0, 0);
            Assert.Throws<InvalidOperationException>(() =>
                new Vmfs6Reader(new ImageData(NewStore(BadExtent, Synthetic))));

            // Second pointer block descriptor is missing/corrupt -> open fails.
            byte[] BadPb2 = SyntheticParts();
            Patch(BadPb2, SyntheticVolumeToDisk + 0x72C000, 0x1000 + 0x64, 0, 0, 0, 0);
            Assert.Throws<InvalidOperationException>(() =>
                new Vmfs6Reader(new ImageData(NewStore(BadPb2, Synthetic))));

            // Copy-on-write block count is rejected in descriptors.
            byte[] BadCow = SyntheticParts();
            Patch(BadCow, SyntheticRootDescriptor, 0x1000 + 0x4C, 1, 0, 0, 0);
            Ex = Assert.Throws<InvalidOperationException>(() =>
                new Vmfs6Reader(new ImageData(NewStore(BadCow, Synthetic))));
            Assert.Contains("copy-on-write", Ex.Message);
        }

        [Fact]
        public void Reader_MarksIncompleteForLockedFilesAndDamagedDirectories()
        {
            // An open-for-write descriptor (lock mode 1) leaves the tree readable but incomplete.
            byte[] Locked = SyntheticParts();
            Patch(Locked, SyntheticRootDescriptor, 0x24, 1, 0, 0, 0);
            var R = new Vmfs6Reader(new ImageData(NewStore(Locked, Synthetic)));
            Assert.False(R.IsComplete);
            Assert.Equal("VMFS6TEST", R.Label);
            Assert.Contains("files", R.ReadDir("/").Select(E => E.ShortName));
            Assert.Equal(Pattern(3000, 37, 11), R.Read("files/hello.txt"));

            // A directory allocation map block with the wrong type yields no entries.
            byte[] BadMap = SyntheticParts();
            // Root, files, deep and many directory data blocks are 12, 13, 14 and 23.
            long FilesDir = SyntheticVolumeToDisk + 13L * MIB;
            Patch(BadMap, FilesDir, 0x10000 + 2, 2, 0); // map block type 3 -> 2
            R = new Vmfs6Reader(new ImageData(NewStore(BadMap, Synthetic)));
            Assert.True(R.IsComplete);
            Assert.Empty(R.ReadDir("/files"));
            Assert.False(R.IsComplete);
            Assert.Contains("many", R.ReadDir("/").Select(E => E.ShortName));

            // An entry block with the wrong type yields no entries for that directory.
            byte[] BadBlock = SyntheticParts();
            long ManyDir = SyntheticVolumeToDisk + 23L * MIB;
            Patch(BadBlock, ManyDir, 0x11000 + 2, 2, 0); // entry block type 1 -> 2
            R = new Vmfs6Reader(new ImageData(NewStore(BadBlock, Synthetic)));
            Assert.Empty(R.ReadDir("/many"));
            Assert.False(R.IsComplete);

            // Relative '..' components are rejected; leaf queries on non-files return null.
            R = new Vmfs6Reader(new ImageData(NewStore(null, Synthetic)));
            Assert.Null(R.Read("files/../files/hello.txt"));
            Assert.False(R.IsComplete);
            R = new Vmfs6Reader(new ImageData(NewStore(null, Synthetic)));
            Assert.Empty(R.ReadDir("/files/../many"));
            Assert.False(R.IsComplete);
            R = new Vmfs6Reader(new ImageData(NewStore(null, Synthetic)));
            Assert.Null(R.Read("files"));
            Assert.Null(R.ReadLink("files/hello.txt"));
            Assert.Null(R.ReadDevice("files/hello.txt"));
            Assert.Null(R.ReadLink("missing"));
            Assert.True(R.IsComplete);
        }

        [Fact]
        public void Pipeline_InspectsVmfs6()
        {
            var Full = NewStore();
            // A bare VMFS partition view is detected directly as vmfs6 (a full GPT disk is a disk container).
            var Partition = new ImageData(Full).Window(0x100000, Full.Length - 0x100000);
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new Vmfs6FilesystemPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("vmfs6.img",
                Partition, "vmfs6.img");
            Assert.Equal("vmfs6", Root.Format);
            var R = new Vmfs6Reader(new ImageData(NewStore()));
            Assert.Equal(RepeatHash("openvmfs-pb2-0-0"), R.Read("pb2/r000/f000"));
        }
    }
}
