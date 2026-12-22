using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;

namespace NyaFsTeegris
{
    /// <summary>
    /// Samsung TEEGRIS TZAR archive as a read-only filesystem. The archive uses
    /// slash-separated names, so directories are synthesized from those paths.
    /// </summary>
    public sealed class TzarFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "Samsung TEEGRIS TZAR archive as a read-only filesystem. The archive uses slash-separated names, so " +
            "directories are synthesized from those paths.";

        public TzarFilesystemPlugin() : base("fs.tzar", "tzar", true, false, false)
        {
        }

        public override string DisplayName => "Samsung TEEGRIS TZAR";
        public override string[] Aliases => new[] { "teegris", "tzdev" };
        public override string[] Extensions => new[] { ".tzar" };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < TzarImage.HeaderSize) || (Image.Length > Int32.MaxValue))
                return false;

            var Data = Image.ReadArray(0, Image.Length);
            return TzarImage.Detect(Data);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new TzarReader(Data);
            return new BaseFsReader(FsType.Unknown, Reader, Reader.TotalSize);
        }
    }

    public sealed class TzarReader : IFilesystemReader
    {
        private readonly TzarImage Image;

        public bool Correct => Image != null;
        public long TotalSize => (Image != null) ? Image.Raw.Length : 0;

        public TzarReader(byte[] Data)
        {
            Image = TzarImage.TryParse(Data);
        }

        public byte[] Read(string Path) => (Image != null) ? Image.ReadFile(Path) : null;

        public string ReadLink(string Path) => null;

        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            if (Image == null)
                return Array.Empty<FilesystemEntry>();

            var Entries = Image.List(Path);
            var Result = new FilesystemEntry[Entries.Length];

            for (var I = 0; I < Entries.Length; I++)
            {
                var Entry = Entries[I];
                if (Entry.Offset < 0)
                    Result[I] = new FilesystemEntry(FilesystemItemType.Directory, "/" + Entry.Path, 0, 0, 0x1ED, 0);
                else
                    Result[I] = new FilesystemEntry(FilesystemItemType.File, "/" + Entry.Path, 0, 0, 0x1A4, (uint)Entry.Length);
            }

            return Result;
        }
    }
}
