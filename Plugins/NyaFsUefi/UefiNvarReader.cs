using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsUefi
{
    /// <summary>
    /// Read-only filesystem-style view of a UEFI NVRAM variable store (NVAR).
    /// Root directories are variable vendor GUIDs (or "no-guid" when the GUID
    /// bit is absent); files are variable names with variable data as content.
    /// Data-only records without a name are exposed as data_N.bin.
    /// </summary>
    public sealed class UefiNvarReader : IFilesystemReader, IReadCompleteness, IRootFsInfo
    {
        private const uint DirMode = 0x1ED;  // 0755
        private const uint FileMode = 0x1A4; // 0644

        private sealed class Node
        {
            public string Name;
            public string RelPath;
            public bool IsDirectory;
            public byte[] Data;
            public UefiNvarImage.Variable Variable;
        }

        private readonly UefiNvarImage Image;
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<Node>> Children = new Dictionary<string, List<Node>>(StringComparer.Ordinal);
        private readonly long RawLength;

        public UefiNvarImage Source => Image;
        public bool Correct => Image != null;
        public long TotalSize => RawLength;
        public bool IsComplete => (Image != null) && Image.Complete;

        public UefiNvarReader(byte[] Data)
        {
            RawLength = (Data != null) ? Data.Length : 0;
            Image = UefiNvarImage.TryParse(Data);
            if (Image != null)
            {
                Nodes[""] = new Node { Name = "", RelPath = "", IsDirectory = true };
                BuildTree();
            }
        }

        private Node GetOrCreateDir(string Name)
        {
            if (Nodes.TryGetValue(Name, out Node Existing))
                return Existing;
            var Dir = new Node
            {
                Name = Name,
                RelPath = Name,
                IsDirectory = true,
                Data = null
            };
            Nodes[Name] = Dir;
            if (!Children.TryGetValue("", out List<Node> RootList))
            {
                RootList = new List<Node>();
                Children[""] = RootList;
            }
            RootList.Add(Dir);
            return Dir;
        }

        private static string SanitizeName(string Name)
        {
            if (String.IsNullOrEmpty(Name))
                return null;
            var Builder = new StringBuilder(Name.Length);
            foreach (char Ch in Name)
            {
                if ((Ch == '/') || (Ch == '\\') || (Ch < 0x20) || (Ch == 0x7F))
                    Builder.Append('_');
                else
                    Builder.Append(Ch);
            }
            string Result = Builder.ToString().Trim();
            if ((Result.Length == 0) || (Result == ".") || (Result == ".."))
                return null;
            return Result;
        }

        private void BuildTree()
        {
            var UsedNames = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var Var in Image.Variables)
            {
                string DirName = (!String.IsNullOrEmpty(Var.Guid)) ? Var.Guid : "no-guid";
                var Dir = GetOrCreateDir(DirName);
                string BaseName;
                if (Var.IsDataOnly || String.IsNullOrEmpty(Var.Name))
                    BaseName = "data_" + Var.Index.ToString() + ".bin";
                else
                    BaseName = SanitizeName(Var.Name);
                if (String.IsNullOrEmpty(BaseName))
                    BaseName = "var_" + Var.Index.ToString() + ".bin";

                if (!UsedNames.TryGetValue(DirName, out HashSet<string> Names))
                {
                    Names = new HashSet<string>(StringComparer.Ordinal);
                    UsedNames[DirName] = Names;
                }
                string Unique = BaseName;
                int Suffix = 2;
                while (!Names.Add(Unique))
                    Unique = BaseName + "~" + (Suffix++).ToString();

                var File = new Node
                {
                    Name = Unique,
                    RelPath = DirName + "/" + Unique,
                    IsDirectory = false,
                    Data = Var.Data ?? Array.Empty<byte>(),
                    Variable = Var
                };
                Nodes[File.RelPath] = File;
                if (!Children.TryGetValue(DirName, out List<Node> List))
                {
                    List = new List<Node>();
                    Children[DirName] = List;
                }
                List.Add(File);
            }
        }

        public byte[] Read(string Path)
        {
            string Rel = UefiFsReader.Normalize(Path);
            if (!Nodes.TryGetValue(Rel, out Node Node) || Node.IsDirectory)
                return null;
            return Node.Data ?? Array.Empty<byte>();
        }

        public string ReadLink(string Path) => null;
        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            string Rel = UefiFsReader.Normalize(Path);
            if (!Nodes.TryGetValue(Rel, out Node Node) || !Node.IsDirectory)
                return Array.Empty<FilesystemEntry>();
            if (!Children.TryGetValue(Rel, out List<Node> List))
                return Array.Empty<FilesystemEntry>();
            var Result = new List<FilesystemEntry>();
            foreach (var Child in List)
            {
                string FullPath = "/" + Child.RelPath;
                if (Child.IsDirectory)
                    Result.Add(new FilesystemEntry(FilesystemItemType.Directory, FullPath,
                        0, 0, DirMode, 0));
                else
                    Result.Add(new FilesystemEntry(FilesystemItemType.File, FullPath,
                        0, 0, FileMode, (uint)(Child.Data?.Length ?? 0)));
            }
            return Result.ToArray();
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = 0;
            Group = 0;
            Mode = DirMode;
            return Image != null;
        }
    }
}
