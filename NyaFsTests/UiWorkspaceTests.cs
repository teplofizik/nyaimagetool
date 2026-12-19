using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using NyaFs.Filesystem.Cpio;
using NyaFs.FlattenedDeviceTree;
using NyaFs.FlattenedDeviceTree.Types;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Composite;
using NyaFs.ImageFormat.Elements.Dtb;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Elements.Kernel;
using NyaFs.ImageFormat.Types;
using NyaImageTool.Ui.Core;
using NyaImageTool.Ui.Core.Actions;
using NyaImageTool.Ui.Core.Models;
using Xunit;
using FdtTree = NyaFs.FlattenedDeviceTree.FlattenedDeviceTree;

namespace NyaFsTests
{
    public class UiWorkspaceTests : IDisposable
    {
        private readonly string Dir;

        public UiWorkspaceTests()
        {
            Dir = Path.Combine(Path.GetTempPath(), "nyafs-ui-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(Dir)) Directory.Delete(Dir, true); } catch { }
        }

        // ------------------------------------------------------------------ fixture builders

        private static byte[] Gzip(byte[] Data)
        {
            using (var Output = new MemoryStream())
            {
                using (var Gz = new GZipStream(Output, CompressionMode.Compress, true))
                    Gz.Write(Data, 0, Data.Length);
                return Output.ToArray();
            }
        }

        private static byte[] BuildKernel(string Release = "5.4.61")
        {
            var Config = "# test config\nCONFIG_SMP=y\nCONFIG_PREEMPT=y\nCONFIG_MODULES=y\nCONFIG_IKCONFIG=y\nCONFIG_HZ=100\nCONFIG_CMDLINE=\"console=ttyS0\"\n";
            var Banner = Encoding.ASCII.GetBytes($"Linux version {Release} (builder@host) (gcc 9.2.0) #1 SMP PREEMPT Wed Jan 1 00:00:00 UTC 2025\n");
            var VerMagic = Encoding.ASCII.GetBytes($"{Release} SMP preempt mod_unload ARMv7 p2v8 ");
            var Start = Encoding.ASCII.GetBytes("IKCFG_ST");
            var ConfigGz = Gzip(Encoding.UTF8.GetBytes(Config));
            var End = Encoding.ASCII.GetBytes("IKCFG_ED");

            using (var Output = new MemoryStream())
            {
                Output.Write(Banner, 0, Banner.Length);
                Output.WriteByte(0);
                Output.Write(VerMagic, 0, VerMagic.Length);
                Output.WriteByte(0);
                Output.Write(Start, 0, Start.Length);
                Output.Write(ConfigGz, 0, ConfigGz.Length);
                Output.Write(End, 0, End.Length);
                return Output.ToArray();
            }
        }

        private static FdtTree BuildFdt(string BootArgs = "console=ttyS0,115200")
        {
            var Tree = new FdtTree();
            Tree.Root.AddStringValue("compatible", "nyafs,test-board");
            Tree.Root.AddStringValue("model", "NyaFs Test Board");

            var Chosen = new Node("chosen");
            Chosen.AddStringValue("bootargs", BootArgs);
            Tree.Root.Nodes.Add(Chosen);

            var Soc = new Node("soc");
            Soc.AddUInt32Value("#address-cells", 1);
            var Uart = new Node("uart@0");
            Uart.AddStringValue("status", "okay");
            Uart.AddStringValue("compatible", "ns16550a");
            Soc.Nodes.Add(Uart);
            Tree.Root.Nodes.Add(Soc);
            return Tree;
        }

        private static byte[] BuildDtb(FdtTree Tree = null) =>
            new NyaFs.FlattenedDeviceTree.Writer.FDTWriter(Tree ?? BuildFdt()).GetBinary();

        private static LinuxFilesystem BuildFs()
        {
            var Builder = new CpioFsBuilder();
            Builder.Directory("etc", 0, 0, 0x1ED);
            Builder.File("hello.txt", Encoding.UTF8.GetBytes("hello from image"), 0, 0, 0x1A4);
            Builder.File("etc/conf", Encoding.UTF8.GetBytes("mode=test\n"), 0, 0, 0x1A4);
            Builder.SymLink("link", "hello.txt", 0, 0, 0x1FF);
            var Raw = Builder.GetFilesystemImage();

            var Fs = new LinuxFilesystem { FilesystemType = FsType.Cpio, FilesystemFormat = "cpio" };
            Fs.Info = new ImageInfo
            {
                Architecture = CPU.IH_ARCH_ARM,
                OperatingSystem = OS.IH_OS_LINUX,
                Type = ImageType.IH_TYPE_RAMDISK,
                Compression = CompressionType.IH_COMP_NONE
            };
            new NyaFs.ImageFormat.Elements.Fs.Reader.CpioFsReader(Raw).ReadToFs(Fs);
            return Fs;
        }

        private string BuildFit(string Name = "test.itb", byte[] Dtb = null, string KernelRelease = "5.4.61")
        {
            var Blob = new BaseImageBlob();

            var Fs = BuildFs();
            Blob.SetFilesystem(0, Fs);

            var Kernel = new LinuxKernel
            {
                Image = BuildKernel(KernelRelease),
                KernelFormat = "raw",
                Info = new ImageInfo
                {
                    Architecture = CPU.IH_ARCH_ARM,
                    OperatingSystem = OS.IH_OS_LINUX,
                    Type = ImageType.IH_TYPE_KERNEL,
                    Compression = CompressionType.IH_COMP_NONE
                }
            };
            Blob.SetKernel(0, Kernel);

            var DtbElement = new DeviceTree
            {
                DevTree = new FdtTree(),
                Info = new ImageInfo
                {
                    Architecture = CPU.IH_ARCH_ARM,
                    OperatingSystem = OS.IH_OS_LINUX,
                    Type = ImageType.IH_TYPE_FLATDT,
                    Compression = CompressionType.IH_COMP_NONE
                }
            };
            var Reader = new NyaFs.FlattenedDeviceTree.Reader.FDTReader(Dtb ?? BuildDtb());
            DtbElement.DevTree = Reader.Read();
            DtbElement.DevtreeFormat = "dtb";
            Blob.SetDevTree(0, DtbElement);

            var Fit = new FitWriter(Path.Combine(Dir, Name)).Build(Blob);
            Assert.NotNull(Fit);
            var PathName = Path.Combine(Dir, Name);
            File.WriteAllBytes(PathName, Fit);
            return PathName;
        }

        private static ImageWorkspace NewWorkspace() =>
            new ImageWorkspace(new WorkspaceOptions { DisablePluginDiscovery = true });

        private static string FindFirstRegularFile(ImageWorkspace W, string Dir = "/", int Depth = 0)
        {
            var Res = W.ListImageFs(Dir);
            if (!Res.Success) return null;
            foreach (var E in Res.Value)
            {
                if (!E.IsDirectory && !E.IsSymLink && (E.Type == "File"))
                    return E.FullPath;
            }
            if (Depth >= 6) return null;
            foreach (var E in Res.Value.Where(E => E.IsDirectory))
            {
                var Found = FindFirstRegularFile(W, E.FullPath, Depth + 1);
                if (Found != null) return Found;
            }
            return null;
        }

        private static ImageTreeItem FindByCategory(ImageTreeItem Item, ImageElementCategory Category)
        {
            if (Item.Category == Category && !Item.IsContainer)
                return Item;
            foreach (var Child in Item.Children)
            {
                var Res = FindByCategory(Child, Category);
                if (Res != null)
                    return Res;
            }
            return null;
        }

        // ------------------------------------------------------------------ tests

        [Fact]
        public void OpenImage_Auto_DetectsFitAndBuildsTypedTree()
        {
            var Image = BuildFit();
            using var W = NewWorkspace();

            var Res = W.OpenImage(Image);

            Assert.True(Res.Success, Res.Error);
            Assert.True(W.HasImage);
            Assert.True(W.HasPlan);
            Assert.False(W.IsDirty);
            Assert.Single(W.Tree);
            var Root = W.Tree[0];
            Assert.Equal("test.itb", Root.Name);
            Assert.True(Root.IsContainer);
            Assert.Contains(Root.Children, C => C.Category == ImageElementCategory.Kernel);
            Assert.Contains(Root.Children, C => C.Category == ImageElementCategory.Filesystem);
            Assert.Contains(Root.Children, C => C.Category == ImageElementCategory.Devtree);
            Assert.All(Root.Children, C => Assert.True(C.CanReplace));
        }

        [Fact]
        public void OpenImage_ForceFormat_WorksForKnownPlugin()
        {
            var Image = BuildFit();
            using var W = NewWorkspace();

            var Formats = W.GetFormatOptions();
            Assert.Contains(Formats, F => F.Value == "auto");
            Assert.Contains(Formats, F => F.Value == "fit");
            Assert.Contains(Formats, F => F.Value == "cpio");

            var Res = W.OpenImage(Image, "fit");
            Assert.True(Res.Success, Res.Error);
            Assert.Equal("fit", W.ForceFormat);
            Assert.Contains(W.Tree[0].Children, C => C.Category == ImageElementCategory.Kernel);
        }

        [Fact]
        public void OpenImage_MissingFile_FailsGracefully()
        {
            using var W = NewWorkspace();
            var Res = W.OpenImage(Path.Combine(Dir, "nope.bin"));
            Assert.False(Res.Success);
            Assert.False(W.HasImage);
        }

        [Fact]
        public void KernelInfo_ExtractsBannerConfigAndFeatures()
        {
            var Image = BuildFit();
            using var W = NewWorkspace();
            Assert.True(W.OpenImage(Image).Success);

            var KernelNode = FindByCategory(W.Tree[0], ImageElementCategory.Kernel);
            Assert.NotNull(KernelNode);

            var Res = W.GetKernelInfo(KernelNode.Path);

            Assert.True(Res.Success, Res.Error);
            Assert.Equal("5.4.61", Res.Value.Version);
            Assert.Contains("SMP", Res.Value.Features);
            Assert.True(Res.Value.HasConfig);
            Assert.Contains("CONFIG_SMP=y", Res.Value.Config);
            Assert.Contains("console=ttyS0", Res.Value.CommandLine);

            var ConfigPath = Path.Combine(Dir, "kernel.config");
            Assert.True(W.ExportKernelConfig(ConfigPath).Success);
            Assert.Contains("CONFIG_SMP=y", File.ReadAllText(ConfigPath));
        }

        [Fact]
        public void Dtb_GetSetAddDelete_PersistsAfterSave()
        {
            var Image = BuildFit();
            using var W = NewWorkspace();
            Assert.True(W.OpenImage(Image).Success);

            var DtbNode = FindByCategory(W.Tree[0], ImageElementCategory.Devtree);
            var Tree = W.GetDtbTree(DtbNode.Path);
            Assert.True(Tree.Success, Tree.Error);
            Assert.Contains(Tree.Value.Children, C => C.Path == "/chosen");
            var Chosen = Tree.Value.Children.First(C => C.Path == "/chosen");
            Assert.Equal("\"console=ttyS0,115200\"", Chosen.Properties.First(P => P.Name == "bootargs").Value);

            Assert.True(W.SetDtbProperty("/chosen", "bootargs", "\"console=ttyS0 root=/dev/mmcblk0p2\"").Success);
            Assert.False(W.SetDtbProperty("/chosen", "stdout-path", "<&uart0>").Success);
            Assert.True(W.SetDtbProperty("/soc/uart@0", "clock-frequency", "<0x1c2000>").Success);

            var Added = W.AddDtbNode("/soc", "i2c@1");
            Assert.True(Added.Success, Added.Error);
            Assert.Equal("/soc/i2c@1", Added.Value);
            Assert.True(W.SetDtbProperty(Added.Value, "status", "\"disabled\"").Success);
            Assert.True(W.AddDtbNode("/soc", "i2c@1").Success == false);
            Assert.True(W.DeleteDtbProperty("/soc/uart@0", "clock-frequency").Success);
            Assert.True(W.DeleteDtbNode("/soc/i2c@1").Success);
            Assert.True(W.DeleteDtbNode("/").Success == false);
            Assert.True(W.IsDirty);
            // Edits live in the object model only: the node's Raw blob is stale until save,
            // and the root export rebuilds instead of copying a stale blob.
            Assert.True(W.FindTreeItem(DtbNode.Path).RawExportStale);
            Assert.False(W.Tree[0].RawExportStale);

            var Save = W.SaveImage();
            Assert.True(Save.Success, Save.Error);
            Assert.False(W.IsDirty);
            Assert.False(W.FindTreeItem(DtbNode.Path).RawExportStale);

            var ReloadedTree = W.GetDtbTree(FindByCategory(W.Tree[0], ImageElementCategory.Devtree).Path);
            Assert.True(ReloadedTree.Success, ReloadedTree.Error);
            var ReloadedChosen = ReloadedTree.Value.Children.First(C => C.Path == "/chosen");
            Assert.Equal("\"console=ttyS0 root=/dev/mmcblk0p2\"", ReloadedChosen.Properties.First(P => P.Name == "bootargs").Value);
            var Uart = ReloadedTree.Value.Children.First(C => C.Path == "/soc").Children.First(C => C.Name == "uart@0");
            Assert.Null(Uart.Properties.FirstOrDefault(P => P.Name == "clock-frequency"));
        }

        [Fact]
        public void FsEditor_CreateImportRenameExportDelete_AndSaveRoundTrip()
        {
            var Image = BuildFit();
            using var W = NewWorkspace();
            Assert.True(W.OpenImage(Image).Success);

            var FsNode = FindByCategory(W.Tree[0], ImageElementCategory.Filesystem);
            var Open = W.OpenFsNode(FsNode.Path);
            Assert.True(Open.Success, Open.Error);
            Assert.True(W.HasOpenedFilesystem);

            var Root = W.ListImageFs("/");
            Assert.True(Root.Success, Root.Error);
            Assert.Contains(Root.Value, E => E.Name == "hello.txt" && !E.IsDirectory && E.Size == 16);
            Assert.Contains(Root.Value, E => E.Name == "link" && E.IsSymLink && E.Target == "hello.txt");
            Assert.Contains(Root.Value, E => E.Name == "etc" && E.IsDirectory);

            Assert.True(W.CreateImageFsDirectory("/", "work").Success);
            Assert.False(W.CreateImageFsDirectory("/", "work").Success);

            var LocalDir = Path.Combine(Dir, "local");
            Directory.CreateDirectory(LocalDir);
            var LocalFile = Path.Combine(LocalDir, "new.txt");
            File.WriteAllText(LocalFile, "imported content");
            var Import = W.ImportLocalToImageFs(LocalFile, "/work");
            Assert.True(Import.Success, Import.Error);
            Assert.True(W.RenameImageFsItem("/work/new.txt", "renamed.txt").Success);
            Assert.False(W.RenameImageFsItem("/work/renamed.txt", "renamed.txt/").Success);

            var Work = W.ListImageFs("/work");
            Assert.True(Work.Success, Work.Error);
            Assert.Single(Work.Value);
            Assert.Equal("renamed.txt", Work.Value[0].Name);

            var ExportDir = Path.Combine(Dir, "exported");
            Directory.CreateDirectory(ExportDir);
            var Export = W.ExportImageFsItem("/work/renamed.txt", ExportDir);
            Assert.True(Export.Success, Export.Error);
            Assert.Equal("imported content", File.ReadAllText(Path.Combine(ExportDir, "renamed.txt")));

            var ExportTree = W.ExportImageFsItem("/etc", ExportDir);
            Assert.True(ExportTree.Success, ExportTree.Error);
            Assert.Equal("mode=test\n", File.ReadAllText(Path.Combine(ExportDir, "etc", "conf")));

            // Import a whole local directory tree.
            var TreeDir = Path.Combine(LocalDir, "tree");
            Directory.CreateDirectory(Path.Combine(TreeDir, "sub"));
            File.WriteAllText(Path.Combine(TreeDir, "a.txt"), "A");
            File.WriteAllText(Path.Combine(TreeDir, "sub", "b.txt"), "B");
            var ImportTree = W.ImportLocalToImageFs(TreeDir, "/");
            Assert.True(ImportTree.Success, ImportTree.Error);
            Assert.True(W.ListImageFs("/tree/sub").Value.Any(E => E.Name == "b.txt"));

            Assert.True(W.DeleteImageFsItem("/work/renamed.txt").Success);
            Assert.DoesNotContain(W.ListImageFs("/work").Value, E => E.Name == "renamed.txt");
            Assert.True(W.DeleteImageFsItem("/").Success == false);
            Assert.True(W.IsDirty);
            Assert.True(W.FindTreeItem(FsNode.Path).RawExportStale);

            var Save = W.SaveImage();
            Assert.True(Save.Success, Save.Error);
            Assert.False(W.IsDirty);
            Assert.False(W.FindTreeItem(FsNode.Path).RawExportStale);

            // Reopen in a new workspace and verify the filesystem survived the FIT rebuild.
            using var W2 = NewWorkspace();
            Assert.True(W2.OpenImage(Image).Success);
            var FsNode2 = FindByCategory(W2.Tree[0], ImageElementCategory.Filesystem);
            Assert.True(W2.OpenFsNode(FsNode2.Path).Success);
            Assert.Contains(W2.ListImageFs("/").Value, E => E.Name == "tree" && E.IsDirectory);
            Assert.Contains(W2.ListImageFs("/tree/sub").Value, E => E.Name == "b.txt" && E.Size == 1);
            Assert.Contains(W2.ListImageFs("/").Value, E => E.Name == "work" && E.IsDirectory);
            Assert.DoesNotContain(W2.ListImageFs("/work").Value, E => E.Name == "renamed.txt");
        }

        [Fact]
        public void ExportNode_And_ReplaceNode_RoundTrip()
        {
            var Image = BuildFit();
            using var W = NewWorkspace();
            Assert.True(W.OpenImage(Image).Success);

            var KernelNode = FindByCategory(W.Tree[0], ImageElementCategory.Kernel);
            var ExportedKernel = Path.Combine(Dir, "kernel.raw");
            var Export = W.ExportNode(KernelNode.Path, ExportedKernel);
            Assert.True(Export.Success, Export.Error);
            Assert.True(File.Exists(ExportedKernel));
            Assert.True(new FileInfo(ExportedKernel).Length > 0);

            // Replace the DTB node with a different DTB blob.
            var NewDtb = BuildDtb(BuildFdt("console=ttyAMA0,115200 root=/dev/sda1"));
            var NewDtbFile = Path.Combine(Dir, "new.dtb");
            File.WriteAllBytes(NewDtbFile, NewDtb);
            var DtbNode = FindByCategory(W.Tree[0], ImageElementCategory.Devtree);
            var Replace = W.ReplaceNode(DtbNode.Path, NewDtbFile);
            Assert.True(Replace.Success, Replace.Error);
            Assert.True(W.IsDirty);
            // Raw now holds the replacement blob, so exporting the node as-is is current.
            Assert.False(W.FindTreeItem(DtbNode.Path).RawExportStale);

            var Tree = W.GetDtbTree(DtbNode.Path);
            Assert.True(Tree.Success, Tree.Error);
            Assert.Equal("\"console=ttyAMA0,115200 root=/dev/sda1\"",
                Tree.Value.Children.First(C => C.Path == "/chosen").Properties.First(P => P.Name == "bootargs").Value);

            // A further in-memory DTB edit makes Raw stale again until the image is saved.
            Assert.True(W.SetDtbProperty("/chosen", "bootargs", "\"console=ttyAMA0,115200 root=/dev/sda1 quiet\"").Success);
            Assert.True(W.FindTreeItem(DtbNode.Path).RawExportStale);

            // Replace the root node is forbidden.
            Assert.False(W.ReplaceNode("", NewDtbFile).Success);

            var Save = W.SaveImage();
            Assert.True(Save.Success, Save.Error);

            using var W2 = NewWorkspace();
            Assert.True(W2.OpenImage(Image).Success);
            var DtbNode2 = FindByCategory(W2.Tree[0], ImageElementCategory.Devtree);
            var Tree2 = W2.GetDtbTree(DtbNode2.Path);
            Assert.True(Tree2.Success, Tree2.Error);
            var ExpectedBootArgs = "\"console=ttyAMA0,115200 root=/dev/sda1 quiet\"";
            Assert.Equal(ExpectedBootArgs,
                Tree2.Value.Children.First(C => C.Path == "/chosen").Properties.First(P => P.Name == "bootargs").Value);
        }

        [Fact]
        public void DropNode_RemovesChildFromDroppableContainer()
        {
            var Image = BuildFit();
            using var W = NewWorkspace();
            Assert.True(W.OpenImage(Image).Success);

            var DtbNode = FindByCategory(W.Tree[0], ImageElementCategory.Devtree);
            W.SelectNode(DtbNode.Path);
            Assert.True(W.CanDropSelectedNode);
            Assert.True(W.CanReplaceSelectedNode);
            Assert.True(WorkspaceActions.Find(WorkspaceActionIds.NodeDrop).IsAvailable(W));
            Assert.True(WorkspaceActions.Find(WorkspaceActionIds.NodeExportRaw).IsAvailable(W));

            var Drop = W.DropNode(DtbNode.Path);
            Assert.True(Drop.Success, Drop.Error);
            Assert.Null(FindByCategory(W.Tree[0], ImageElementCategory.Devtree));
            Assert.True(W.IsDirty);

            var Save = W.SaveImage();
            Assert.True(Save.Success, Save.Error);
            Assert.Null(FindByCategory(W.Tree[0], ImageElementCategory.Devtree));
            Assert.NotNull(FindByCategory(W.Tree[0], ImageElementCategory.Kernel));
            Assert.NotNull(FindByCategory(W.Tree[0], ImageElementCategory.Filesystem));

            using var W2 = NewWorkspace();
            Assert.True(W2.OpenImage(Image).Success);
            Assert.Null(FindByCategory(W2.Tree[0], ImageElementCategory.Devtree));
        }

        [Fact]
        public void SaveAs_WritesNewFile_AndMakesItCurrent()
        {
            var Image = BuildFit();
            using var W = NewWorkspace();
            Assert.True(W.OpenImage(Image).Success);
            var FsNodeForEdit = FindByCategory(W.Tree[0], ImageElementCategory.Filesystem);
            Assert.True(W.OpenFsNode(FsNodeForEdit.Path).Success);
            Assert.True(W.CreateImageFsDirectory("/", "saved_as").Success);

            var Target = Path.Combine(Dir, "copy.itb");
            var Res = W.SaveImage(Target);

            Assert.True(Res.Success, Res.Error);
            Assert.True(File.Exists(Target));
            Assert.Equal(Path.GetFullPath(Target), W.ImagePath);
            Assert.False(W.IsDirty);
            Assert.True(W.OpenFsNode(FindByCategory(W.Tree[0], ImageElementCategory.Filesystem).Path).Success);
            Assert.Contains(W.ListImageFs("/").Value, E => E.Name == "saved_as");
            // Original clean file was never modified by Save As.
            Assert.True(File.Exists(Image));
        }

        [Fact]
        public void ActionCatalog_CoversAllRequiredWorkflows()
        {
            var Ids = WorkspaceActions.All.Select(A => A.Id).ToHashSet();
            foreach (var Required in new[]
            {
                WorkspaceActionIds.ImageOpen, WorkspaceActionIds.ImageSave, WorkspaceActionIds.ImageSaveAs,
                WorkspaceActionIds.NodeExportRaw, WorkspaceActionIds.NodeReplace, WorkspaceActionIds.NodeDrop,
                WorkspaceActionIds.NodeOpen, WorkspaceActionIds.FsCopy, WorkspaceActionIds.FsMkdir,
                WorkspaceActionIds.FsDelete, WorkspaceActionIds.FsRename, WorkspaceActionIds.DtbSetProperty,
                WorkspaceActionIds.DtbAddProperty, WorkspaceActionIds.DtbDeleteProperty,
                WorkspaceActionIds.DtbAddNode, WorkspaceActionIds.DtbDeleteNode,
                WorkspaceActionIds.ServiceStart, WorkspaceActionIds.ServiceStop
            })
                Assert.Contains(Required, Ids);

            using var W = NewWorkspace();
            Assert.False(WorkspaceActions.Find(WorkspaceActionIds.NodeExportRaw).IsAvailable(W));
            Assert.True(WorkspaceActions.Find(WorkspaceActionIds.ImageOpen).IsAvailable(W));
            Assert.Contains("Ctrl+O", WorkspaceActions.FormatTitle(WorkspaceActionIds.ImageOpen));
        }

        [Fact]
        public void Services_WhenPluginsMissing_ReportUnavailableOrFailGracefully()
        {
            using var W = NewWorkspace();
            var Infos = W.GetServiceInfos();
            Assert.NotNull(Infos);
            Assert.True(W.OpenImage(BuildFit()).Success);
            var Start = W.StartService(new ServiceRequest { Name = "sftp", Port = 2222 });
            Assert.False(Start.Success);
            Assert.Contains("sftp", Start.Error);
        }

        [Fact]
        public void FsProperties_Cpio_EditsModeOwnerAndSpecialBits_AndReportsCapabilities()
        {
            var Image = BuildFit();
            using var W = NewWorkspace();
            Assert.True(W.OpenImage(Image).Success);
            var FsNode = FindByCategory(W.Tree[0], ImageElementCategory.Filesystem);
            Assert.True(W.OpenFsNode(FsNode.Path).Success);

            var Res = W.GetFsItemProperties("/hello.txt");
            Assert.True(Res.Success, Res.Error);
            var Props = Res.Value;
            Assert.Equal("hello.txt", Props.Name);
            Assert.Equal(0x1A4u, Props.Mode); // 0644
            // CPIO writer preserves POSIX mode/uid/gid, but not timestamps or xattrs.
            Assert.True(Props.Support.PosixMode);
            Assert.True(Props.Support.SpecialBits);
            Assert.True(Props.Support.Owner);
            Assert.False(Props.Support.Timestamps);
            Assert.False(Props.Support.Xattrs);
            Assert.Contains("cpio", Props.Support.Notes);

            const uint NewMode = 0x1EDu | 0x800u | 0x400u | 0x200u; // 07755: rwxr-xr-x + suid/sgid/sticky
            Props.Mode = NewMode;
            Props.User = 1000;
            Props.Group = 1001;
            var Set = W.SetFsItemProperties("/hello.txt", Props);
            Assert.True(Set.Success, Set.Error);
            Assert.True(W.FindTreeItem(FsNode.Path).RawExportStale);

            var After = W.GetFsItemProperties("/hello.txt");
            Assert.True(After.Success, After.Error);
            Assert.Equal(NewMode, After.Value.Mode);
            Assert.Equal(1000u, After.Value.User);
            Assert.Equal(1001u, After.Value.Group);

            var Save = W.SaveImage();
            Assert.True(Save.Success, Save.Error);
            Assert.True(W.OpenFsNode(FindByCategory(W.Tree[0], ImageElementCategory.Filesystem).Path).Success);
            var Persisted = W.GetFsItemProperties("/hello.txt");
            Assert.True(Persisted.Success, Persisted.Error);
            Assert.Equal(NewMode, Persisted.Value.Mode);
            Assert.Equal(1000u, Persisted.Value.User);
            Assert.Equal(1001u, Persisted.Value.Group);
        }

        [Fact]
        public void FsProperties_Ext4_PersistsTimesXattrsModeAndOwner()
        {
            var Fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ext4", "ext4-default.img.gz");
            Assert.True(File.Exists(Fixture), "ext4 fixture is missing: " + Fixture);

            var Copy = Path.Combine(Dir, "ext4-props.img.gz");
            File.Copy(Fixture, Copy);

            using var W = NewWorkspace();
            var Open = W.OpenImage(Copy);
            Assert.True(Open.Success, Open.Error);
            var FsNode = FindByCategory(W.Tree[0], ImageElementCategory.Filesystem);
            Assert.NotNull(FsNode);
            Assert.True(W.OpenFsNode(FsNode.Path).Success);
            var FilePath = FindFirstRegularFile(W);
            Assert.False(String.IsNullOrEmpty(FilePath), "ext4 fixture has no regular files");

            var Res = W.GetFsItemProperties(FilePath);
            Assert.True(Res.Success, Res.Error);
            var Props = Res.Value;
            Assert.True(Props.Support.PosixMode);
            Assert.True(Props.Support.Owner);
            Assert.True(Props.Support.Timestamps);
            Assert.True(Props.Support.Xattrs);
            Assert.Equal("", Props.Support.Notes);

            var Modified = new DateTime(2021, 2, 3, 4, 5, 6, DateTimeKind.Utc);
            var Created = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            var NewMode = (Props.Mode | 0x800u) & 0xFFFu; // add SUID
            Props.Mode = NewMode;
            Props.User = 123;
            Props.Group = 456;
            Props.Created = Created;
            Props.Modified = Modified;
            Props.Xattrs["user.nyafs_test"] = new byte[] { 0x01, 0x02, 0x00, 0xFF, 0x41 };
            var Set = W.SetFsItemProperties(FilePath, Props);
            Assert.True(Set.Success, Set.Error);

            // Edits go through the image build plan; changing a leaf also exposes the usual
            // stale raw-export warning until the image is saved (the root image itself never
            // sets it: exporting a dirty root rebuilds the image).
            if (!String.IsNullOrEmpty(FsNode.Path))
                Assert.True(W.FindTreeItem(FsNode.Path).RawExportStale);

            var Save = W.SaveImage();
            Assert.True(Save.Success, Save.Error);
            Assert.True(W.OpenFsNode(FindByCategory(W.Tree[0], ImageElementCategory.Filesystem).Path).Success);
            var After = W.GetFsItemProperties(FilePath);
            Assert.True(After.Success, After.Error);
            Assert.Equal(NewMode, After.Value.Mode);
            Assert.Equal(123u, After.Value.User);
            Assert.Equal(456u, After.Value.Group);
            // Universal readers produce Unspecified timestamps whose clock value is UTC.
            Assert.Equal(Modified, DateTime.SpecifyKind(After.Value.Modified, DateTimeKind.Utc));
            Assert.Equal(Created, DateTime.SpecifyKind(After.Value.Created, DateTimeKind.Utc));
            Assert.True(After.Value.Xattrs.ContainsKey("user.nyafs_test"));
            Assert.Equal(new byte[] { 0x01, 0x02, 0x00, 0xFF, 0x41 }, After.Value.Xattrs["user.nyafs_test"]);
        }

        [Fact]
        public void FsProperties_Validation_RejectsInvalidInputs()
        {
            var Image = BuildFit();
            using var W = NewWorkspace();
            Assert.True(W.OpenImage(Image).Success);
            Assert.True(W.OpenFsNode(FindByCategory(W.Tree[0], ImageElementCategory.Filesystem).Path).Success);
            Assert.False(W.GetFsItemProperties("/missing").Success);
            Assert.True(W.GetFsItemProperties("/hello.txt").Success);

            var Props = W.GetFsItemProperties("/hello.txt").Value;
            Props.Xattrs[""] = new byte[] { 1 };
            Assert.False(W.SetFsItemProperties("/hello.txt", Props).Success);
            Props.Xattrs.Clear();
            Assert.False(W.SetFsItemProperties("/missing", Props).Success);
            Assert.True(ImageWorkspace.TryParseDtbValue("\"a\", \"b\"", out var TextValue, out _));
            Assert.Equal(new byte[] { (byte)'a', 0, (byte)'b', 0 }, TextValue);
        }
    }
}
