using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsUefi
{
    /// <summary>
    /// Read-only filesystem-style view of a UEFI firmware volume tree. Every
    /// FFS file becomes a directory (named by its UI section or GUID), leaf
    /// sections become files, LZMA guided sections are expanded and embedded
    /// firmware volumes become subdirectories.
    /// </summary>
    public sealed class UefiFsReader : IFilesystemReader, IReadCompleteness, IRootFsInfo
    {
        private const uint DirMode = 0755;
        private const uint FileMode = 0644;

        private readonly UefiFirmwareImage Image;
        private readonly Dictionary<string, UefiFsNode> Nodes = new Dictionary<string, UefiFsNode>(StringComparer.Ordinal);
        private readonly long RawLength;

        public UefiFirmwareImage Source => Image;
        public bool Correct => Image != null;
        public long TotalSize => RawLength;
        public bool IsComplete => (Image != null) && Image.Complete;

        public UefiFsReader(byte[] Data)
        {
            RawLength = (Data != null) ? Data.Length : 0;
            Image = UefiFirmwareImage.TryParse(Data);
            if (Image != null)
                IndexNode(Image.BuildTree(), "");
        }

        private void IndexNode(UefiFsNode Node, string Relative)
        {
            Nodes[Relative] = Node;
            if (!Node.IsDirectory || (Node.Children == null))
                return;
            foreach (var Child in Node.Children)
            {
                var ChildRel = (Relative.Length == 0) ? Child.Name : Relative + "/" + Child.Name;
                IndexNode(Child, ChildRel);
            }
        }

        public byte[] Read(string Path)
        {
            var Rel = Normalize(Path);
            if (!Nodes.TryGetValue(Rel, out var Node) || Node.IsDirectory)
                return null;
            return Node.Data ?? Array.Empty<byte>();
        }

        public string ReadLink(string Path) => null;
        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            var Rel = Normalize(Path);
            if (!Nodes.TryGetValue(Rel, out var Node) || !Node.IsDirectory || (Node.Children == null))
                return Array.Empty<FilesystemEntry>();

            var Result = new List<FilesystemEntry>();
            foreach (var Child in Node.Children)
            {
                var ChildRel = (Rel.Length == 0) ? Child.Name : Rel + "/" + Child.Name;
                var FullPath = "/" + ChildRel;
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

        public static string Normalize(string Path)
        {
            if (String.IsNullOrEmpty(Path))
                return "";
            var Builder = new StringBuilder(Path.Length);
            bool LastSlash = true;
            foreach (var Ch in Path.Replace('\\', '/'))
            {
                if (Ch == '/')
                {
                    if (!LastSlash)
                        Builder.Append('/');
                    LastSlash = true;
                }
                else
                {
                    Builder.Append(Ch);
                    LastSlash = false;
                }
            }
            return Builder.ToString().Trim('/');
        }
    }
}
