using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsMcuFs;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class NyamcuFsTests
    {
        private static string FixturePath(string Name) =>
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "nyamcufs", Name);

        private static byte[] Fixture(string Name) => File.ReadAllBytes(FixturePath(Name));

        [Fact]
        public void Parses_Upstream_Short_Files_Fixture()
        {
            var Image = NyamcuFsImage.TryParse(Fixture("romfs.bin"));

            Assert.NotNull(Image);
            Assert.Equal(1, Image.Version);
            Assert.Equal(24, Image.HeaderSizeField);
            Assert.Equal(227u, Image.ImageSize);
            Assert.Equal(24u, Image.RootDirectoryOffset);
            Assert.Equal(0u, Image.Flags);
            Assert.Equal(4, Image.NumFiles);
            Assert.Equal(2, Image.NumDirectories);

            Assert.Equal("Hello, NyaMcuFs!\n", Encoding.ASCII.GetString(Image.Read("hello.txt")));
            Assert.Empty(Image.Read("empty.txt"));
            Assert.Equal("Read-only!\n", Encoding.ASCII.GetString(Image.Read("docs/readme.txt")));
            Assert.Equal("Ni!\n", Encoding.ASCII.GetString(Image.Read("docs/notes/note.txt")));
            Assert.Equal("Read-only!\n", Encoding.ASCII.GetString(Image.Read("/docs/readme.txt")));
            Assert.Equal("Read-only!\n", Encoding.ASCII.GetString(Image.Read("docs/notes/../readme.txt")));
            Assert.Null(Image.Read("docs"));
            Assert.Null(Image.Read("missing.txt"));
        }

        [Fact]
        public void Parses_Aligned_Unicode_Fixture()
        {
            var Image = NyamcuFsImage.TryParse(Fixture("tree.bin"));

            Assert.NotNull(Image);
            Assert.Equal(556u, Image.ImageSize);
            Assert.Equal(4, Image.NumFiles);
            Assert.Equal(3, Image.NumDirectories);

            Assert.Equal("Hello NyaMcuFs fixture!\n", Encoding.ASCII.GetString(Image.Read("hello.txt")));
            Assert.Equal("space", Encoding.ASCII.GetString(Image.Read("dir/space name.txt")));
            var Binary = Image.Read("dir/nested/binary.bin");
            Assert.Equal(256, Binary.Length);
            for (var I = 0; I < Binary.Length; I++)
                Assert.Equal((byte)I, Binary[I]);

            const string UnicodeName = "dir/nested/пример.txt";
            var Text = Image.Read(UnicodeName);
            Assert.NotNull(Text);
            Assert.Equal("Привет, NyaMcuFs!\n", Encoding.UTF8.GetString(Text));

            foreach (var File in Image.Files)
                Assert.Equal(0u, File.DataOffset % 4u);
        }

        [Fact]
        public void Reader_Exposes_Directory_Structure()
        {
            var Reader = new NyamcuFsReader(Fixture("romfs.bin"));

            Assert.True(Reader.IsComplete);
            Assert.Equal(227, Reader.TotalSize);
            Assert.Equal("Ni!\n", Encoding.ASCII.GetString(Reader.Read("docs/notes/note.txt")));
            Assert.Null(Reader.Read("docs"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(new[] { "docs", "empty.txt", "hello.txt" }, Root.Select(E => E.Path).ToArray());
            Assert.Equal(FilesystemItemType.Directory, Root[0].NodeType);
            Assert.Equal(0u, Root[0].Size);
            Assert.Equal(FilesystemItemType.File, Root[1].NodeType);
            Assert.Equal(0u, Root[1].Size);
            Assert.Equal(17u, Root[2].Size);

            var Docs = Reader.ReadDir("docs");
            Assert.Equal(new[] { "docs/notes", "docs/readme.txt" }, Docs.Select(E => E.Path).ToArray());
            Assert.Equal(FilesystemItemType.Directory, Docs[0].NodeType);
            Assert.Equal(FilesystemItemType.File, Docs[1].NodeType);

            var Notes = Reader.ReadDir("/docs/notes");
            Assert.Single(Notes);
            Assert.Equal("docs/notes/note.txt", Notes[0].Path);
            Assert.Empty(Reader.ReadDir("hello.txt"));
            Assert.Empty(Reader.ReadDir("missing"));
        }

        [Fact]
        public void Reader_Keeps_Empty_Directories()
        {
            var Reader = new NyamcuFsReader(Fixture("tree.bin"));
            var Root = Reader.ReadDir("/");
            Assert.Contains(Root, E => E.Path == "empty-dir" && E.NodeType == FilesystemItemType.Directory);
            Assert.Empty(Reader.ReadDir("empty-dir"));
        }

        [Fact]
        public void Plugin_Detects_Image_And_Pipeline_Loads_It()
        {
            var Plugin = new NyamcuFsFilesystemPlugin();
            var Data = Fixture("romfs.bin");

            Assert.True(Plugin.DetectFilesystem(new ImageData(Data, "romfs.bin")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[24], "zero.bin")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(Encoding.ASCII.GetBytes("not nmfs data"), "bad.bin")));
            Assert.NotNull(Plugin.GetFilesystemReader(Data));

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(Plugin);
            var Root = new ImageInspector(Proc.Plugins).Inspect("romfs.bin", Data, "romfs.bin");
            Assert.Equal("nyamcufs", Root.Format);

            var Temp = Path.Combine(Path.GetTempPath(), "nyafs-nyamcufs-" + Guid.NewGuid().ToString("N") + ".bin");
            File.WriteAllBytes(Temp, Data);
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var LoadProc = new ImageProcessor(Parser, new string[0]);
                LoadProc.Plugins.Load(new NyamcuFsFilesystemPlugin());
                LoadProc.Process(Parser.ParseScript("t", new[] { "load \"" + Temp + "\"" }));

                var Fs = LoadProc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("nyamcufs", Fs.FilesystemFormat);
                Assert.NotNull(Fs.GetElement("docs/notes/note.txt"));
                Assert.NotNull(Fs.GetElement("empty.txt"));
            }
            finally
            {
                if (File.Exists(Temp))
                    File.Delete(Temp);
            }
        }

        [Fact]
        public void Rejects_Malformed_Images()
        {
            var Good = Fixture("romfs.bin");
            Assert.Null(NyamcuFsImage.TryParse(new byte[0]));
            Assert.Null(NyamcuFsImage.TryParse(new byte[24]));

            var Bad = (byte[])Good.Clone();
            Bad[4] = 2; // unsupported format version
            Assert.Null(NyamcuFsImage.TryParse(Bad));

            Bad = (byte[])Good.Clone();
            Bad[16] = 1; // flags must be zero
            Assert.Null(NyamcuFsImage.TryParse(Bad));

            Bad = (byte[])Good.Clone();
            Bad[20] = 1; // header reserved must be zero
            Assert.Null(NyamcuFsImage.TryParse(Bad));

            Bad = (byte[])Good.Clone();
            WriteU32(Bad, 24, 0xFFFFFFFFu); // root entry_count cannot fit into the image
            Assert.Null(NyamcuFsImage.TryParse(Bad));

            Bad = (byte[])Good.Clone();
            var FirstEntry = 24 + 8;
            var SecondEntry = FirstEntry + 16;
            var EntryBytes = new byte[16];
            Buffer.BlockCopy(Bad, FirstEntry, EntryBytes, 0, 16);
            Buffer.BlockCopy(Bad, SecondEntry, Bad, FirstEntry, 16);
            Buffer.BlockCopy(EntryBytes, 0, Bad, SecondEntry, 16);
            Assert.Null(NyamcuFsImage.TryParse(Bad)); // directory entries must be strictly sorted

            Bad = (byte[])Good.Clone();
            Bad[FirstEntry + 12] = 3; // unknown entry type
            Assert.Null(NyamcuFsImage.TryParse(Bad));

            Bad = (byte[])Good.Clone();
            Bad[FirstEntry + 13] = 1; // entry reserved bytes must be zero
            Assert.Null(NyamcuFsImage.TryParse(Bad));

            Bad = (byte[])Good.Clone();
            Bad[0x90] = (byte)'/'; // name may not contain a slash
            Assert.Null(NyamcuFsImage.TryParse(Bad));

            Bad = (byte[])Good.Clone();
            Bad[0x90] = (byte)'.'; // "." is not a valid stored entry name
            Bad[0x91] = 0;
            Assert.Null(NyamcuFsImage.TryParse(Bad));

            Bad = (byte[])Good.Clone();
            var HelloEntry = 24 + 8 + 2 * 16;
            WriteU32(Bad, HelloEntry + 4, 227u); // non-empty file data past image_size
            Assert.Null(NyamcuFsImage.TryParse(Bad));

            Bad = (byte[])Good.Clone();
            WriteU32(Bad, 24 + 8 + 0 * 16 + 4, 24u); // child directory points to root (cycle)
            Assert.Null(NyamcuFsImage.TryParse(Bad));

            Bad = Good.Take(100).ToArray(); // truncated image
            Assert.Null(NyamcuFsImage.TryParse(Bad));
        }

        [Fact]
        public void Writer_Reproduces_Upstream_Images_Byte_For_Byte()
        {
            Assert.Equal(Fixture("romfs.bin"), StoreViaPlugin(Fixture("romfs.bin"), 1));
            Assert.Equal(Fixture("tree.bin"), StoreViaPlugin(Fixture("tree.bin"), 4));
        }

        [Fact]
        public void Writer_Builds_From_Scratch_With_Empty_Directory()
        {
            var Builder = new NyamcuFsBuilder(2);
            Builder.Directory("/", 0, 0, 0x1ED);
            Builder.Directory("/empty", 0, 0, 0x1ED);
            Builder.File("/hello.txt", Encoding.UTF8.GetBytes("hello"), 0, 0, 0x1A4);
            Builder.File("/dir/пример.txt", Array.Empty<byte>(), 0, 0, 0x1A4);

            var Built = Builder.GetFilesystemImage();
            var Image = NyamcuFsImage.TryParse(Built);
            Assert.NotNull(Image);
            Assert.Equal(2, Image.NumFiles);
            Assert.Equal(2, Image.NumDirectories);
            Assert.Equal("hello", Encoding.UTF8.GetString(Image.Read("hello.txt")));
            Assert.Empty(Image.Read("dir/пример.txt"));
            Assert.NotNull(Image.Find("empty"));
            Assert.True(Image.Find("empty").IsDirectory);
            foreach (var File in Image.Files)
                Assert.Equal(0u, File.DataOffset % 2u);
        }

        [Fact]
        public void Writer_Rejects_Unsupported_Content_And_Invalid_Options()
        {
            var Builder = new NyamcuFsBuilder();
            Builder.SymLink("/link", "/target", 0, 0, 0);
            Assert.Throws<InvalidOperationException>(() => Builder.GetFilesystemImage());

            Builder = new NyamcuFsBuilder(3);
            Assert.Throws<InvalidOperationException>(() => Builder.GetFilesystemImage());

            Builder = new NyamcuFsBuilder();
            Builder.File("/" + new string('a', 256), new byte[] { 1 }, 0, 0, 0);
            Assert.Throws<InvalidOperationException>(() => Builder.GetFilesystemImage());

            Builder = new NyamcuFsBuilder();
            Builder.File("/same.txt", new byte[] { 1 }, 0, 0, 0);
            Builder.File("/same.txt", new byte[] { 2 }, 0, 0, 0);
            Assert.Throws<InvalidOperationException>(() => Builder.GetFilesystemImage());

            Builder = new NyamcuFsBuilder();
            Builder.File("/.", new byte[] { 1 }, 0, 0, 0);
            Assert.Throws<InvalidOperationException>(() => Builder.GetFilesystemImage());
        }

        private static byte[] StoreViaPlugin(byte[] Source, int Align)
        {
            var Temp = Path.Combine(Path.GetTempPath(), "nyafs-nyamcufs-in-" + Guid.NewGuid().ToString("N") + ".bin");
            var Out = Path.Combine(Path.GetTempPath(), "nyafs-nyamcufs-out-" + Guid.NewGuid().ToString("N") + ".bin");
            File.WriteAllBytes(Temp, Source);

            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new NyamcuFsFilesystemPlugin());

                var Script = new List<string> { "load \"" + Temp + "\"" };
                if (Align != 1)
                    Script.Add("set ramfs nyamcufs.align " + Align);
                Script.Add("store \"" + Out + "\" ramfs nyamcufs");

                Proc.Process(Parser.ParseScript("t", Script.ToArray()));
                Assert.True(File.Exists(Out), "NyaMcuFs store did not produce an output image");
                return File.ReadAllBytes(Out);
            }
            finally
            {
                if (File.Exists(Temp)) File.Delete(Temp);
                if (File.Exists(Out)) File.Delete(Out);
            }
        }

        [Fact]
        public void Tolerates_Trailing_Padding_After_Image()
        {
            var Good = Fixture("romfs.bin");
            var Padded = new byte[Good.Length + 64];
            Buffer.BlockCopy(Good, 0, Padded, 0, Good.Length);
            for (var I = Good.Length; I < Padded.Length; I++)
                Padded[I] = 0xFF;

            var Image = NyamcuFsImage.TryParse(Padded);
            Assert.NotNull(Image);
            Assert.Equal(227u, Image.ImageSize);
            Assert.Equal("Ni!\n", Encoding.ASCII.GetString(Image.Read("docs/notes/note.txt")));
        }

        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }
    }
}
