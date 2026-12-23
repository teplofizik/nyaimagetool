using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsUefi;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class UefiNvarTests
    {
        private const string GlobalGuid = "8be4df61-93ca-11d2-aa0d-00e098032b8c";
        private const string AppleGuid = "4d1ede05-38c7-4a6a-9cc6-4bcca8b38c14";
        private const string FreeformGuid = "11111111-2222-3333-4444-555555555555";

        private static byte[] Fixture()
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory,
                "Fixtures", "uefi", "uefi-nvram.fd.gz");
            using var Input = new GZipStream(System.IO.File.OpenRead(Path), CompressionMode.Decompress);
            using var Memory = new MemoryStream();
            Input.CopyTo(Memory);
            return Memory.ToArray();
        }

        private static string TempPath(string Name)
        {
            string Dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "uefi-nvar-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);
            return System.IO.Path.Combine(Dir, Name);
        }

        private static void DeleteDirOf(string Path)
        {
            try
            {
                string Dir = System.IO.Path.GetDirectoryName(Path);
                if ((Dir != null) && Directory.Exists(Dir))
                    Directory.Delete(Dir, true);
            }
            catch { }
        }

        [Fact]
        public void Parses_NVAR_Fixture_And_Exposes_Variable_Tree()
        {
            byte[] Data = Fixture();
            Assert.Equal(4096, Data.Length);
            Assert.True(UefiNvarImage.Detect(Data));
            var Image = UefiNvarImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.True(Image.Complete);
            Assert.Equal(6, Image.Variables.Length);
            Assert.Equal(255, Image.FreeSpaceOffset);
            Assert.Equal(3841, Image.FreeSpaceLength);
            Assert.All(Enumerable.Range(Image.FreeSpaceOffset, Image.FreeSpaceLength),
                I => Assert.Equal(0xFF, Data[I]));

            var V0 = Image.Variables[0];
            Assert.Equal(0, V0.Offset);
            Assert.Equal(50, V0.TotalSize);
            Assert.Equal(0x85, V0.Attributes);
            Assert.True(V0.HasGuid);
            Assert.True(V0.IsValid);
            Assert.Equal(GlobalGuid, V0.Guid);
            Assert.Equal("BootOrder", V0.Name);
            Assert.False(V0.IsDataOnly);
            Assert.False(V0.IsAsciiName);
            Assert.Equal(new byte[] { 1, 0, 2, 0 }, V0.Data);
            Assert.Equal(46, V0.DataOffset);

            var V1 = Image.Variables[1];
            Assert.Equal(50, V1.Offset);
            Assert.Equal(37, V1.TotalSize);
            Assert.Equal(0x87, V1.Attributes);
            Assert.Equal(GlobalGuid, V1.Guid);
            Assert.Equal("SetupMode", V1.Name);
            Assert.True(V1.IsAsciiName);
            Assert.Equal(new byte[] { 0 }, V1.Data);

            var V2 = Image.Variables[2];
            Assert.Equal("Lang", V2.Name);
            Assert.Empty(V2.Data);
            Assert.Equal(36, V2.TotalSize);

            var V3 = Image.Variables[3];
            Assert.Equal(AppleGuid, V3.Guid);
            Assert.Equal("BootOrder", V3.Name);
            Assert.Equal(Encoding.ASCII.GetBytes("SECOND"), V3.Data);

            var V4 = Image.Variables[4];
            Assert.Equal(FreeformGuid, V4.Guid);
            Assert.True(V4.IsDataOnly);
            Assert.Null(V4.Name);
            Assert.Equal(Encoding.ASCII.GetBytes("DATA-ONLY-RECORD"), V4.Data);

            var V5 = Image.Variables[5];
            Assert.False(V5.HasGuid);
            Assert.Null(V5.Guid);
            Assert.Equal("NoGuidVar", V5.Name);
            Assert.Equal(Encoding.ASCII.GetBytes("NO-GUID"), V5.Data);

            var Reader = new UefiNvarReader(Data);
            Assert.True(Reader.Correct);
            Assert.True(Reader.IsComplete);
            Assert.Equal(4096, Reader.TotalSize);
            Assert.True(Reader.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0u, U);
            Assert.Equal(0u, G);
            Assert.Equal(0x1EDu, M);

            var Root = Reader.ReadDir("/");
            Assert.Equal(4, Root.Length);
            Assert.All(Root, E => Assert.Equal(FilesystemItemType.Directory, E.NodeType));
            Assert.Contains(Root, E => E.Path == "/" + GlobalGuid);
            Assert.Contains(Root, E => E.Path == "/" + AppleGuid);
            Assert.Contains(Root, E => E.Path == "/" + FreeformGuid);
            Assert.Contains(Root, E => E.Path == "/no-guid");

            Assert.Equal(new byte[] { 1, 0, 2, 0 },
                Reader.Read("/" + GlobalGuid + "/BootOrder"));
            Assert.Equal(new byte[] { 0 },
                Reader.Read(GlobalGuid + "/SetupMode"));
            Assert.Empty(Reader.Read("/" + GlobalGuid + "/Lang"));
            Assert.Equal(Encoding.ASCII.GetBytes("SECOND"),
                Reader.Read("/" + AppleGuid + "/BootOrder"));
            Assert.Equal(Encoding.ASCII.GetBytes("DATA-ONLY-RECORD"),
                Reader.Read("/" + FreeformGuid + "/data_4.bin"));
            Assert.Equal(Encoding.ASCII.GetBytes("NO-GUID"),
                Reader.Read("/no-guid/NoGuidVar"));
            Assert.Null(Reader.Read("/" + GlobalGuid + "/Missing"));
            Assert.Null(Reader.Read("/" + GlobalGuid));
            var GlobalDir = Reader.ReadDir("/" + GlobalGuid);
            Assert.Equal(3, GlobalDir.Length);
            Assert.Contains(GlobalDir, E => E.Path == "/" + GlobalGuid + "/BootOrder" && E.Size == 4);
            Assert.Empty(Reader.ReadDir("/" + GlobalGuid + "/BootOrder"));
        }

        [Fact]
        public void Plugin_Loads_Nvar_Fixture_Into_Universal_Filesystem()
        {
            byte[] Bytes = Fixture();
            var Plugin = new UefiNvarPlugin();
            Assert.Equal("fs.uefi-nvram", Plugin.Name);
            Assert.Equal("uefi-nvram", Plugin.Format);
            Assert.True(Plugin.SupportRead);
            Assert.False(Plugin.SupportWrite);
            Assert.False(string.IsNullOrWhiteSpace(Plugin.Description));
            Assert.Contains("nvram", Plugin.Aliases);
            Assert.True(Plugin.Priority > 100);

            using (var Image = new ImageData(Bytes, "uefi-nvram.fd"))
                Assert.True(Plugin.DetectFilesystem(Image));
            using (var Bad = new ImageData(new byte[4096], "zeros.bin"))
                Assert.False(Plugin.DetectFilesystem(Bad));
            using (var Garbage = new ImageData(Encoding.ASCII.GetBytes("NVAR-not-a-store"), "x.bin"))
                Assert.False(Plugin.DetectFilesystem(Garbage));

            string FilePath = TempPath("uefi-nvram.fd");
            try
            {
                System.IO.File.WriteAllBytes(FilePath, Bytes);
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(Plugin);
                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + FilePath + "\"" }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("uefi-nvram", Fs.FilesystemFormat);

                var BootOrder = Fs.GetElement("/" + GlobalGuid + "/BootOrder") as NyaFs.Filesystem.Universal.Items.File;
                Assert.NotNull(BootOrder);
                Assert.Equal(new byte[] { 1, 0, 2, 0 }, BootOrder.Content);
                Assert.Equal(new byte[] { 0 },
                    ((NyaFs.Filesystem.Universal.Items.File)Fs.GetElement("/" + GlobalGuid + "/SetupMode")).Content);
                Assert.Empty(((NyaFs.Filesystem.Universal.Items.File)Fs.GetElement("/" + GlobalGuid + "/Lang")).Content);
                Assert.Equal("SECOND", Encoding.ASCII.GetString(
                    ((NyaFs.Filesystem.Universal.Items.File)Fs.GetElement("/" + AppleGuid + "/BootOrder")).Content));
                Assert.Equal("DATA-ONLY-RECORD", Encoding.ASCII.GetString(
                    ((NyaFs.Filesystem.Universal.Items.File)Fs.GetElement("/" + FreeformGuid + "/data_4.bin")).Content));
                Assert.Equal("NO-GUID", Encoding.ASCII.GetString(
                    ((NyaFs.Filesystem.Universal.Items.File)Fs.GetElement("/no-guid/NoGuidVar")).Content));
                Assert.NotNull(Fs.GetElement("/" + GlobalGuid));
                Assert.IsType<NyaFs.Filesystem.Universal.Items.Dir>(Fs.GetElement("/" + GlobalGuid));
            }
            finally
            {
                DeleteDirOf(FilePath);
            }
        }

        [Fact]
        public void Malformed_NVAR_Records_Are_Not_Detected_And_Mark_Incomplete()
        {
            byte[] Data = Fixture();
            // First record TotalSize = 0 -> no parsable variables.
            byte[] ZeroSize = (byte[])Data.Clone();
            ZeroSize[4] = 0;
            ZeroSize[5] = 0;
            Assert.Null(UefiNvarImage.TryParse(ZeroSize));
            using (var Img = new ImageData(ZeroSize, "bad.fd"))
                Assert.False(new UefiNvarPlugin().DetectFilesystem(Img));

            // Truncate second record: the first variable remains readable but
            // the store is incomplete and must not auto-detect.
            byte[] BrokenSecond = (byte[])Data.Clone();
            BrokenSecond[50 + 4] = 0xFF;
            BrokenSecond[50 + 5] = 0xFF;
            var Partial = UefiNvarImage.TryParse(BrokenSecond);
            Assert.NotNull(Partial);
            Assert.False(Partial.Complete);
            Assert.Single(Partial.Variables);
            using (var Img = new ImageData(BrokenSecond, "bad2.fd"))
                Assert.False(new UefiNvarPlugin().DetectFilesystem(Img));
            var Reader = new UefiNvarReader(BrokenSecond);
            Assert.True(Reader.Correct);
            Assert.False(Reader.IsComplete);
            Assert.Equal(4, Reader.Read("/8be4df61-93ca-11d2-aa0d-00e098032b8c/BootOrder").Length);
        }
    }
}


