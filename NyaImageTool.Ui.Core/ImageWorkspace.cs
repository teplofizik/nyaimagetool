using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Composite;
using NyaFs.ImageFormat.Elements.Kernel;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFs.Processor.Scripting.Commands;
using NyaImageTool.Ui.Core.Models;

namespace NyaImageTool.Ui.Core
{
    /// <summary>
    /// UI-agnostic facade over NyaFs for an image-editing application. It owns one
    /// <see cref="ImageProcessor"/>, the loaded build plan and the opened workflow
    /// contexts (filesystem editor, DTB editor, kernel view, network services).
    /// Every frontend (desktop, Android, tests) calls these methods; no Avalonia or
    /// other UI toolkit types appear in this library.
    /// </summary>
    public sealed partial class ImageWorkspace : IDisposable
    {
        private readonly ImageProcessor _processor;
        private ImageBuildPlan _plan;
        private ImageNode _inspectorTree;
        private string _imagePath = "";
        private string _forceFormat = "";
        private string _selectedPath = "";
        private string _fsNodePath;
        private string _dtbNodePath;
        private string _kernelNodePath;
        private ImageTreeItem[] _tree = Array.Empty<ImageTreeItem>();
        private readonly HashSet<string> _rawSynchronizedPaths = new HashSet<string>(StringComparer.Ordinal);
        private bool _disposed;

        /// <summary>Raised when the workspace state changed and views should refresh.</summary>
        public event Action Changed;

        /// <summary>Human-readable progress/informational messages.</summary>
        public event Action<string> Log;

        public string PluginDirectory { get; }
        public string ImagePath => _imagePath;
        public string ForceFormat => _forceFormat;
        public bool HasImage => !String.IsNullOrEmpty(_imagePath) && (_plan != null || _inspectorTree != null);
        public bool HasPlan => _plan != null;
        public bool IsLargeReadOnly => HasImage && (_plan == null);
        public bool IsDirty => _plan?.Root != null && (HasDirty(_plan.Root) || HasRemoved(_plan.Root));

        public string SelectedNodePath => _selectedPath;
        public IReadOnlyList<ImageTreeItem> Tree => _tree;

        public ImageWorkspace(WorkspaceOptions Options = null)
        {
            Options = Options ?? new WorkspaceOptions();
            PluginDirectory = Options.PluginDirectory;
            if (!Options.DisablePluginDiscovery && String.IsNullOrEmpty(PluginDirectory))
                PluginDirectory = PluginPaths.ResolvePluginDirectory();

            var Directories = String.IsNullOrEmpty(PluginDirectory)
                ? Array.Empty<string>()
                : new[] { PluginDirectory };

            var Parser = new ScriptParser(new ScriptBaseAll());
            _processor = new ImageProcessor(Parser, Directories, false);
        }

        private void Notify() => Changed?.Invoke();
        private void WriteLog(string Text) { if (!String.IsNullOrEmpty(Text)) Log?.Invoke(Text); }

        // ------------------------------------------------------------------ image lifecycle

        /// <summary>Open an image, auto-detecting the format or forcing a plugin format.</summary>
        public OperationResult OpenImage(string path, string forceFormat = null)
        {
            ThrowIfDisposed();
            if (String.IsNullOrWhiteSpace(path))
                return OperationResult.Fail("Не указан путь к файлу образа");

            string Full;
            try { Full = System.IO.Path.GetFullPath(path); }
            catch (Exception E) { return OperationResult.Fail($"Некорректный путь: {E.Message}"); }

            if (!File.Exists(Full))
                return OperationResult.Fail($"Файл не найден: {Full}");

            StopAllServicesInternal();
            ClearTftpMappingsInternal();
            ClearTemporaryFiles();
            _processor.Reset();
            _plan = null;
            _inspectorTree = null;
            _imagePath = Full;
            _forceFormat = NormalizeForceFormat(forceFormat);
            _selectedPath = "";
            _fsNodePath = null;
            _dtbNodePath = null;
            _kernelNodePath = null;
            _rawSynchronizedPaths.Clear();

            bool Loaded = false;
            string LoadError = null;
            try
            {
                using (var Data = ImageData.OpenFile(Full))
                {
                    var Pipeline = new ImagePipeline(_processor.Plugins, _processor.GetBlob());
                    Loaded = LoadImageData(Pipeline, Data, _forceFormat);
                    if (!Loaded)
                        LoadError = "Формат не распознан или образ не удалось загрузить";

                    if (Loaded)
                    {
                        _plan = _processor.GetBlob().BuildPlan;
                        if (_plan == null)
                        {
                            // Huge store-backed image: no byte[] plan, but the inspector tree
                            // is still available for read-only browsing/export.
                            try
                            {
                                _inspectorTree = new ImageInspector(_processor.Plugins)
                                    .Inspect(System.IO.Path.GetFileName(Full), Data, Full, _forceFormat);
                            }
                            catch
                            {
                                _inspectorTree = null;
                            }
                        }
                    }
                }
            }
            catch (Exception E)
            {
                Loaded = false;
                LoadError = E.Message;
            }

            if (!Loaded || ((_plan == null) && (_inspectorTree == null)))
            {
                _processor.Reset();
                _plan = null;
                _inspectorTree = null;
                _imagePath = "";
                _forceFormat = "";
                RefreshTree();
                Notify();
                return OperationResult.Fail(LoadError ?? "Не удалось открыть образ");
            }

            _selectedPath = "";
            _processor.ActiveNode = IsEditableNode(_plan?.Root) ? _plan.Root : null;
            _kernelNodePath = _plan?.Root?.Kernel != null ? "" : null;
            RefreshTree();
            Notify();

            var Message = $"Открыт образ: {System.IO.Path.GetFileName(Full)}" +
                (_plan == null ? " (большой образ, только чтение/экспорт)" : "");
            WriteLog(Message);
            return OperationResult.Ok(Message);
        }

        private bool LoadImageData(ImagePipeline pipeline, ImageData data, string forceFormat)
        {
            if (String.IsNullOrEmpty(forceFormat))
                return pipeline.Load(data);

            if (_processor.Plugins.ResolveImage(forceFormat) != null)
                return pipeline.Load(data, forceFormat);

            var Fs = _processor.Plugins.ResolveFilesystem(forceFormat);
            if (Fs != null)
                return pipeline.Load(data, ImageKind.Filesystem, Fs.Format);

            var Kernel = _processor.Plugins.GetKernelByFormat(forceFormat);
            if (Kernel != null)
                return pipeline.Load(data, ImageKind.Kernel, Kernel.Format);

            var Dtb = _processor.Plugins.GetDtbByFormat(forceFormat);
            if (Dtb != null)
                return pipeline.Load(data, ImageKind.Devtree, Dtb.Format);

            // Unknown alias: let the pipeline try it as a container name.
            return pipeline.Load(data, forceFormat);
        }

        private static string NormalizeForceFormat(string Format)
        {
            var F = (Format ?? "").Trim();
            if ((F.Length == 0) || F.Equals("auto", StringComparison.OrdinalIgnoreCase) ||
                F.Equals("detect", StringComparison.OrdinalIgnoreCase))
                return "";

            return F;
        }

        /// <summary>Formats offered by the "force format" picker: auto + loaded plugins.</summary>
        public IReadOnlyList<FormatOption> GetFormatOptions()
        {
            var Result = new List<FormatOption>
            {
                new FormatOption { Value = "auto", Title = "Автоопределение", Category = "auto" }
            };
            var Seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "auto" };

            void Add(string Value, string Title, string Category)
            {
                if (String.IsNullOrWhiteSpace(Value) || !Seen.Add(Value))
                    return;
                Result.Add(new FormatOption { Value = Value, Title = Title, Category = Category });
            }

            foreach (var Image in _processor.Plugins.GetImages().OrderBy(I => I.Format, StringComparer.OrdinalIgnoreCase))
                Add(Image.Format, $"Контейнер · {Image.Format}", "container");

            foreach (var Fs in _processor.Plugins.GetFilesystems().OrderBy(F => F.Format, StringComparer.OrdinalIgnoreCase))
                Add(Fs.Format, $"ФС · {Fs.Format}", "fs");

            foreach (var Kernel in _processor.Plugins.GetKernels().OrderBy(K => K.Format, StringComparer.OrdinalIgnoreCase))
                Add(Kernel.Format, $"Ядро · {Kernel.Format}", "kernel");

            foreach (var Dtb in _processor.Plugins.GetDtbs().OrderBy(D => D.Format, StringComparer.OrdinalIgnoreCase))
                Add(Dtb.Format, $"DTB · {Dtb.Format}", "dtb");

            return Result;
        }

        public OperationResult RefreshImage()
        {
            if (!HasImage)
                return OperationResult.Fail("Образ не открыт");
            return OpenImage(_imagePath, _forceFormat);
        }

        public OperationResult CloseImage()
        {
            ThrowIfDisposed();
            StopAllServicesInternal();
            ClearTftpMappingsInternal();
            _processor.Reset();
            _plan = null;
            _inspectorTree = null;
            _imagePath = "";
            _forceFormat = "";
            _selectedPath = "";
            _fsNodePath = null;
            _dtbNodePath = null;
            _kernelNodePath = null;
            _rawSynchronizedPaths.Clear();
            ClearTemporaryFiles();
            RefreshTree();
            Notify();
            return OperationResult.Ok("Образ закрыт");
        }

        /// <summary>
        /// Save the edited image. If <paramref name="destination"/> differs from the current
        /// file, the image is written there and becomes the new current file. Rebuilds go
        /// through a temporary file first so a failed build never corrupts the source.
        /// </summary>
        public OperationResult SaveImage(string destination = null)
        {
            ThrowIfDisposed();
            if (!HasImage)
                return OperationResult.Fail("Образ не открыт");
            if (_plan == null)
                return OperationResult.Fail("Образ слишком велик для пересборки (нет build plan); доступны только просмотр и экспорт");

            string Dest;
            try
            {
                Dest = String.IsNullOrWhiteSpace(destination) ? _imagePath : System.IO.Path.GetFullPath(destination);
            }
            catch (Exception E)
            {
                return OperationResult.Fail($"Некорректный путь сохранения: {E.Message}");
            }

            bool SameFile = String.Equals(Dest, _imagePath, StringComparison.OrdinalIgnoreCase);
            if (SameFile && !IsDirty)
                return OperationResult.Ok("Изменений нет — файл уже актуален");

            string Temp = null;
            try
            {
                var Dir = System.IO.Path.GetDirectoryName(Dest);
                if (!String.IsNullOrEmpty(Dir) && !Directory.Exists(Dir))
                    Directory.CreateDirectory(Dir);

                if (!IsDirty)
                {
                    if (!SameFile)
                        File.Copy(_imagePath, Dest, true);
                }
                else
                {
                    var Name = System.IO.Path.GetFileNameWithoutExtension(Dest);
                    var Ext = System.IO.Path.GetExtension(Dest);
                    Temp = System.IO.Path.Combine(Dir ?? ".", $".{Name}.{Guid.NewGuid():N}.tmp{Ext}");

                    var Step = new Store.StoreScriptStep(Temp, "auto", null);
                    var Res = Step.Exec(_processor);
                    if ((Res.Status == ScriptStepStatus.Error) || !File.Exists(Temp))
                    {
                        var Error = String.IsNullOrWhiteSpace(Res.Text) ? "Пересборка образа не удалась" : Res.Text;
                        TryDelete(Temp);
                        return OperationResult.Fail(Error);
                    }

                    File.Move(Temp, Dest, true);
                    Temp = null;
                }
            }
            catch (Exception E)
            {
                TryDelete(Temp);
                return OperationResult.Fail($"Сохранение не удалось: {E.Message}");
            }
            finally
            {
                TryDelete(Temp);
            }

            var SavedForce = _forceFormat;
            var Reopen = OpenImage(Dest, SavedForce);
            if (!Reopen.Success)
                return OperationResult.Fail($"Файл записан, но не удалось перечитать его: {Reopen.Error}");

            var Message = $"Сохранено: {Dest}";
            WriteLog(Message);
            return OperationResult.Ok(Message);
        }

        // ------------------------------------------------------------------ tree / selection

        public void SelectNode(string nodePath)
        {
            ThrowIfDisposed();
            if (_plan == null)
            {
                _selectedPath = FindTreeItem(nodePath)?.Path ?? "";
                return;
            }

            var Node = ResolveNode(nodePath);
            _selectedPath = Node?.Path ?? "";
            _processor.ActiveNode = IsEditableNode(Node) ? Node : null;
        }

        private static bool IsEditableNode(NyaFs.ImageFormat.ImageBuildNode Node) =>
            (Node != null) && ((Node.Fs != null) || (Node.Kernel != null) || (Node.Dtb != null));

        private NyaFs.ImageFormat.ImageBuildNode ResolveNode(string nodePath)
        {
            if (_plan?.Root == null)
                return null;
            if (String.IsNullOrEmpty(nodePath))
                return _plan.Root;
            return _plan.Find(nodePath);
        }

        public ImageTreeItem SelectedItem => FindTreeItem(_selectedPath);

        public ImageTreeItem FindTreeItem(string nodePath)
        {
            var Target = (nodePath ?? "").Trim('/');
            ImageTreeItem Search(ImageTreeItem Item)
            {
                if (String.Equals(Item.Path, Target, StringComparison.Ordinal))
                    return Item;
                foreach (var Child in Item.Children)
                {
                    var Res = Search(Child);
                    if (Res != null)
                        return Res;
                }
                return null;
            }

            foreach (var Root in _tree)
            {
                var Res = Search(Root);
                if (Res != null)
                    return Res;
            }
            return null;
        }

        public bool HasSelectedNode => HasImage && (SelectedItem != null);
        public bool CanReplaceSelectedNode => SelectedItem?.CanReplace == true;
        public bool CanDropSelectedNode => SelectedItem?.CanDrop == true;
        public bool CanOpenSelectedFilesystem => SelectedItem?.CanOpenFilesystem == true;
        public bool CanOpenSelectedNode =>
            (SelectedItem?.CanOpenFilesystem == true) ||
            (SelectedItem?.CanInspectKernel == true) ||
            (SelectedItem?.CanOpenDevtree == true);

        private void RefreshTree()
        {
            _tree = BuildTree();
        }

        private ImageTreeItem[] BuildTree()
        {
            if (_plan?.Root != null)
                return new[] { BuildPlanItem(_plan.Root, true, null) };

            if (_inspectorTree != null)
                return new[] { BuildInspectItem(_inspectorTree, true) };

            return Array.Empty<ImageTreeItem>();
        }

        private ImageTreeItem BuildPlanItem(NyaFs.ImageFormat.ImageBuildNode Node, bool IsRoot, NyaFs.ImageFormat.ImageBuildNode Parent)
        {
            var ActiveChildren = Node.Children.Where(C => !C.Removed).ToArray();
            var Children = ActiveChildren.Select(C => BuildPlanItem(C, false, Node)).ToArray();
            bool HasChildren = Children.Length > 0;
            bool Leaf = !HasChildren;
            bool Editable = (Node.Fs != null) || (Node.Kernel != null) || (Node.Dtb != null);
            bool CanReplace = !IsRoot && (Editable || ((Node.Raw != null) && Leaf));

            return new ImageTreeItem
            {
                Name = IsRoot ? System.IO.Path.GetFileName(_imagePath) : Node.Name,
                Path = Node.Path ?? "",
                Kind = Node.Kind.ToString(),
                Format = Node.Format ?? "",
                Compression = Node.Compression.ToString(),
                Container = Node.Container ?? "",
                Description = Node.Description ?? "",
                Architecture = Node.Info?.Architecture.ToString() ?? "",
                OperatingSystem = Node.Info?.OperatingSystem.ToString() ?? "",
                ImageType = Node.Info?.Type.ToString() ?? "",
                Category = ClassifyCategory(Node.Kind, Node.Format, HasChildren),
                Size = Node.Raw?.LongLength ?? 0,
                Offset = Node.Offset ?? -1,
                IsContainer = HasChildren,
                IsDirty = Node.Dirty || Node.Removed,
                CanReplace = CanReplace,
                CanDrop = !IsRoot && (Parent?.DropChildren == true),
                CanOpenFilesystem = Node.Fs != null,
                CanInspectKernel = Node.Kernel?.Loaded == true,
                CanOpenDevtree = Node.Dtb?.Loaded == true,
                RawExportStale = !IsRoot && Node.Dirty && !Node.Removed && (Node.Raw != null) &&
                    !_rawSynchronizedPaths.Contains(Node.Path ?? ""),
                Children = Children
            };
        }

        private ImageTreeItem BuildInspectItem(ImageNode Node, bool IsRoot)
        {
            var Children = Node.Children.Select(C => BuildInspectItem(C, false)).ToArray();
            bool HasChildren = Children.Length > 0;
            return new ImageTreeItem
            {
                Name = IsRoot ? System.IO.Path.GetFileName(_imagePath) : Node.Name,
                Path = Node.Path ?? "",
                Kind = Node.Kind.ToString(),
                Format = Node.Format ?? "",
                Compression = Node.Compression.ToString(),
                Container = Node.Container ?? "",
                Description = Node.Description ?? "",
                Architecture = Node.Info?.Architecture.ToString() ?? "",
                OperatingSystem = Node.Info?.OperatingSystem.ToString() ?? "",
                ImageType = Node.Info?.Type.ToString() ?? "",
                Category = ClassifyCategory(Node.Kind, Node.Format, HasChildren),
                Size = Node.Size,
                Offset = Node.Offset,
                IsContainer = HasChildren,
                CanReplace = false,
                CanDrop = false,
                CanOpenFilesystem = Node.Kind == ImageKind.Filesystem,
                CanInspectKernel = Node.Kind == ImageKind.Kernel,
                CanOpenDevtree = Node.Kind == ImageKind.Devtree,
                Children = Children
            };
        }

        private static readonly HashSet<string> BootloaderFormats = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "fit", "uimage", "legacy", "android", "cimg", "rkfw", "rkboot", "zynq-boot", "ti-mlo",
            "bmu", "mtk", "dhtb", "bootldr", "sbf", "babe", "spd-pac", "nb0", "imx", "imx8", "imx8m",
            "amlogic-burn", "sunxi-egon", "egon", "uboot", "env", "bflt"
        };

        private static ImageElementCategory ClassifyCategory(ImageKind Kind, string Format, bool HasChildren)
        {
            switch (Kind)
            {
                case ImageKind.Filesystem: return ImageElementCategory.Filesystem;
                case ImageKind.Kernel: return ImageElementCategory.Kernel;
                case ImageKind.Devtree: return ImageElementCategory.Devtree;
            }

            var FormatName = (Format ?? "").Trim();
            if (HasChildren || !String.IsNullOrEmpty(FormatName))
            {
                if (BootloaderFormats.Contains(FormatName))
                    return ImageElementCategory.Bootloader;
            }

            return HasChildren ? ImageElementCategory.Container : ImageElementCategory.Raw;
        }

        private static bool HasDirty(NyaFs.ImageFormat.ImageBuildNode Node)
        {
            if (Node == null) return false;
            if (Node.Dirty) return true;
            foreach (var Child in Node.Children)
                if (HasDirty(Child))
                    return true;
            return false;
        }

        private static bool HasRemoved(NyaFs.ImageFormat.ImageBuildNode Node)
        {
            if (Node == null) return false;
            if (Node.Removed) return true;
            foreach (var Child in Node.Children)
                if (HasRemoved(Child))
                    return true;
            return false;
        }

        // ------------------------------------------------------------------ node export / replace / drop

        /// <summary>
        /// Export a node payload as stored (raw, before transparent decompression). The root
        /// node exports the full image: the original file when clean or a rebuilt image when dirty.
        /// </summary>
        public OperationResult ExportNode(string nodePath, string destination)
        {
            ThrowIfDisposed();
            if (!HasImage)
                return OperationResult.Fail("Образ не открыт");
            if (String.IsNullOrWhiteSpace(destination))
                return OperationResult.Fail("Не указан файл назначения");

            try
            {
                var Dest = System.IO.Path.GetFullPath(destination);
                var Dir = System.IO.Path.GetDirectoryName(Dest);
                if (!String.IsNullOrEmpty(Dir) && !Directory.Exists(Dir))
                    Directory.CreateDirectory(Dir);

                if (String.IsNullOrEmpty(nodePath))
                {
                    // Exporting the root is either the current file or the rebuilt image.
                    if (IsDirty)
                        return SaveImageToFile(Dest);
                    if (!String.Equals(Dest, _imagePath, StringComparison.OrdinalIgnoreCase))
                        File.Copy(_imagePath, Dest, true);
                    return OperationResult.Ok($"Корневой узел экспортирован: {Dest}");
                }

                if (_plan != null)
                {
                    var Node = _plan.Find(nodePath);
                    if (Node == null)
                        return OperationResult.Fail($"Узел '{nodePath}' не найден в плане сборки");
                    if (Node.Raw != null)
                    {
                        File.WriteAllBytes(Dest, Node.Raw);
                        return OperationResult.Ok($"Узел '{nodePath}' экспортирован ({Node.Raw.Length} байт)");
                    }
                }

                // Fallback (large/read-only image or a node without cached raw bytes): locate in
                // the original file and stream the payload without loading extra copies.
                using (var Data = ImageData.OpenFile(_imagePath))
                {
                    var Located = new ImageInspector(_processor.Plugins).Locate(Data, nodePath);
                    if (Located?.Data == null)
                        return OperationResult.Fail($"Узел '{nodePath}' не найден в образе");

                    using (var Output = File.Create(Dest))
                        Located.Data.CopyTo(Output);

                    return OperationResult.Ok($"Узел '{nodePath}' экспортирован ({Located.Data.Length} байт)");
                }
            }
            catch (Exception E)
            {
                return OperationResult.Fail($"Экспорт не удался: {E.Message}");
            }
        }

        private OperationResult SaveImageToFile(string Destination)
        {
            var Current = _imagePath;
            // SaveImage also reopens the destination as the current image; exporting a root
            // node should not switch the open file, so build separately here.
            if (_plan == null)
                return OperationResult.Fail("Образ слишком велик для пересборки");
            var Temp = Destination + "." + Guid.NewGuid().ToString("N") + ".tmp" +
                System.IO.Path.GetExtension(Destination);
            try
            {
                var Step = new Store.StoreScriptStep(Temp, "auto", null);
                var Res = Step.Exec(_processor);
                if ((Res.Status == ScriptStepStatus.Error) || !File.Exists(Temp))
                    return OperationResult.Fail(String.IsNullOrWhiteSpace(Res.Text) ? "Пересборка образа не удалась" : Res.Text);
                File.Move(Temp, Destination, true);
                return OperationResult.Ok($"Образ экспортирован: {Destination}");
            }
            catch (Exception E)
            {
                return OperationResult.Fail($"Экспорт корня не удался: {E.Message}");
            }
            finally
            {
                TryDelete(Temp);
            }
        }

        /// <summary>
        /// Replace a leaf node with a blob from a local file (optionally a sub-node of that file).
        /// Uses the same rules as the scripted `import` command and marks the plan dirty.
        /// </summary>
        public OperationResult ReplaceNode(string nodePath, string sourceFile, string sourceSubPath = "")
        {
            ThrowIfDisposed();
            if (!HasImage)
                return OperationResult.Fail("Образ не открыт");
            if (_plan == null)
                return OperationResult.Fail("Образ открыт только для чтения (нет build plan)");
            if (String.IsNullOrEmpty(nodePath))
                return OperationResult.Fail("Нельзя заменить корневой узел; используйте «Открыть образ»");
            if (String.IsNullOrWhiteSpace(sourceFile))
                return OperationResult.Fail("Не указан файл-источник");

            var Target = _plan.Find(nodePath);
            if (Target == null)
                return OperationResult.Fail($"Узел '{nodePath}' не найден");
            var Item = FindTreeItem(nodePath);
            if ((Item == null) || !Item.CanReplace)
                return OperationResult.Fail($"Узел '{nodePath}' нельзя заменить (это контейнер или неподдерживаемый тип)");

            try
            {
                var OldFormat = Target.Format;
                var Step = new Import.ImportScriptStep(sourceFile, sourceSubPath ?? "", nodePath);
                var Res = Step.Exec(_processor);
                if (Res.Status == ScriptStepStatus.Error)
                    return OperationResult.Fail(Res.Text ?? "Замена узла не удалась");

                // Import creates fresh element objects for the new payload. Raw blobs carry
                // no arch/os metadata, so keep the target's metadata and format when the
                // source did not provide them (otherwise a rebuilt FIT/Android image loses
                // the arch/os properties required by its readers).
                if (String.IsNullOrEmpty(Target.Format) && !String.IsNullOrEmpty(OldFormat))
                    Target.Format = OldFormat;
                var Info = Target.Info ?? new NyaFs.ImageFormat.Types.ImageInfo();
                Target.Info = Info;
                if (Target.Dtb != null)
                {
                    Target.Dtb.Info = Info;
                    if (String.IsNullOrEmpty(Target.Dtb.DevtreeFormat))
                        Target.Dtb.DevtreeFormat = "dtb";
                }
                if (Target.Fs != null)
                    Target.Fs.Info = Info;
                if (Target.Kernel != null)
                    Target.Kernel.Info = Info;

                _selectedPath = nodePath;
                _processor.ActiveNode = IsEditableNode(Target) ? Target : null;
                // Import rewrote Raw from the new payload, so exporting this node as-is
                // yields the replacement blob until a deeper edit dirties it again.
                _rawSynchronizedPaths.Add(nodePath);
                // A replaced filesystem/devtree invalidates any open editor context.
                if (String.Equals(_fsNodePath, nodePath, StringComparison.Ordinal))
                    _fsNodePath = nodePath;
                if (String.Equals(_dtbNodePath, nodePath, StringComparison.Ordinal))
                    _dtbNodePath = nodePath;
                RefreshTree();
                Notify();
                var Message = $"Узел '{nodePath}' заменён: {Res.Text}";
                WriteLog(Message);
                return OperationResult.Ok(Message);
            }
            catch (Exception E)
            {
                return OperationResult.Fail($"Замена узла не удалась: {E.Message}");
            }
        }

        /// <summary>Drop a child node from a container that supports rebuild-without-child.</summary>
        public OperationResult DropNode(string nodePath)
        {
            ThrowIfDisposed();
            if (_plan == null)
                return OperationResult.Fail("Образ не открыт или открыт только для чтения");
            if (String.IsNullOrEmpty(nodePath))
                return OperationResult.Fail("Нельзя удалить корневой узел");

            var Node = _plan.Find(nodePath);
            if (Node == null)
                return OperationResult.Fail($"Узел '{nodePath}' не найден");
            var Parent = _plan.ParentOf(Node);
            if ((Parent == null) || !Parent.DropChildren)
                return OperationResult.Fail("Этот контейнер не поддерживает удаление дочерних узлов");

            _plan.Remove(Node);
            MarkRawStale(Node.Path);
            _selectedPath = "";
            _processor.ActiveNode = IsEditableNode(_plan.Root) ? _plan.Root : null;
            if (String.Equals(_fsNodePath, nodePath, StringComparison.Ordinal)) _fsNodePath = null;
            if (String.Equals(_dtbNodePath, nodePath, StringComparison.Ordinal)) _dtbNodePath = null;
            if (String.Equals(_kernelNodePath, nodePath, StringComparison.Ordinal)) _kernelNodePath = null;
            RefreshTree();
            Notify();

            var Message = $"Узел '{Node.Name}' будет исключён при следующей сборке";
            WriteLog(Message);
            return OperationResult.Ok(Message);
        }

        // ------------------------------------------------------------------ kernel info

        public OperationResult<KernelInfoView> GetKernelInfo(string nodePath)
        {
            ThrowIfDisposed();
            if (!HasImage)
                return OperationResult<KernelInfoView>.Fail("Образ не открыт");

            NyaFs.ImageFormat.ImageBuildNode Node;
            LinuxKernel Kernel;
            if (_plan != null)
            {
                Node = ResolveNode(nodePath);
                Kernel = Node?.Kernel;
            }
            else
            {
                // Read-only large image: load the kernel node on demand.
                Node = null;
                var Inspector = new ImageInspector(_processor.Plugins);
                using (var Data = ImageData.OpenFile(_imagePath))
                {
                    var Located = Inspector.Locate(Data, nodePath);
                    if (Located?.Content == null)
                        return OperationResult<KernelInfoView>.Fail("Узел ядра не найден или слишком велик");
                    Kernel = new LinuxKernel { Image = Located.Content };
                }
            }

            if ((Kernel == null) || !Kernel.Loaded)
                return OperationResult<KernelInfoView>.Fail("Выбранный узел не является загруженным ядром");

            var Details = Kernel.Details;
            if (Details == null)
                return OperationResult<KernelInfoView>.Fail("Не удалось разобрать ядро");

            _kernelNodePath = nodePath ?? "";
            var Info = Kernel.Info ?? new NyaFs.ImageFormat.Types.ImageInfo();
            var View = new KernelInfoView
            {
                Banner = Details.Banner ?? "",
                Version = Details.Version ?? "",
                Build = Details.Build ?? "",
                VerMagic = Details.VerMagic ?? "",
                CommandLine = Details.CommandLine ?? "",
                Config = Details.Config ?? "",
                ConfigLineCount = Details.ConfigLineCount,
                Features = Details.Features != null ? Details.Features.ToArray() : Array.Empty<string>(),
                HasConfig = Details.HasConfig,
                HasInitramfs = Details.HasInitramfs,
                InitramfsCompression = Details.InitramfsCompression ?? "",
                InitramfsOffset = Details.InitramfsOffset,
                InitramfsSize = Details.InitramfsSize,
                InitramfsFiles = Details.InitramfsFiles,
                Architecture = Info.Architecture.ToString(),
                OperatingSystem = Info.OperatingSystem.ToString(),
                Type = Info.Type.ToString(),
                Compression = Info.Compression.ToString(),
                Format = Kernel.KernelFormat ?? "",
                LoadAddress = Info.DataLoadAddress,
                EntryPoint = Info.EntryPointAddress
            };

            return OperationResult<KernelInfoView>.Ok(View);
        }

        public OperationResult ExportKernelConfig(string destination)
        {
            var Details = GetOpenedKernelDetails();
            if (Details == null)
                return OperationResult.Fail("Ядро не открыто");
            if (!Details.HasConfig)
                return OperationResult.Fail("В ядре нет встроенного .config (CONFIG_IKCONFIG отключён)");
            return WriteTextFile(destination, Details.Config, "Конфигурация ядра экспортирована");
        }

        public OperationResult ExportKernelInitramfs(string destination)
        {
            var Details = GetOpenedKernelDetails();
            if (Details == null)
                return OperationResult.Fail("Ядро не открыто");
            if (!Details.HasInitramfs)
                return OperationResult.Fail("В ядре нет встроенного initramfs");
            try
            {
                var Dest = System.IO.Path.GetFullPath(destination);
                var Dir = System.IO.Path.GetDirectoryName(Dest);
                if (!String.IsNullOrEmpty(Dir) && !Directory.Exists(Dir))
                    Directory.CreateDirectory(Dir);
                File.WriteAllBytes(Dest, Details.Initramfs);
                return OperationResult.Ok($"Initramfs экспортирован: {Dest} ({Details.Initramfs.Length} байт)");
            }
            catch (Exception E)
            {
                return OperationResult.Fail($"Экспорт initramfs не удался: {E.Message}");
            }
        }

        private NyaFs.ImageFormat.Elements.Kernel.KernelDetails GetOpenedKernelDetails()
        {
            if (_plan == null || _kernelNodePath == null)
                return null;
            var Node = ResolveNode(_kernelNodePath);
            return Node?.Kernel?.Details;
        }

        private static OperationResult WriteTextFile(string destination, string text, string successMessage)
        {
            if (String.IsNullOrWhiteSpace(destination))
                return OperationResult.Fail("Не указан файл назначения");
            try
            {
                var Dest = System.IO.Path.GetFullPath(destination);
                var Dir = System.IO.Path.GetDirectoryName(Dest);
                if (!String.IsNullOrEmpty(Dir) && !Directory.Exists(Dir))
                    Directory.CreateDirectory(Dir);
                File.WriteAllText(Dest, text, new System.Text.UTF8Encoding(false));
                return OperationResult.Ok($"{successMessage}: {Dest}");
            }
            catch (Exception E)
            {
                return OperationResult.Fail($"Запись файла не удалась: {E.Message}");
            }
        }

        // ------------------------------------------------------------------ helpers / lifecycle

        /// <summary>
        /// Mark the node and all its ancestors as having Raw out of sync with the in-memory
        /// edits (new raw bytes are produced only when the image is rebuilt on save).
        /// </summary>
        private void MarkRawStale(string path)
        {
            var P = (path ?? "").Trim('/');
            while (true)
            {
                _rawSynchronizedPaths.Remove(P);
                if (P.Length == 0) break;
                var Slash = P.LastIndexOf('/');
                P = Slash < 0 ? "" : P.Substring(0, Slash);
            }
        }

        private static void TryDelete(string path)
        {
            if (String.IsNullOrEmpty(path)) return;
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(ImageWorkspace));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { StopAllServicesInternal(); } catch { }
            try { _processor.Reset(); } catch { }
            ClearTemporaryFiles();
        }
    }
}
