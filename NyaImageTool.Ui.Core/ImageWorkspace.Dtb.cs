using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NyaFs.FlattenedDeviceTree;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Dtb;
using NyaImageTool.Ui.Core.Models;
using FdtNode = NyaFs.FlattenedDeviceTree.Types.Node;

namespace NyaImageTool.Ui.Core
{
    public sealed partial class ImageWorkspace
    {
        public bool HasOpenedDevtree
        {
            get
            {
                var Node = GetOpenedDtbNode();
                return (Node?.Dtb != null) && Node.Dtb.Loaded;
            }
        }

        private NyaFs.ImageFormat.ImageBuildNode GetOpenedDtbNode()
        {
            if ((_plan == null) || (_dtbNodePath == null))
                return null;
            var Node = ResolveNode(_dtbNodePath);
            return (Node?.Dtb != null) ? Node : null;
        }

        /// <summary>Open a DTB node for viewing/editing and return a UI-friendly tree.</summary>
        public OperationResult<DtbNodeView> GetDtbTree(string nodePath)
        {
            ThrowIfDisposed();
            if (!HasImage)
                return OperationResult<DtbNodeView>.Fail("Образ не открыт");
            if (_plan == null)
                return OperationResult<DtbNodeView>.Fail("Редактирование DTB недоступно для образа без build plan");

            var Node = ResolveNode(nodePath);
            if ((Node?.Dtb == null) || !Node.Dtb.Loaded)
                return OperationResult<DtbNodeView>.Fail("Выбранный узел не является загруженным device tree");

            _dtbNodePath = Node.Path ?? "";
            _processor.ActiveNode = Node;
            var View = BuildDtbView(Node.Dtb.DevTree.Root, "/", true);
            return OperationResult<DtbNodeView>.Ok(View);
        }

        private static DtbNodeView BuildDtbView(FdtNode Node, string Path, bool IsRoot)
        {
            var Properties = new DtbPropertyView[Node.Properties.Count];
            for (int i = 0; i < Node.Properties.Count; i++)
            {
                var P = Node.Properties[i];
                Properties[i] = new DtbPropertyView
                {
                    Name = P.Name,
                    Value = FdtValue.Format(P.Value),
                    RawLength = P.Value?.Length ?? 0
                };
            }

            var Children = new DtbNodeView[Node.Nodes.Count];
            for (int i = 0; i < Node.Nodes.Count; i++)
            {
                var C = Node.Nodes[i];
                var ChildPath = CombineDtbPath(Path, C.Name);
                Children[i] = BuildDtbView(C, ChildPath, false);
            }

            return new DtbNodeView
            {
                Name = IsRoot ? "/" : Node.Name,
                Path = Path,
                Properties = Properties,
                Children = Children
            };
        }

        private static string CombineDtbPath(string ParentPath, string Name) =>
            (ParentPath == "/") ? "/" + Name : ParentPath + "/" + Name;

        private OperationResult<DeviceTree> ResolveOpenedDtb(out NyaFs.ImageFormat.ImageBuildNode PlanNode, out string Error)
        {
            Error = null;
            PlanNode = GetOpenedDtbNode();
            if (PlanNode == null)
            {
                Error = "DTB не открыт (сначала выберите узел DTB)";
                return OperationResult<DeviceTree>.Fail(Error);
            }
            return OperationResult<DeviceTree>.Ok(PlanNode.Dtb);
        }

        private void MarkDtbDirty(NyaFs.ImageFormat.ImageBuildNode PlanNode)
        {
            _processor.ActiveNode = PlanNode;
            _processor.MarkDirty(ImageKind.Devtree);
            MarkRawStale(PlanNode.Path);
            RefreshTree();
            Notify();
        }

        private static bool IsValidDtbName(string Name)
        {
            if (String.IsNullOrWhiteSpace(Name))
                return false;
            if ((Name == ".") || (Name == ".."))
                return false;
            foreach (var C in Name)
            {
                if ((C == '/') || (C == '\\') || Char.IsWhiteSpace(C) || (C == '\0'))
                    return false;
            }
            return true;
        }

        /// <summary>Set or add a property on a DTB node; value uses dtc syntax (string, cells or bytes).</summary>
        public OperationResult SetDtbProperty(string nodePath, string propertyName, string valueText)
        {
            ThrowIfDisposed();
            var Res = ResolveOpenedDtb(out var PlanNode, out var Error);
            if (!Res.Success) return OperationResult.Fail(Error);

            if (!IsValidDtbName(propertyName))
                return OperationResult.Fail("Недопустимое имя свойства (пустое, с пробелом или '/')");
            if (!TryParseDtbValue(valueText, out var Value, out var ValueError))
                return OperationResult.Fail($"Ошибка значения: {ValueError}");

            var Node = Res.Value.DevTree.Resolve(nodePath);
            if (Node == null)
                return OperationResult.Fail($"Узел '{nodePath}' не найден");

            var Prop = Node.GetProperty(propertyName);
            if (Prop != null)
                Prop.Value = Value;
            else
                Node.Properties.Add(new NyaFs.FlattenedDeviceTree.Types.Property(propertyName, Value));

            MarkDtbDirty(PlanNode);
            return OperationResult.Ok($"Свойство {nodePath}:{propertyName} = {FdtValue.Format(Value)}");
        }

        public OperationResult DeleteDtbProperty(string nodePath, string propertyName)
        {
            ThrowIfDisposed();
            var Res = ResolveOpenedDtb(out var PlanNode, out var Error);
            if (!Res.Success) return OperationResult.Fail(Error);
            if (String.IsNullOrWhiteSpace(propertyName))
                return OperationResult.Fail("Не указано свойство");

            var Node = Res.Value.DevTree.Resolve(nodePath);
            if (Node == null)
                return OperationResult.Fail($"Узел '{nodePath}' не найден");
            if (Node.Properties.RemoveAll(P => P.Name == propertyName) == 0)
                return OperationResult.Fail($"Свойство '{propertyName}' не найдено в '{nodePath}'");

            MarkDtbDirty(PlanNode);
            return OperationResult.Ok($"Свойство {nodePath}:{propertyName} удалено");
        }

        /// <summary>Add an empty child node below the selected node; returns the new node path.</summary>
        public OperationResult<string> AddDtbNode(string parentPath, string name)
        {
            ThrowIfDisposed();
            var Res = ResolveOpenedDtb(out var PlanNode, out var Error);
            if (!Res.Success) return OperationResult<string>.Fail(Error);
            if (!IsValidDtbName(name))
                return OperationResult<string>.Fail("Недопустимое имя узла (пустое, с пробелом или '/')");

            var Tree = Res.Value.DevTree;
            var Parent = Tree.Resolve(parentPath);
            if (Parent == null)
                return OperationResult<string>.Fail($"Родительский узел '{parentPath}' не найден");
            if (Parent.GetNode(name) != null)
                return OperationResult<string>.Fail($"Узел '{name}' уже существует в '{parentPath}'");

            Parent.Nodes.Add(new FdtNode(name));
            var NewPath = CombineDtbPath(NormalizeDtbPath(parentPath), name);
            MarkDtbDirty(PlanNode);
            return OperationResult<string>.Ok(NewPath, $"Добавлен узел {NewPath}");
        }

        public OperationResult DeleteDtbNode(string nodePath)
        {
            ThrowIfDisposed();
            var Res = ResolveOpenedDtb(out var PlanNode, out var Error);
            if (!Res.Success) return OperationResult.Fail(Error);

            var Path = NormalizeDtbPath(nodePath);
            if (Path == "/")
                return OperationResult.Fail("Нельзя удалить корневой узел");

            var Slash = Path.LastIndexOf('/');
            var Name = Path.Substring(Slash + 1);
            var ParentPath = (Slash <= 0) ? "/" : Path.Substring(0, Slash);
            var Parent = Res.Value.DevTree.Resolve(ParentPath);
            if (Parent == null)
                return OperationResult.Fail($"Родительский узел '{ParentPath}' не найден");
            if (Parent.Nodes.RemoveAll(N => N.Name == Name) == 0)
                return OperationResult.Fail($"Узел '{Path}' не найден");

            MarkDtbDirty(PlanNode);
            return OperationResult.Ok($"Узел {Path} удалён");
        }

        /// <summary>Apply a .dtbo overlay to the currently opened DTB.</summary>
        public OperationResult ApplyDtbOverlay(string overlayFile)
        {
            ThrowIfDisposed();
            var Res = ResolveOpenedDtb(out var PlanNode, out var Error);
            if (!Res.Success) return OperationResult.Fail(Error);
            if (String.IsNullOrWhiteSpace(overlayFile) || !File.Exists(overlayFile))
                return OperationResult.Fail("Файл overlay не найден");

            try
            {
                var Bytes = File.ReadAllBytes(overlayFile);
                var Reader = new NyaFs.FlattenedDeviceTree.Reader.FDTReader(Bytes);
                if (!Reader.Correct)
                    return OperationResult.Fail("Файл не является корректным FDT/DTBO");
                var Overlay = Reader.Read();
                if (!FdtOverlay.TryApply(Res.Value.DevTree, Overlay, out var ApplyError))
                    return OperationResult.Fail($"Не удалось применить overlay: {ApplyError}");

                MarkDtbDirty(PlanNode);
                return OperationResult.Ok($"Overlay применён: {Path.GetFileName(overlayFile)}");
            }
            catch (Exception E)
            {
                return OperationResult.Fail($"Ошибка применения overlay: {E.Message}");
            }
        }

        /// <summary>
        /// Parse a value typed in the editor. Unlike the minimal core parser this also
        /// accepts the quoted string syntax printed by <see cref="FdtValue.Format"/>,
        /// including comma-separated string lists and the common escapes.
        /// </summary>
        public static bool TryParseDtbValue(string Text, out byte[] Value, out string Error)
        {
            Value = null;
            Error = null;
            var S = (Text ?? "").Trim();

            if (!S.StartsWith("\"", StringComparison.Ordinal))
                return FdtValue.TryParse(S, out Value, out Error);

            var Result = new List<byte>();
            int i = 0;
            bool Any = false;
            while (i < S.Length)
            {
                while ((i < S.Length) && (Char.IsWhiteSpace(S[i]) || (S[i] == ',')))
                    i++;
                if (i >= S.Length)
                    break;
                if (S[i] != '"')
                {
                    Error = "Ожидается строка в кавычках после ','";
                    return false;
                }

                i++;
                var SB = new System.Text.StringBuilder();
                bool Closed = false;
                while (i < S.Length)
                {
                    var C = S[i++];
                    if (C == '"')
                    {
                        Closed = true;
                        break;
                    }
                    if ((C == '\\') && (i < S.Length))
                    {
                        var E = S[i++];
                        switch (E)
                        {
                            case 'n': SB.Append('\n'); break;
                            case 'r': SB.Append('\r'); break;
                            case 't': SB.Append('\t'); break;
                            case '0': SB.Append('\0'); break;
                            case '\\': SB.Append('\\'); break;
                            case '"': SB.Append('"'); break;
                            default: SB.Append(E); break;
                        }
                    }
                    else
                    {
                        SB.Append(C);
                    }
                }

                if (!Closed)
                {
                    Error = "Незакрытая кавычка в строковом значении";
                    return false;
                }

                Result.AddRange(System.Text.Encoding.UTF8.GetBytes(SB.ToString()));
                Result.Add(0);
                Any = true;
            }

            if (!Any)
            {
                Error = "Пустое строковое значение";
                return false;
            }

            Value = Result.ToArray();
            return true;
        }

        private static string NormalizeDtbPath(string Path)
        {
            var P = (Path ?? "").Trim().Replace('\\', '/');
            if (P.Length == 0) return "/";
            if (!P.StartsWith("/", StringComparison.Ordinal)) P = "/" + P;
            while (P.Contains("//")) P = P.Replace("//", "/");
            if (P.Length > 1) P = P.TrimEnd('/');
            return P;
        }
    }
}
