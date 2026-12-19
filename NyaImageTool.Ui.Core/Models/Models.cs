using System;
using System.Collections.Generic;

namespace NyaImageTool.Ui.Core.Models
{
    /// <summary>Coarse UI category of an image-tree node. Display labels are supplied by the GUI.</summary>
    public enum ImageElementCategory
    {
        Container = 0,
        Bootloader = 1,
        Filesystem = 2,
        Kernel = 3,
        Devtree = 4,
        Raw = 5
    }

    /// <summary>One node of the image hierarchy, already independent from NyaFs internals.</summary>
    public sealed class ImageTreeItem
    {
        public string Name { get; set; } = "";
        public string Path { get; set; } = "";
        public string Kind { get; set; } = "";
        public string Format { get; set; } = "";
        public string Compression { get; set; } = "";
        public string Container { get; set; } = "";
        public string Description { get; set; } = "";
        public string Architecture { get; set; } = "";
        public string OperatingSystem { get; set; } = "";
        public string ImageType { get; set; } = "";
        public ImageElementCategory Category { get; set; } = ImageElementCategory.Raw;
        public long Size { get; set; }
        public long Offset { get; set; } = -1;
        public bool IsContainer { get; set; }
        public bool IsDirty { get; set; }
        public bool CanReplace { get; set; }
        public bool CanDrop { get; set; }
        public bool CanOpenFilesystem { get; set; }
        public bool CanInspectKernel { get; set; }
        public bool CanOpenDevtree { get; set; }
        /// <summary>
        /// True when this node has unsaved in-memory edits that are not yet reflected in its
        /// Raw blob. Raw export of such a node would write the old bytes until the image is saved.
        /// The root never sets this flag: exporting a dirty root rebuilds the image.
        /// </summary>
        public bool RawExportStale { get; set; }
        public ImageTreeItem[] Children { get; set; } = System.Array.Empty<ImageTreeItem>();

        public override string ToString() => $"{Name} [{Category}/{Format}] {Size} bytes";
    }

    public sealed class FormatOption
    {
        public string Value { get; set; } = "auto";
        public string Title { get; set; } = "Автоопределение";
        public string Category { get; set; } = "auto";

        public override string ToString() => Title;
    }

    public sealed class FsEntry
    {
        public string Name { get; set; } = "";
        public string FullPath { get; set; } = "/";
        public bool IsDirectory { get; set; }
        public bool IsSymLink { get; set; }
        public bool IsParent { get; set; }
        public string Type { get; set; } = "";
        public long Size { get; set; }
        public uint Mode { get; set; }
        public string ModeText { get; set; } = "";
        public uint User { get; set; }
        public uint Group { get; set; }
        public string Target { get; set; } = "";
        public System.DateTime Modified { get; set; }

        public override string ToString() => $"{Name} {(IsDirectory ? "<DIR>" : Size.ToString())}";
    }

    public sealed class LocalEntry
    {
        public string Name { get; set; } = "";
        public string FullPath { get; set; } = "";
        public bool IsDirectory { get; set; }
        public bool IsDrive { get; set; }
        public bool IsParent { get; set; }
        public long Size { get; set; }
        public System.DateTime Modified { get; set; }

        public override string ToString() => $"{Name} {(IsDirectory ? "<DIR>" : Size.ToString())}";
    }

    /// <summary>Which metadata can be edited and preserved by the active filesystem's writer.</summary>
    public sealed class FsPropertyCapabilities
    {
        public string Format { get; set; } = "";
        public bool PosixMode { get; set; }
        public bool SpecialBits { get; set; }
        public bool Owner { get; set; }
        public bool Timestamps { get; set; }
        public bool Xattrs { get; set; }
        public string Notes { get; set; } = "";
    }

    /// <summary>Editable universal file metadata for one filesystem item.</summary>
    public sealed class FsItemProperties
    {
        public string Path { get; set; } = "/";
        public string Name { get; set; } = "";
        public string ItemType { get; set; } = "";
        public string Target { get; set; } = "";
        public uint? Major { get; set; }
        public uint? Minor { get; set; }
        public long Size { get; set; }
        public uint Mode { get; set; }
        public uint User { get; set; }
        public uint Group { get; set; }
        public string UserName { get; set; } = "";
        public string GroupName { get; set; } = "";
        public DateTime Created { get; set; } = DateTime.MinValue;
        public DateTime Modified { get; set; } = DateTime.MinValue;
        public Dictionary<string, byte[]> Xattrs { get; set; } = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        public FsPropertyCapabilities Support { get; set; } = new FsPropertyCapabilities();
    }

    public sealed class KernelInfoView
    {
        public string Banner { get; set; } = "";
        public string Version { get; set; } = "";
        public string Build { get; set; } = "";
        public string VerMagic { get; set; } = "";
        public string CommandLine { get; set; } = "";
        public string Config { get; set; } = "";
        public int ConfigLineCount { get; set; }
        public string[] Features { get; set; } = System.Array.Empty<string>();
        public bool HasConfig { get; set; }
        public bool HasInitramfs { get; set; }
        public string InitramfsCompression { get; set; } = "";
        public long InitramfsOffset { get; set; } = -1;
        public long InitramfsSize { get; set; }
        public int InitramfsFiles { get; set; }
        public string Architecture { get; set; } = "";
        public string OperatingSystem { get; set; } = "";
        public string Type { get; set; } = "";
        public string Compression { get; set; } = "";
        public string Format { get; set; } = "";
        public ulong LoadAddress { get; set; }
        public ulong EntryPoint { get; set; }
    }

    public sealed class DtbPropertyView
    {
        public string Name { get; set; } = "";
        public string Value { get; set; } = "";
        public int RawLength { get; set; }

        public override string ToString() => RawLength == 0 ? $"{Name};" : $"{Name} = {Value};";
    }

    public sealed class DtbNodeView
    {
        public string Name { get; set; } = "";
        public string Path { get; set; } = "/";
        public DtbPropertyView[] Properties { get; set; } = System.Array.Empty<DtbPropertyView>();
        public DtbNodeView[] Children { get; set; } = System.Array.Empty<DtbNodeView>();

        public override string ToString() => string.IsNullOrEmpty(Name) ? "/" : $"{Name} ({Path})";
    }

    public sealed class ServiceInfo
    {
        public string Name { get; set; } = "";
        public string Title { get; set; } = "";
        public bool Running { get; set; }
        public bool Available { get; set; }
        public int DefaultPort { get; set; }
    }

    public sealed class ServiceRequest
    {
        public string Name { get; set; } = "";
        public int Port { get; set; }
        public int MountPort { get; set; } = 20048;
        public int PortmapPort { get; set; } = 111;
        public string Directory { get; set; } = "";
        public System.Collections.Generic.Dictionary<string, string> Options { get; set; } =
            new System.Collections.Generic.Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase);
    }

    public sealed class TftpMapping
    {
        public string Name { get; set; } = "";
        public string Source { get; set; } = "";
        public string Description { get; set; } = "";
    }
}
