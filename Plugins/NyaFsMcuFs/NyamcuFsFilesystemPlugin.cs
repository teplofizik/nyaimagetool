using System;
using NyaFs;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;

namespace NyaFsMcuFs
{
    /// <summary>
    /// NyaMcuFs (NyaMcuFs format version 1) filesystem plugin. Reading parses
    /// an immutable blob; writing rebuilds a fresh deterministic image from the
    /// filesystem tree (the format has no free-space or allocation structures).
    /// Reference: https://github.com/teplofizik/nyamcufs (MIT).
    /// </summary>
    public sealed class NyamcuFsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "NyaMcuFs (NyaMcuFs format version 1) filesystem plugin. Reading parses an immutable blob; writing " +
            "rebuilds a fresh deterministic image from the filesystem tree (the format has no free-space or allocation " +
            "structures). Reference: https://github.com/teplofizik/nyamcufs (MIT).";

        private const string OptionFormat = "nyamcufs";
        private const string OptionAlign = "align";

        public NyamcuFsFilesystemPlugin() : base("fs.nyamcufs", "nyamcufs", true, true, false)
        {
        }

        public override string DisplayName => "NyaMcuFs (MCU ROM filesystem)";
        public override string[] Aliases => new[] { "nyamcufs", "nyamcu", "nyamcu-fs", "nmfs" };
        public override bool SupportWrite => true;

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption(OptionAlign, FilesystemOptionType.Integer, "1",
                "File data offset alignment for generated images (power of two, 1..65536)")
        };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < NyamcuFsImage.HeaderSize))
                return false;

            var Data = Image.Materialize();
            return (Data != null) && (NyamcuFsImage.TryParse(Data) != null);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new NyamcuFsReader(Data);
            return new BaseFsReader(FsType.Unknown, Reader, Reader.TotalSize);
        }

        public override Writer GetFilesystemWriter(LinuxFilesystem Fs)
        {
            return new BaseFsWriter(new NyamcuFsBuilder(ReadInt(Fs, OptionAlign, 1)));
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if (Fs == null)
                return false;

            var Align = ReadInt(Fs, OptionAlign, 1);
            var Builder = new NyamcuFsBuilder(Align);
            BaseFsWriter.Populate(Builder, Fs);
            if (!Builder.TryValidate(out var Error))
            {
                Log.Error(0, Error);
                return false;
            }
            return true;
        }

        private static int ReadInt(LinuxFilesystem Fs, string Name, int Default)
        {
            var Value = Fs.GetFilesystemOption(OptionFormat, Name);
            return Int32.TryParse(Value, out var Parsed) ? Parsed : Default;
        }
    }
}
