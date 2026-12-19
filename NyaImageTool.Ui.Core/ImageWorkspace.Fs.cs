using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Helper;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using NyaImageTool.Ui.Core.Models;
using FsDir = NyaFs.Filesystem.Universal.Items.Dir;
using FsFile = NyaFs.Filesystem.Universal.Items.File;
using FsChar = NyaFs.Filesystem.Universal.Items.Char;
using FsBlock = NyaFs.Filesystem.Universal.Items.Block;
using FsItem = NyaFs.Filesystem.Universal.FilesystemItem;
using FsSymLink = NyaFs.Filesystem.Universal.Items.SymLink;
using FsType = NyaFs.Filesystem.Universal.Types.FilesystemItemType;
using LinuxFs = NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem;

namespace NyaImageTool.Ui.Core
{
    public sealed partial class ImageWorkspace
    {
        private const uint DefaultFileMode = 0x1A4; // 0644
        private const uint DefaultDirMode = 0x1ED;  // 0755

        // ------------------------------------------------------------------ opened image filesystem

        public bool HasOpenedFilesystem => (GetOpenedFsNode()?.Fs != null);

        public string OpenedFilesystemNodePath => _fsNodePath;

        private NyaFs.ImageFormat.ImageBuildNode GetOpenedFsNode()
        {
            if ((_plan == null) || (_fsNodePath == null))
                return null;
            var Node = ResolveNode(_fsNodePath);
            return (Node?.Fs != null) ? Node : null;
        }

        /// <summary>Select a filesystem node of the loaded image and make it the active FS context.</summary>
        public OperationResult OpenFsNode(string nodePath)
        {
            ThrowIfDisposed();
            if (!HasImage)
                return OperationResult.Fail("Образ не открыт");
            if (_plan == null)
                return OperationResult.Fail("Редактирование ФС недоступно для образа без build plan");

            var Node = ResolveNode(nodePath);
            if (Node?.Fs == null)
                return OperationResult.Fail("Выбранный узел не является файловой системой");

            _fsNodePath = Node.Path ?? "";
            _processor.ActiveNode = Node;
            Notify();
            return OperationResult.Ok($"Открыта ФС: {Node.Path} [{Node.Format}]");
        }

        private OperationResult<LinuxFs> GetFs(out NyaFs.ImageFormat.ImageBuildNode PlanNode, out string Error)
        {
            Error = null;
            PlanNode = GetOpenedFsNode();
            if (PlanNode == null)
            {
                Error = "Файловая система не открыта (сначала выберите узел ФС и откройте редактор)";
                return OperationResult<LinuxFs>.Fail(Error);
            }
            return OperationResult<LinuxFs>.Ok(PlanNode.Fs);
        }

        private void MarkFsDirty(NyaFs.ImageFormat.ImageBuildNode PlanNode)
        {
            _processor.ActiveNode = PlanNode;
            _processor.MarkDirty(NyaFs.ImageFormat.ImageKind.Filesystem);
            MarkRawStale(PlanNode.Path);
            RefreshTree();
            Notify();
        }

        // ------------------------------------------------------------------ image filesystem paths

        public static string NormalizeFsPath(string path)
        {
            var P = (path ?? "").Trim().Replace('\\', '/');
            if (P.Length == 0) return "/";
            if (!P.StartsWith("/", StringComparison.Ordinal)) P = "/" + P;
            while (P.Contains("//")) P = P.Replace("//", "/");
            if (P.Length > 1) P = P.TrimEnd('/');
            return P;
        }

        private static string FsRelPath(string absolutePath)
        {
            var P = NormalizeFsPath(absolutePath);
            return (P == "/") ? "" : P.Substring(1);
        }

        private static string CombineFsPath(string dirAbs, string name)
        {
            var Rel = FsRelPath(dirAbs);
            return (Rel.Length == 0) ? "/" + name : "/" + Rel + "/" + name;
        }

        private static string ParentFsPath(string absolutePath)
        {
            var P = NormalizeFsPath(absolutePath);
            if (P == "/") return "/";
            var Idx = P.LastIndexOf('/');
            return (Idx <= 0) ? "/" : P.Substring(0, Idx);
        }

        /// <summary>Absolute parent path of an image filesystem directory ("/" for the root).</summary>
        public static string GetParentFsPath(string absolutePath) => ParentFsPath(absolutePath);

        private static bool IsValidName(string name, out string error)
        {
            error = null;
            if (String.IsNullOrWhiteSpace(name))
            {
                error = "Имя не может быть пустым";
                return false;
            }
            if ((name == ".") || (name == ".."))
            {
                error = "Недопустимое имя";
                return false;
            }
            if (name.IndexOfAny(new[] { '/', '\\', '\0' }) >= 0)
            {
                error = "Имя не должно содержать '/' или '\\'";
                return false;
            }
            return true;
        }

        // ------------------------------------------------------------------ image filesystem listing

        public OperationResult<FsEntry[]> ListImageFs(string dirPath)
        {
            ThrowIfDisposed();
            var Res = GetFs(out _, out var Error);
            if (!Res.Success) return OperationResult<FsEntry[]>.Fail(Error);

            var Fs = Res.Value;
            var Path = NormalizeFsPath(dirPath);
            try
            {
                var Dir = Fs.GetDirectory(Path);
                if (Dir == null)
                    return OperationResult<FsEntry[]>.Fail($"Каталог '{Path}' не найден");

                var Entries = Dir.Items.Select(Item =>
                {
                    var Name = Item.ShortFilename;
                    var Entry = new FsEntry
                    {
                        Name = Name,
                        FullPath = CombineFsPath(Path, Name),
                        IsDirectory = Item.ItemType == FsType.Directory,
                        IsSymLink = Item.ItemType == FsType.SymLink,
                        Type = Item.ItemType.ToString(),
                        Size = Item.Size,
                        Mode = Item.Mode & 0xFFF,
                        ModeText = FsHelper.GetModeString(Item.Mode),
                        User = Item.User,
                        Group = Item.Group,
                        Modified = Item.Modified
                    };
                    if (Item is FsSymLink Link)
                        Entry.Target = Link.Target ?? "";
                    return Entry;
                })
                .OrderByDescending(E => E.IsDirectory)
                .ThenBy(E => E.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();

                return OperationResult<FsEntry[]>.Ok(Entries);
            }
            catch (Exception E)
            {
                return OperationResult<FsEntry[]>.Fail($"Не удалось прочитать каталог ФС '{Path}': {E.Message}");
            }
        }

        // ------------------------------------------------------------------ image filesystem mutations

        public OperationResult CreateImageFsDirectory(string parentDirPath, string name)
        {
            ThrowIfDisposed();
            var Res = GetFs(out var PlanNode, out var Error);
            if (!Res.Success) return OperationResult.Fail(Error);
            if (!IsValidName(name, out var NameError)) return OperationResult.Fail(NameError);

            var Fs = Res.Value;
            var ParentPath = NormalizeFsPath(parentDirPath);
            var NewPath = CombineFsPath(ParentPath, name);
            try
            {
                if (Fs.Exists(NewPath))
                    return OperationResult.Fail($"'{NewPath}' уже существует");

                var Parent = Fs.GetDirectory(ParentPath);
                if (Parent == null)
                    return OperationResult.Fail($"Каталог '{ParentPath}' не найден");

                var Item = new FsDir(FsRelPath(NewPath), 0, 0, DefaultDirMode) { Modified = DateTime.Now };
                Parent.Items.Add(Item);
                MarkFsDirty(PlanNode);
                return OperationResult.Ok($"Создан каталог {NewPath}");
            }
            catch (Exception E)
            {
                return OperationResult.Fail($"Не удалось создать каталог: {E.Message}");
            }
        }

        public OperationResult DeleteImageFsItem(string fsPath)
        {
            ThrowIfDisposed();
            var Res = GetFs(out var PlanNode, out var Error);
            if (!Res.Success) return OperationResult.Fail(Error);

            var Fs = Res.Value;
            var Path = NormalizeFsPath(fsPath);
            if (Path == "/")
                return OperationResult.Fail("Нельзя удалить корневой каталог ФС");

            try
            {
                if (!Fs.Exists(Path))
                    return OperationResult.Fail($"'{Path}' не найден");
                var Item = Fs.GetElement(Path);
                var ParentPath = ParentFsPath(Path);
                var Parent = Fs.GetDirectory(ParentPath);
                if (Parent == null)
                    return OperationResult.Fail($"Родительский каталог '{ParentPath}' не найден");

                var Name = Item.ShortFilename;
                var Removed = Parent.Items.RemoveAll(I => String.Equals(I.ShortFilename, Name, StringComparison.Ordinal) &&
                    String.Equals(I.Filename, Item.Filename, StringComparison.Ordinal)) > 0;
                if (!Removed)
                    Parent.Items.Remove(Item);

                MarkFsDirty(PlanNode);
                return OperationResult.Ok($"Удалено: {Path}");
            }
            catch (Exception E)
            {
                return OperationResult.Fail($"Не удалось удалить '{Path}': {E.Message}");
            }
        }

        public OperationResult RenameImageFsItem(string fsPath, string newName)
        {
            ThrowIfDisposed();
            var Res = GetFs(out var PlanNode, out var Error);
            if (!Res.Success) return OperationResult.Fail(Error);
            if (!IsValidName(newName, out var NameError)) return OperationResult.Fail(NameError);

            var Fs = Res.Value;
            var Path = NormalizeFsPath(fsPath);
            if (Path == "/")
                return OperationResult.Fail("Нельзя переименовать корневой каталог ФС");

            try
            {
                if (!Fs.Exists(Path))
                    return OperationResult.Fail($"'{Path}' не найден");
                var ParentPath = ParentFsPath(Path);
                var NewPath = CombineFsPath(ParentPath, newName);
                if (String.Equals(Path, NewPath, StringComparison.Ordinal))
                    return OperationResult.Ok("Имя не изменилось");
                if (Fs.Exists(NewPath))
                    return OperationResult.Fail($"'{NewPath}' уже существует");

                var Item = Fs.GetElement(Path);
                var Parent = Fs.GetDirectory(ParentPath);
                if (Parent == null)
                    return OperationResult.Fail($"Родительский каталог '{ParentPath}' не найден");

                Parent.Items.Remove(Item);
                RebaseFsItem(Item, NewPath);
                Parent.Items.Add(Item);
                MarkFsDirty(PlanNode);
                return OperationResult.Ok($"Переименовано: {Path} → {NewPath}");
            }
            catch (Exception E)
            {
                return OperationResult.Fail($"Не удалось переименовать '{Path}': {E.Message}");
            }
        }

        private static void RebaseFsItem(FsItem Item, string NewAbsolutePath)
        {
            if (Item is FsDir Dir)
            {
                var ChildNames = Dir.Items.Select(C => C.ShortFilename).ToArray();
                Item.Filename = FsRelPath(NewAbsolutePath);
                for (int i = 0; i < Dir.Items.Count; i++)
                    RebaseFsItem(Dir.Items[i], CombineFsPath(NewAbsolutePath, ChildNames[i]));
            }
            else
            {
                Item.Filename = FsRelPath(NewAbsolutePath);
            }
        }

        // ------------------------------------------------------------------ local -> image import

        /// <summary>
        /// Import a local file or directory into the opened image filesystem. Existing files
        /// are overwritten; existing directories are merged.
        /// </summary>
        public OperationResult ImportLocalToImageFs(string localPath, string destDirPath)
        {
            ThrowIfDisposed();
            var Res = GetFs(out var PlanNode, out var Error);
            if (!Res.Success) return OperationResult.Fail(Error);

            if (String.IsNullOrWhiteSpace(localPath))
                return OperationResult.Fail("Не указан локальный путь");
            var Local = Path.GetFullPath(localPath);
            bool IsFile = File.Exists(Local);
            bool IsDir = Directory.Exists(Local);
            if (!IsFile && !IsDir)
                return OperationResult.Fail($"Локальный путь не найден: {Local}");
            if (IsDir && String.IsNullOrEmpty(Path.GetFileName(Local.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))))
                return OperationResult.Fail("Нельзя импортировать корень диска целиком");

            var Fs = Res.Value;
            var DestDir = NormalizeFsPath(destDirPath);
            try
            {
                if (Fs.GetDirectory(DestDir) == null)
                    return OperationResult.Fail($"Каталог назначения '{DestDir}' не найден");

                var Warnings = new List<string>();
                int Count;
                if (IsFile)
                {
                    Count = ImportLocalFileToFs(Fs, Local, DestDir, Warnings);
                }
                else
                {
                    var FolderName = Path.GetFileName(Local.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    Count = ImportLocalDirectoryToFs(Fs, Local, CombineFsPath(DestDir, FolderName), Warnings);
                }

                if (Count == 0)
                    return OperationResult.Fail(Warnings.Count > 0 ? String.Join("; ", Warnings) : "Ничего не импортировано");

                MarkFsDirty(PlanNode);
                var Message = $"Импортировано элементов: {Count} → {DestDir}";
                if (Warnings.Count > 0)
                    Message += $" (предупреждений: {Warnings.Count}: {String.Join("; ", Warnings.Take(3))})";
                WriteLog(Message);
                return OperationResult.Ok(Message);
            }
            catch (Exception E)
            {
                return OperationResult.Fail($"Импорт не удался: {E.Message}");
            }
        }

        private static int ImportLocalFileToFs(LinuxFs Fs, string localFile, string destDirAbs, List<string> Warnings)
        {
            var Name = Path.GetFileName(localFile);
            if (!IsValidName(Name, out var NameError))
            {
                Warnings.Add($"{localFile}: {NameError}");
                return 0;
            }

            try
            {
                var Bytes = File.ReadAllBytes(localFile);
                var Target = CombineFsPath(destDirAbs, Name);
                UpsertFsFile(Fs, Target, Bytes);
                return 1;
            }
            catch (Exception E)
            {
                Warnings.Add($"{Name}: {E.Message}");
                return 0;
            }
        }

        private static int ImportLocalDirectoryToFs(LinuxFs Fs, string localDir, string targetAbs, List<string> Warnings)
        {
            int Count = 0;
            try
            {
                var Dir = GetOrCreateFsDirectory(Fs, targetAbs);
                if (Dir == null)
                {
                    Warnings.Add($"{targetAbs}: путь занят файлом");
                    return 0;
                }
                Count = 1;

                foreach (var Entry in Directory.EnumerateFileSystemEntries(localDir))
                {
                    bool EntryIsDir;
                    try { EntryIsDir = Directory.Exists(Entry); }
                    catch { EntryIsDir = false; }

                    if (EntryIsDir)
                    {
                        try
                        {
                            var Attr = File.GetAttributes(Entry);
                            if ((Attr & FileAttributes.ReparsePoint) != 0)
                            {
                                Warnings.Add($"{Path.GetFileName(Entry)}: символическая ссылка пропущена");
                                continue;
                            }
                        }
                        catch { }

                        var ChildName = Path.GetFileName(Entry);
                        if (!IsValidName(ChildName, out var ChildNameError))
                        {
                            Warnings.Add($"{Entry}: {ChildNameError}");
                            continue;
                        }
                        Count += ImportLocalDirectoryToFs(Fs, Entry, CombineFsPath(targetAbs, ChildName), Warnings);
                    }
                    else
                    {
                        Count += ImportLocalFileToFs(Fs, Entry, targetAbs, Warnings);
                    }
                }
            }
            catch (Exception E)
            {
                Warnings.Add($"{Path.GetFileName(localDir)}: {E.Message}");
            }

            return Count;
        }

        private static FsDir GetOrCreateFsDirectory(LinuxFs Fs, string absolutePath)
        {
            var Path = NormalizeFsPath(absolutePath);
            if (Fs.Exists(Path))
                return Fs.GetElement(Path) as FsDir;

            var ParentPath = ParentFsPath(Path);
            var Parent = Fs.GetDirectory(ParentPath);
            if (Parent == null)
                return null;

            var Created = new FsDir(FsRelPath(Path), 0, 0, DefaultDirMode) { Modified = DateTime.Now };
            Parent.Items.Add(Created);
            return Created;
        }

        private static void UpsertFsFile(LinuxFs Fs, string absolutePath, byte[] Content)
        {
            var Path = NormalizeFsPath(absolutePath);
            var ParentPath = ParentFsPath(Path);
            var Parent = Fs.GetDirectory(ParentPath);
            if (Parent == null)
                throw new InvalidOperationException($"каталог '{ParentPath}' не найден");

            var Name = Path.Substring(Path.LastIndexOf('/') + 1);
            var Existing = Fs.Exists(Path) ? Fs.GetElement(Path) : null;
            if (Existing is FsFile File)
            {
                File.Content = Content;
                File.Modified = DateTime.Now;
                return;
            }

            if (Existing != null)
                Parent.Items.Remove(Existing);

            var Item = new FsFile(FsRelPath(Path), 0, 0, DefaultFileMode, Content) { Modified = DateTime.Now };
            Parent.Items.Add(Item);
        }

        // ------------------------------------------------------------------ image -> local export

        /// <summary>Export a file or directory from the opened image filesystem to a local directory.</summary>
        public OperationResult ExportImageFsItem(string fsPath, string localDestDir)
        {
            ThrowIfDisposed();
            var Res = GetFs(out _, out var Error);
            if (!Res.Success) return OperationResult.Fail(Error);
            if (String.IsNullOrWhiteSpace(localDestDir))
                return OperationResult.Fail("Не указан локальный каталог назначения");

            var Fs = Res.Value;
            var AbsPath = NormalizeFsPath(fsPath);
            try
            {
                var DestDir = System.IO.Path.GetFullPath(localDestDir);
                Directory.CreateDirectory(DestDir);
                if (AbsPath == "/")
                {
                    var Warnings = new List<string>();
                    int Count = 0;
                    foreach (var Child in Fs.Fs.Root.Items)
                        Count += ExportFsItemToLocal(Fs, Child, DestDir, Warnings);
                    var Msg = $"Экспортировано элементов: {Count} → {DestDir}";
                    if (Warnings.Count > 0) Msg += $" (предупреждений: {Warnings.Count})";
                    return OperationResult.Ok(Msg);
                }

                if (!Fs.Exists(AbsPath))
                    return OperationResult.Fail($"'{AbsPath}' не найден в ФС");
                var Item = Fs.GetElement(AbsPath);
                var Warn = new List<string>();
                var Exported = ExportFsItemToLocal(Fs, Item, DestDir, Warn);
                if (Exported == 0 && Warn.Count > 0)
                    return OperationResult.Fail(String.Join("; ", Warn));

                var Message = $"Экспортировано элементов: {Exported} → {DestDir}";
                if (Warn.Count > 0)
                    Message += $" (предупреждений: {Warn.Count}: {String.Join("; ", Warn.Take(3))})";
                WriteLog(Message);
                return OperationResult.Ok(Message);
            }
            catch (Exception E)
            {
                return OperationResult.Fail($"Экспорт не удался: {E.Message}");
            }
        }

        private static int ExportFsItemToLocal(LinuxFs Fs, FsItem Item, string localDir, List<string> Warnings)
        {
            var Name = Item.ShortFilename;
            if (!IsValidName(Name, out var NameError))
            {
                Warnings.Add($"{Name}: {NameError}");
                return 0;
            }

            var Target = Path.Combine(localDir, Name);
            try
            {
                switch (Item.ItemType)
                {
                    case FsType.Directory:
                        {
                            var Dir = Item as FsDir;
                            System.IO.Directory.CreateDirectory(Target);
                            int Count = 1;
                            if (Dir != null)
                            {
                                foreach (var Child in Dir.Items)
                                    Count += ExportFsItemToLocal(Fs, Child, Target, Warnings);
                            }
                            return Count;
                        }

                    case FsType.File:
                        {
                            var File = (FsFile)Item;
                            System.IO.File.WriteAllBytes(Target, File.Content ?? Array.Empty<byte>());
                            return 1;
                        }

                    case FsType.SymLink:
                        {
                            var Link = (FsSymLink)Item;
                            try
                            {
                                if (System.IO.File.Exists(Target) || System.IO.Directory.Exists(Target))
                                    System.IO.File.Delete(Target);
                                System.IO.File.CreateSymbolicLink(Target, Link.Target ?? "");
                                return 1;
                            }
                            catch (Exception E)
                            {
                                Warnings.Add($"{Name}: ссылка не создана ({E.Message})");
                                return 0;
                            }
                        }

                    default:
                        Warnings.Add($"{Name}: тип {Item.ItemType} не экспортируется");
                        return 0;
                }
            }
            catch (Exception E)
            {
                Warnings.Add($"{Name}: {E.Message}");
                return 0;
            }
        }

        // ------------------------------------------------------------------ file properties (mode/owner/times/xattrs)

        private static readonly HashSet<string> NonPosixFormats = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "fat", "exfat", "iso9660", "hfs", "ntfs"
        };

        private static readonly HashSet<string> XattrFormats = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ext2", "ext3", "ext4", "f2fs", "jffs2", "jfs", "jfs2", "hfsplus", "erofs", "apfs",
            "squashfs", "tar", "ubifs", "xfs", "btrfs"
        };

        private static readonly HashSet<string> TimeFormats = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ext2", "ext3", "ext4", "f2fs", "jfs", "jfs2", "hfs", "hfsplus", "gfs2", "ocfs2",
            "reiserfs", "ufs", "ufs2", "exfat", "fat", "squashfs", "ntfs", "xfs", "btrfs", "erofs", "apfs"
        };

        /// <summary>
        /// Inspect the active filesystem writer: a BaseFsWriter exposes its builder via the
        /// optional IXattrBuilder / IFilesystemTimeBuilder interfaces; the few direct writers
        /// are mapped by type name (XFS/Btrfs support xattrs and timestamps, NTFS timestamps only).
        /// </summary>
        private FsPropertyCapabilities DetectFsPropertySupport(NyaFs.ImageFormat.ImageBuildNode PlanNode)
        {
            var FsElement = PlanNode.Fs;
            var Format = (FsElement?.FilesystemFormat ?? PlanNode.Format ?? "").Trim().ToLowerInvariant();
            var Caps = new FsPropertyCapabilities { Format = Format };

            bool NonPosix = (Format.Length > 0) && NonPosixFormats.Contains(Format);
            Caps.PosixMode = !NonPosix;
            Caps.Owner = !NonPosix;
            Caps.SpecialBits = !NonPosix;

            bool Xattr = false, Times = false, Detected = false;
            try
            {
                var Plugin = Format.Length > 0 ? _processor.Plugins.ResolveFilesystem(Format) : null;
                var WriterInstance = Plugin?.GetFilesystemWriter(FsElement);
                if (WriterInstance != null)
                {
                    Detected = true;
                    if (WriterInstance is BaseFsWriter)
                    {
                        var Field = typeof(BaseFsWriter).GetField("Builder", BindingFlags.Instance | BindingFlags.NonPublic);
                        var Builder = Field?.GetValue(WriterInstance);
                        Xattr = Builder is IXattrBuilder;
                        Times = Builder is IFilesystemTimeBuilder;
                    }
                    else
                    {
                        var TypeName = WriterInstance.GetType().Name;
                        if ((TypeName == "XfsWriter") || (TypeName == "BtrfsWriter"))
                        {
                            Xattr = true;
                            Times = true;
                        }
                        else if (TypeName == "NtfsWriter")
                        {
                            Xattr = false;
                            Times = true;
                        }
                    }
                }
            }
            catch
            {
                Detected = false;
            }

            if (!Detected)
            {
                Xattr = XattrFormats.Contains(Format);
                Times = TimeFormats.Contains(Format);
            }

            Caps.Xattrs = Xattr;
            Caps.Timestamps = Times;

            var Missing = new List<string>();
            if (!Caps.PosixMode) Missing.Add("POSIX-права и владелец (UID/GID)");
            if (!Caps.Timestamps) Missing.Add("временные метки");
            if (!Caps.Xattrs) Missing.Add("расширенные атрибуты (xattr)");
            Caps.Notes = Missing.Count == 0
                ? ""
                : $"Активная ФС ({Format}) не сохраняет: {String.Join(", ", Missing)}.";
            return Caps;
        }

        /// <summary>Read mode (12 bits incl. suid/sgid/sticky), owner, timestamps and xattrs of one FS item.</summary>
        public OperationResult<FsItemProperties> GetFsItemProperties(string fsPath)
        {
            ThrowIfDisposed();
            var Res = GetFs(out var PlanNode, out var Error);
            if (!Res.Success) return OperationResult<FsItemProperties>.Fail(Error);

            var Fs = Res.Value;
            var Path = NormalizeFsPath(fsPath);
            try
            {
                if (!Fs.Exists(Path))
                    return OperationResult<FsItemProperties>.Fail($"'{Path}' не найден в ФС");

                var Item = Fs.GetElement(Path);
                var Props = new FsItemProperties
                {
                    Path = Path,
                    Name = Item.ShortFilename,
                    ItemType = Item.ItemType.ToString(),
                    Size = Item.Size,
                    Mode = Item.Mode & 0xFFF,
                    User = Item.User,
                    Group = Item.Group,
                    Created = Item.Created,
                    Modified = Item.Modified,
                    Support = DetectFsPropertySupport(PlanNode)
                };
                if (Item is FsSymLink Link)
                    Props.Target = Link.Target ?? "";
                if (Item is FsChar CharDev) { Props.Major = CharDev.Major; Props.Minor = CharDev.Minor; }
                else if (Item is FsBlock BlockDev) { Props.Major = BlockDev.Major; Props.Minor = BlockDev.Minor; }

                foreach (var X in Item.Xattrs)
                    Props.Xattrs[X.Key] = X.Value != null ? (byte[])X.Value.Clone() : Array.Empty<byte>();

                try
                {
                    var Ids = Fs.Identities;
                    Props.UserName = Ids.GetUserName(Item.User) ?? "";
                    Props.GroupName = Ids.GetGroupName(Item.Group) ?? "";
                }
                catch
                {
                    // No /etc/passwd or /etc/group in the image: numeric ids still work.
                }

                return OperationResult<FsItemProperties>.Ok(Props);
            }
            catch (Exception E)
            {
                return OperationResult<FsItemProperties>.Fail($"Не удалось прочитать свойства '{Path}': {E.Message}");
            }
        }

        private static DateTime NormalizePropertyTime(DateTime Value)
        {
            if (Value == DateTime.MinValue)
                return DateTime.MinValue;
            var Utc = (Value.Kind == DateTimeKind.Unspecified)
                ? DateTime.SpecifyKind(Value, DateTimeKind.Utc)
                : Value.ToUniversalTime();
            // Same "not supplied" threshold as FsHelper.HasTimestamp (<= Unix epoch + 1s).
            var Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            if (Utc <= Epoch.AddSeconds(1))
                return DateTime.MinValue;
            return DateTime.SpecifyKind(Utc, DateTimeKind.Utc);
        }

        /// <summary>
        /// Apply edited metadata to a universal filesystem item. The caller is expected to pass
        /// values only for the features reported in <see cref="FsPropertyCapabilities"/>.
        /// </summary>
        public OperationResult SetFsItemProperties(string fsPath, FsItemProperties Props)
        {
            ThrowIfDisposed();
            if (Props == null) return OperationResult.Fail("Не переданы свойства");
            var Res = GetFs(out var PlanNode, out var Error);
            if (!Res.Success) return OperationResult.Fail(Error);

            var Fs = Res.Value;
            var Path = NormalizeFsPath(fsPath);
            try
            {
                if (!Fs.Exists(Path))
                    return OperationResult.Fail($"'{Path}' не найден в ФС");
                var Item = Fs.GetElement(Path);

                Item.Mode = Props.Mode & 0xFFF;
                Item.User = Props.User;
                Item.Group = Props.Group;
                Item.Created = NormalizePropertyTime(Props.Created);
                Item.Modified = NormalizePropertyTime(Props.Modified);

                Item.Xattrs.Clear();
                if (Props.Xattrs != null)
                {
                    foreach (var X in Props.Xattrs)
                    {
                        if (String.IsNullOrWhiteSpace(X.Key))
                            return OperationResult.Fail("Имя xattr не может быть пустым");
                        Item.Xattrs[X.Key] = X.Value != null ? (byte[])X.Value.Clone() : Array.Empty<byte>();
                    }
                }

                MarkFsDirty(PlanNode);
                var Message = $"Свойства {Path} обновлены";
                WriteLog(Message);
                return OperationResult.Ok(Message);
            }
            catch (Exception E)
            {
                return OperationResult.Fail($"Не удалось применить свойства '{Path}': {E.Message}");
            }
        }

        // ------------------------------------------------------------------ local filesystem panel

        public LocalEntry[] GetLocalRoots()
        {
            var Result = new List<LocalEntry>();
            try
            {
                foreach (var Drive in DriveInfo.GetDrives())
                {
                    var Label = "";
                    try { Label = Drive.IsReady ? Drive.VolumeLabel : ""; } catch { }
                    var Name = String.IsNullOrWhiteSpace(Label) ? Drive.Name : $"{Drive.Name}  ({Label})";
                    Result.Add(new LocalEntry
                    {
                        Name = Name,
                        FullPath = Drive.RootDirectory.FullName,
                        IsDirectory = true,
                        IsDrive = true
                    });
                }
            }
            catch
            {
                Result.Add(new LocalEntry { Name = "/", FullPath = "/", IsDirectory = true, IsDrive = true });
            }

            if (Result.Count == 0)
                Result.Add(new LocalEntry { Name = "/", FullPath = "/", IsDirectory = true, IsDrive = true });
            return Result.ToArray();
        }

        public OperationResult<LocalEntry[]> ListLocal(string dirPath)
        {
            ThrowIfDisposed();
            if (String.IsNullOrWhiteSpace(dirPath))
                return OperationResult<LocalEntry[]>.Ok(GetLocalRoots());

            try
            {
                var Full = Path.GetFullPath(dirPath);
                if (!Directory.Exists(Full))
                    return OperationResult<LocalEntry[]>.Fail($"Каталог не найден: {Full}");

                var Entries = new List<LocalEntry>();
                // Enumerate paths only: DirectoryInfo.EnumerateFileSystemInfos may throw while
                // probing attributes of an unrelated entry and abort the whole directory.
                foreach (var FullEntry in Directory.EnumerateFileSystemEntries(Full))
                {
                    try
                    {
                        var Attr = System.IO.File.GetAttributes(FullEntry);
                        bool IsDir = (Attr & FileAttributes.Directory) != 0;
                        var Entry = new LocalEntry
                        {
                            Name = Path.GetFileName(FullEntry),
                            FullPath = FullEntry,
                            IsDirectory = IsDir
                        };
                        if (IsDir)
                        {
                            Entry.Modified = Directory.GetLastWriteTime(FullEntry);
                        }
                        else
                        {
                            Entry.Modified = System.IO.File.GetLastWriteTime(FullEntry);
                            Entry.Size = new FileInfo(FullEntry).Length;
                        }
                        Entries.Add(Entry);
                    }
                    catch
                    {
                        // skip entries we cannot stat
                    }
                }

                var Sorted = Entries
                    .OrderByDescending(E => E.IsDirectory)
                    .ThenBy(E => E.Name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                return OperationResult<LocalEntry[]>.Ok(Sorted);
            }
            catch (Exception E)
            {
                return OperationResult<LocalEntry[]>.Fail($"Не удалось прочитать каталог: {E.Message}");
            }
        }

        public string GetLocalParent(string dirPath)
        {
            if (String.IsNullOrWhiteSpace(dirPath))
                return "";
            try
            {
                var Full = Path.GetFullPath(dirPath);
                var Root = Path.GetPathRoot(Full) ?? "";
                if (String.Equals(Full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        Root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        StringComparison.OrdinalIgnoreCase))
                    return "";
                var Parent = Directory.GetParent(Full);
                return Parent?.FullName ?? "";
            }
            catch
            {
                return "";
            }
        }

        public OperationResult CreateLocalDirectory(string parentDirPath, string name)
        {
            ThrowIfDisposed();
            if (!IsValidName(name, out var NameError)) return OperationResult.Fail(NameError);
            if (String.IsNullOrWhiteSpace(parentDirPath))
                return OperationResult.Fail("Сначала выберите диск");

            try
            {
                var Target = Path.Combine(Path.GetFullPath(parentDirPath), name);
                if (Directory.Exists(Target) || File.Exists(Target))
                    return OperationResult.Fail($"'{Target}' уже существует");
                Directory.CreateDirectory(Target);
                return OperationResult.Ok($"Создан каталог {Target}");
            }
            catch (Exception E)
            {
                return OperationResult.Fail($"Не удалось создать каталог: {E.Message}");
            }
        }

        public OperationResult DeleteLocalEntry(string path)
        {
            ThrowIfDisposed();
            if (String.IsNullOrWhiteSpace(path))
                return OperationResult.Fail("Не выбран элемент");
            try
            {
                var Full = Path.GetFullPath(path);
                if (Directory.Exists(Full))
                    Directory.Delete(Full, true);
                else if (File.Exists(Full))
                    File.Delete(Full);
                else
                    return OperationResult.Fail($"Путь не найден: {Full}");
                return OperationResult.Ok($"Удалено: {Full}");
            }
            catch (Exception E)
            {
                return OperationResult.Fail($"Не удалось удалить: {E.Message}");
            }
        }

        public OperationResult RenameLocalEntry(string path, string newName)
        {
            ThrowIfDisposed();
            if (String.IsNullOrWhiteSpace(path)) return OperationResult.Fail("Не выбран элемент");
            if (!IsValidName(newName, out var NameError)) return OperationResult.Fail(NameError);
            try
            {
                var Full = Path.GetFullPath(path);
                var Parent = Path.GetDirectoryName(Full);
                if (String.IsNullOrEmpty(Parent)) return OperationResult.Fail("Нельзя переименовать корень диска");
                var Target = Path.Combine(Parent, newName);
                if (String.Equals(Full, Target, StringComparison.OrdinalIgnoreCase))
                    return OperationResult.Ok("Имя не изменилось");
                if (Directory.Exists(Target) || File.Exists(Target))
                    return OperationResult.Fail($"'{Target}' уже существует");

                if (Directory.Exists(Full))
                    Directory.Move(Full, Target);
                else if (File.Exists(Full))
                    File.Move(Full, Target);
                else
                    return OperationResult.Fail($"Путь не найден: {Full}");
                return OperationResult.Ok($"Переименовано: {Target}");
            }
            catch (Exception E)
            {
                return OperationResult.Fail($"Не удалось переименовать: {E.Message}");
            }
        }
    }
}
