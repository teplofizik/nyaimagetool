using NyaFs.Filesystem.Hfs;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;

namespace NyaFsTests
{
    /// <summary>
    /// HFS+ hard links: Apple's "indirect node" model. The real file lives in the hidden
    /// "\u2400\u2400\u2400\u2400HFS+ Private Data" folder as "iNode&lt;CNID&gt;" (content, xattrs,
    /// timestamps, owner), while every visible name is an empty "hlnk"/"hfs+" record whose
    /// bsdInfo.special.iNodeNum points at that inode. The chain is threaded through
    /// reserved1 (inode) and the owner/group ids of the link records.
    /// </summary>
    public class HfsPlusHardlinkTests
    {
        private const ulong LinkId = 0x71;
        private const long ImageSize = 32L * 1024 * 1024;

        // On disk the private metadata folder is named with four U+0000 characters (the macOS
        // kernel's UTF-8 "\u2400\u2400\u2400\u2400HFS+ Private Data" constant is converted back to
        // NUL by utf8_decodestr).
        private const string PrivateDirName = "\0\0\0\0HFS+ Private Data";

        private static byte[] Content() =>
            Enumerable.Range(0, 3000).Select(I => (byte)((I * 37 + 13) & 0xFF)).ToArray();

        /// <summary>Deterministic non-periodic payload (for "stored once" scans).</summary>
        private static byte[] UniquePayload(int Length = 20000)
        {
            var Res = new byte[Length];
            uint State = 0x9E3779B9;
            for (int I = 0; I < Length; I++)
            {
                State = (State * 1664525u) + 1013904223u;
                Res[I] = (byte)(State >> 24);
            }

            return Res;
        }

        /// <summary>Optionally dump generated images for the fsck.hfsplus / TSK oracle.</summary>
        private static void MaybeDump(byte[] Data, string Name)
        {
            var Dir = Environment.GetEnvironmentVariable("NYA_HFSPLUS_DUMP");
            if (string.IsNullOrEmpty(Dir))
                return;

            Directory.CreateDirectory(Dir);
            File.WriteAllBytes(Path.Combine(Dir, Name), Data);
        }

        private static byte[] Build(LinuxFilesystem Fs, bool CaseSensitive = false)
        {
            if (Fs.FsSize <= 0)
                Fs.FsSize = ImageSize;

            var Builder = new HfsPlusFsBuilder(Fs.FsSize, CaseSensitive ? "NYAHLX" : "NYAHL",
                CaseSensitive);
            BaseFsWriter.Populate(Builder, Fs);
            return Builder.GetFilesystemImage();
        }

        /// <summary>Build through the plugin (BaseFsWriter) so the pipeline is exercised too.</summary>
        private static byte[] BuildThroughPlugin(LinuxFilesystem Fs)
        {
            if (Fs.FsSize <= 0)
                Fs.FsSize = ImageSize;

            var Plugin = new HfsPlusFilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));

            var Writer = Plugin.GetFilesystemWriter(Fs);
            using (var Output = new MemoryStream())
            {
                Assert.True(Writer.WriteFsTo(Output, Fs));
                return Output.ToArray();
            }
        }

        private static FilesystemEntry Find(FilesystemEntry[] Entries, string Name) =>
            Entries.Single(E => (E.ShortName == Name) || (E.ShortName == "/" + Name));

        private static int CountOccurrences(byte[] Data, byte[] Marker)
        {
            int Count = 0;
            for (int I = 0; I + Marker.Length <= Data.Length; I++)
            {
                bool Match = true;
                for (int J = 0; J < Marker.Length; J++)
                {
                    if (Data[I + J] != Marker[J])
                    {
                        Match = false;
                        break;
                    }
                }

                if (Match)
                    Count++;
            }

            return Count;
        }

        /// <summary>a.txt + b.txt + d/c.txt share one inode; d/n.txt is a plain neighbour.</summary>
        private static LinuxFilesystem Tree(byte[] Data = null)
        {
            Data = Data ?? Content();

            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("a.txt", 0, 0, 0x1A4, Data) { HardlinkId = LinkId });
            Fs.Fs.Root.Items.Add(new FFile("b.txt", 0, 0, 0x1A4, Data) { HardlinkId = LinkId });

            var Dir = new FDir("d", 0, 0, 0x1ED);
            Dir.Items.Add(new FFile("d/n.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("plain")));
            Dir.Items.Add(new FFile("d/c.txt", 0, 0, 0x1A4, Data) { HardlinkId = LinkId });
            Fs.Fs.Root.Items.Add(Dir);

            return Fs;
        }

        [Fact]
        public void HfsPlus_WriterCreatesHardLinkChain()
        {
            var Data = Content();
            var Image = Build(Tree(Data));
            MaybeDump(Image, "hardlink.img");

            var Reader = new HfsPlusReader(Image);
            Assert.Equal(Data, Reader.Read("/a.txt"));
            Assert.Equal(Data, Reader.Read("/b.txt"));
            Assert.Equal(Data, Reader.Read("/d/c.txt"));
            Assert.Equal("plain", Encoding.ASCII.GetString(Reader.Read("/d/n.txt")));

            var Root = Reader.ReadDir("/");
            var A = Find(Root, "a.txt");
            var B = Find(Root, "b.txt");
            var Nested = Find(Reader.ReadDir("/d"), "c.txt");

            Assert.NotNull(A.InodeId);
            Assert.Equal(A.InodeId, B.InodeId);
            Assert.Equal(A.InodeId, Nested.InodeId);
            Assert.Equal(3u, A.LinkCount);
            Assert.Equal(3u, B.LinkCount);
            Assert.Equal(3u, Nested.LinkCount);

            // A plain neighbour keeps its own inode and a single link.
            var Neighbour = Find(Reader.ReadDir("/d"), "n.txt");
            Assert.NotEqual(A.InodeId, Neighbour.InodeId);
            Assert.Equal(1u, Neighbour.LinkCount);
            Assert.NotEqual(A.InodeId, Find(Root, "d").InodeId);

            // The private metadata folder (and the inode file inside it) is not visible.
            Assert.DoesNotContain(Root, E => E.ShortName == PrivateDirName);
            Assert.Empty(Reader.ReadDir("/" + PrivateDirName));
            Assert.Null(Reader.Read("/" + PrivateDirName));
            Assert.DoesNotContain(Root, E => E.ShortName.StartsWith("iNode"));
        }

        [Fact]
        public void HfsPlus_HardLinkDataIsStoredOnce()
        {
            var Data = UniquePayload();
            var Marker = Data.Skip(5000).Take(32).ToArray();

            var Fs = new LinuxFilesystem { FsSize = ImageSize };
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("single.txt", 0, 0, 0x1A4, Data));

            var Linked = Build(Tree(Data));

            // One inode holds the payload; the two link records have empty forks. A control
            // image with two independent copies shows the marker twice.
            Assert.Equal(1, CountOccurrences(Linked, Marker));
            Assert.Equal(1, CountOccurrences(Build(Fs), Marker));

            var Copies = new LinuxFilesystem { FsSize = ImageSize };
            Copies.Fs.Root.Mode = 0x1ED;
            Copies.Fs.Root.Items.Add(new FFile("a.txt", 0, 0, 0x1A4, Data));
            Copies.Fs.Root.Items.Add(new FFile("b.txt", 0, 0, 0x1A4, Data));
            Assert.Equal(2, CountOccurrences(Build(Copies), Marker));

            // The content is stored in the private inode file ("iNode<CNID>").
            var Text = Encoding.ASCII.GetString(Linked);
            Assert.Contains("iNode", Text);
        }

        [Fact]
        public void HfsPlus_HardLinkSharesMetadataOfFirstInode()
        {
            var Created = new DateTime(2021, 2, 3, 4, 5, 6, DateTimeKind.Utc);
            var Modified = new DateTime(2021, 6, 7, 8, 9, 10, DateTimeKind.Utc);
            var Xattr = new byte[] { 1, 2, 3, 4, 5 };

            var Fs = new LinuxFilesystem { FsSize = ImageSize };
            Fs.Fs.Root.Mode = 0x1ED;

            var First = new FFile("a.txt", 7, 8, 0x1A0, Encoding.ASCII.GetBytes("payload"))
            {
                HardlinkId = LinkId,
                Created = Created,
                Modified = Modified
            };
            First.Xattrs["user.marker"] = Xattr;
            Fs.Fs.Root.Items.Add(First);

            // The second name carries its own (ignored) metadata: it belongs to the shared inode.
            var Second = new FFile("b.txt", 0, 0, 0x1FF, Encoding.ASCII.GetBytes("payload"))
            {
                HardlinkId = LinkId,
                Created = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                Modified = new DateTime(2002, 2, 2, 0, 0, 0, DateTimeKind.Utc)
            };
            Second.Xattrs["user.marker"] = new byte[] { 9, 9 };
            Fs.Fs.Root.Items.Add(Second);

            var Image = Build(Fs);
            MaybeDump(Image, "hardlink-meta.img");

            var Reader = new HfsPlusReader(Image);
            var Root = Reader.ReadDir("/");
            var A = Find(Root, "a.txt");
            var B = Find(Root, "b.txt");

            Assert.Equal(A.InodeId, B.InodeId);
            Assert.Equal(2u, B.LinkCount);
            Assert.Equal(Created, A.Created);
            Assert.Equal(Created, B.Created);
            Assert.Equal(Modified, B.Modified);
            Assert.Equal(7u, B.User);
            Assert.Equal(8u, B.Group);
            Assert.Equal(0x1A0u, B.HexMode);
            Assert.Equal("payload", Encoding.ASCII.GetString(Reader.Read("/b.txt")));

            Assert.NotNull(B.Xattrs);
            Assert.Equal(Xattr, B.Xattrs["user.marker"]);
            Assert.False(B.Xattrs.ContainsKey("com.apple.system.hfs.firstlink"));
        }

        [Fact]
        public void HfsPlus_HardLinkRoundTrip()
        {
            var Data = UniquePayload(5000);
            var Marker = Data.Skip(1000).Take(32).ToArray();
            var Image = Build(Tree(Data));

            var Fs = new LinuxFilesystem { FsSize = ImageSize };
            new BaseFsReader(FsType.Unknown, new HfsPlusReader(Image)).ReadToFs(Fs);

            var Items = Fs.Fs.Root.Items;
            var ItemA = Items.Single(I => I.Filename == "a.txt");
            var ItemB = Items.Single(I => I.Filename == "b.txt");
            var ItemNested = ((FDir)Items.Single(I => I.Filename == "d")).Items
                .Single(I => I.Filename == "d/c.txt");

            Assert.NotNull(ItemA.HardlinkId);
            Assert.Equal(ItemA.HardlinkId, ItemB.HardlinkId);
            Assert.Equal(ItemA.HardlinkId, ItemNested.HardlinkId);
            Assert.Null(Items.Single(I => I.Filename == "d").HardlinkId);
            Assert.Null(((FDir)Items.Single(I => I.Filename == "d")).Items
                .Single(I => I.Filename == "d/n.txt").HardlinkId);

            // The private folder and its inode files never enter the universal model.
            Assert.DoesNotContain(Items, I => I.Filename.Contains("Private Data"));
            Assert.DoesNotContain(Items, I => I.Filename.Contains("iNode"));

            // Store the imported tree again: the chain is rebuilt, still one copy of the data.
            var Stored = Build(Fs);
            MaybeDump(Stored, "hardlink-roundtrip.img");

            var Reader = new HfsPlusReader(Stored);
            Assert.Equal(Data, Reader.Read("/b.txt"));
            Assert.Equal(Data, Reader.Read("/d/c.txt"));

            var ReRoot = Reader.ReadDir("/");
            Assert.Equal(Find(ReRoot, "a.txt").InodeId, Find(ReRoot, "b.txt").InodeId);
            Assert.Equal(3u, Find(ReRoot, "b.txt").LinkCount);
            Assert.Equal(3u, Find(Reader.ReadDir("/d"), "c.txt").LinkCount);
            Assert.Equal(1u, Find(Reader.ReadDir("/d"), "n.txt").LinkCount);
            Assert.Equal(1, CountOccurrences(Stored, Marker));
        }

        [Fact]
        public void HfsPlus_HardLinkThroughPlugin()
        {
            var Data = Content();
            var Image = BuildThroughPlugin(Tree(Data));
            MaybeDump(Image, "hardlink-plugin.img");

            var Reader = new HfsPlusReader(Image);
            var Root = Reader.ReadDir("/");
            var A = Find(Root, "a.txt");
            var B = Find(Root, "b.txt");
            var C = Find(Reader.ReadDir("/d"), "c.txt");

            Assert.Equal(A.InodeId, B.InodeId);
            Assert.Equal(A.InodeId, C.InodeId);
            Assert.Equal(3u, C.LinkCount);
            Assert.Equal(Data, Reader.Read("/d/c.txt"));
        }

        [Fact]
        public void HfsPlus_HardLinkHfsxVariant()
        {
            var Data = Content();
            var Image = Build(Tree(Data), CaseSensitive: true);
            MaybeDump(Image, "hardlink-hfsx.img");

            var Reader = new HfsPlusReader(Image);
            Assert.True(Reader.IsCaseSensitive);
            Assert.Equal(NyaFs.ImageFormat.Types.FsType.HfsPlus, FilesystemDetector.DetectFs(Image));

            var Root = Reader.ReadDir("/");
            var A = Find(Root, "a.txt");
            var B = Find(Root, "b.txt");
            var C = Find(Reader.ReadDir("/d"), "c.txt");

            Assert.Equal(A.InodeId, B.InodeId);
            Assert.Equal(A.InodeId, C.InodeId);
            Assert.Equal(3u, A.LinkCount);
            Assert.Equal(Data, Reader.Read("/b.txt"));
            Assert.Equal(Data, Reader.Read("/d/c.txt"));

            // HFSX compares names as binary: "A.TXT" is a different name, not a duplicate.
            var Fs = new LinuxFilesystem { FsSize = ImageSize };
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("a.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("one")));
            Fs.Fs.Root.Items.Add(new FFile("A.TXT", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("two")));
            var Mixed = new HfsPlusReader(Build(Fs, CaseSensitive: true));
            Assert.Equal(2, Mixed.ReadDir("/").Length);
        }

        [Fact]
        public void HfsPlus_HardLinkRejectsInvalidTargets()
        {
            // HFS+ cannot link directories: the builder refuses the target.
            var Builder = new HfsPlusFsBuilder(ImageSize, "NYAHL");
            Builder.Directory("", 0, 0, 0x1ED);
            Builder.Directory("d", 0, 0, 0x1ED);
            Builder.File("a.txt", Array.Empty<byte>(), 0, 0, 0x1A4);

            Assert.Throws<ArgumentException>(() => Builder.HardLink("d2", "d", 0, 0, 0x1ED));
            Assert.Throws<ArgumentException>(() => Builder.HardLink("c.txt", "missing.txt", 0, 0, 0x1A4));

            Builder.File("c.txt", Array.Empty<byte>(), 0, 0, 0x1A4);
            Assert.Throws<ArgumentException>(() => Builder.HardLink("c.txt", "a.txt", 0, 0, 0x1A4));

            Builder.HardLink("b.txt", "a.txt", 0, 0, 0x1A4);
            // Re-adding the same name for the same target is a no-op (repeated store).
            Builder.HardLink("b.txt", "a.txt", 0, 0, 0x1A4);

            var Reader = new HfsPlusReader(Builder.GetFilesystemImage());
            var Root = Reader.ReadDir("/");
            Assert.Equal(2u, Find(Root, "b.txt").LinkCount);
            Assert.Equal(new byte[0], Reader.Read("/b.txt"));
        }

        [Fact]
        public void HfsPlus_PluginRejectsDirectoryHardLink()
        {
            var Directory = new LinuxFilesystem { FsSize = ImageSize };
            Directory.Fs.Root.Items.Add(new FDir("dir", 0, 0, 0x1ED) { HardlinkId = LinkId });

            var Plugin = new HfsPlusFilesystemPlugin();
            Assert.False(Plugin.CheckFilesystem(Directory));

            // Two names of one inode in the same directory are still a duplicate name.
            var Duplicate = new LinuxFilesystem { FsSize = ImageSize };
            Duplicate.Fs.Root.Items.Add(new FFile("a.txt", 0, 0, 0x1A4,
                Array.Empty<byte>()) { HardlinkId = LinkId });
            Duplicate.Fs.Root.Items.Add(new FFile("a.txt", 0, 0, 0x1A4,
                Array.Empty<byte>()) { HardlinkId = LinkId });
            Assert.False(Plugin.CheckFilesystem(Duplicate));

            // A hard link of a regular file is accepted.
            var Valid = new LinuxFilesystem { FsSize = ImageSize };
            Valid.Fs.Root.Items.Add(new FFile("a.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("x")) { HardlinkId = LinkId });
            Valid.Fs.Root.Items.Add(new FFile("b.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("x")) { HardlinkId = LinkId });
            Assert.True(Plugin.CheckFilesystem(Valid));
        }

        [Fact]
        public void HfsPlus_HardLinkInLargeDirectory()
        {
            var Data = Content();
            var Fs = new LinuxFilesystem { FsSize = ImageSize };
            Fs.Fs.Root.Mode = 0x1ED;

            // 301 entries force a multi-node catalog B-tree; the shared name is one of them.
            var Many = new FDir("many", 0, 0, 0x1ED);
            for (int I = 0; I < 300; I++)
                Many.Items.Add(new FFile("many/f" + I.ToString("D4") + ".txt", 0, 0, 0x1A4,
                    Encoding.ASCII.GetBytes("value " + I)));
            Many.Items.Add(new FFile("many/shared.bin", 0, 0, 0x1A4, Data) { HardlinkId = LinkId });
            Fs.Fs.Root.Items.Add(Many);

            Fs.Fs.Root.Items.Add(new FFile("root-shared.bin", 0, 0, 0x1A4, Data)
            {
                HardlinkId = LinkId
            });

            var Image = Build(Fs);
            MaybeDump(Image, "hardlink-many.img");

            var Reader = new HfsPlusReader(Image);
            Assert.Equal(301, Reader.ReadDir("/many").Length);

            var InMany = Find(Reader.ReadDir("/many"), "shared.bin");
            var InRoot = Find(Reader.ReadDir("/"), "root-shared.bin");
            Assert.Equal(InMany.InodeId, InRoot.InodeId);
            Assert.Equal(2u, InMany.LinkCount);
            Assert.Equal(2u, InRoot.LinkCount);
            Assert.Equal(Data, Reader.Read("/many/shared.bin"));
            Assert.Equal(Data, Reader.Read("/root-shared.bin"));
            Assert.Equal("value 150",
                Encoding.ASCII.GetString(Reader.Read("/many/f0150.txt")));
        }

        [Fact]
        public void HfsPlus_HardLinkOfSymLink()
        {
            var Fs = new LinuxFilesystem { FsSize = ImageSize };
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.SymLink(
                "link", 0, 0, 0x1FF, "target/file") { HardlinkId = LinkId });
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.SymLink(
                "link2", 0, 0, 0x1FF, "target/file") { HardlinkId = LinkId });

            var Image = Build(Fs);
            MaybeDump(Image, "hardlink-symlink.img");

            var Reader = new HfsPlusReader(Image);
            Assert.Equal("target/file", Reader.ReadLink("/link"));
            Assert.Equal("target/file", Reader.ReadLink("/link2"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(Find(Root, "link").InodeId, Find(Root, "link2").InodeId);
            Assert.Equal(2u, Find(Root, "link2").LinkCount);
            Assert.Equal(FilesystemItemType.SymLink, Find(Root, "link2").NodeType);
        }

        /// <summary>
        /// The inode file can need more than the eight inline extents; the overflow records are
        /// keyed by the inode CNID, not by the CNID of the visible link records.
        /// </summary>
        [Fact]
        public void HfsPlus_HardLinkMultiExtentInode()
        {
            var Data = UniquePayload(6 * 1024 * 1024);
            var Fs = new LinuxFilesystem { FsSize = 64L * 1024 * 1024 };
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("a.bin", 0, 0, 0x1A4, Data) { HardlinkId = LinkId });
            Fs.Fs.Root.Items.Add(new FFile("b.bin", 0, 0, 0x1A4, Data) { HardlinkId = LinkId });

            // 8-block runs force ~192 extents on the inode data fork.
            var Builder = new HfsPlusFsBuilder(Fs.FsSize, "NYAHL", false, 8);
            BaseFsWriter.Populate(Builder, Fs);
            var Image = Builder.GetFilesystemImage();
            MaybeDump(Image, "hardlink-extents.img");

            var Reader = new HfsPlusReader(Image);
            Assert.Equal(Data, Reader.Read("/a.bin"));
            Assert.Equal(Data, Reader.Read("/b.bin"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(Find(Root, "a.bin").InodeId, Find(Root, "b.bin").InodeId);
            Assert.Equal(2u, Find(Root, "b.bin").LinkCount);
            Assert.Equal((uint)Data.Length, Find(Root, "b.bin").Size);
        }

        /// <summary>
        /// The private metadata folder and the "iNode&lt;CNID&gt;" files are not part of the
        /// visible namespace, but they still exist in the catalog with the NUL name spelling.
        /// </summary>
        [Fact]
        public void HfsPlus_HardLinkPrivateFolderIsHidden()
        {
            var Image = Build(Tree());
            var Reader = new HfsPlusReader(Image);

            var Names = new List<string>();
            foreach (var Entry in Reader.ReadDir("/"))
                Names.Add(Entry.ShortName);

            Assert.DoesNotContain(PrivateDirName, Names);
            Assert.Equal(3, Names.Count);   // a.txt, b.txt, d

            // The hidden folder still exists in the catalog with its on-disk NUL spelling:
            // four U+0000 code units followed by "HFS+ Private Data".
            var Needle = Encoding.BigEndianUnicode.GetBytes("HFS+ Private Data");
            var WithNulls = new byte[8 + Needle.Length];
            Array.Copy(Needle, 0, WithNulls, 8, Needle.Length);
            Assert.True(ContainsBytes(Image, WithNulls));
        }

        private static bool ContainsBytes(byte[] Data, byte[] Needle)
        {
            for (int I = 0; I + Needle.Length <= Data.Length; I++)
            {
                bool Match = true;
                for (int J = 0; J < Needle.Length; J++)
                {
                    if (Data[I + J] != Needle[J])
                    {
                        Match = false;
                        break;
                    }
                }

                if (Match)
                    return true;
            }

            return false;
        }
    }
}
