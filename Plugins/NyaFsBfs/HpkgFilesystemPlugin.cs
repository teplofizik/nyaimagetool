using NyaFs.Filesystem.Universal;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;

namespace NyaFsBfs
{
    /// <summary>Haiku package (.hpkg, HPKG format 2.x) reader and writer.</summary>
    public sealed class HpkgFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "Haiku package (.hpkg) reader and writer: compressed heap (none/zlib/zstd), package attributes, files/directories/symlinks, permissions, times and xattrs.";

        public HpkgFilesystemPlugin() : base("fs.hpkg", "hpkg", true, true, false)
        {
        }

        public override string DisplayName => "Haiku package (HPKG)";
        public override string[] Aliases => new[] { "haiku-hpkg", "haiku-package", "hpkg-package" };
        public override string[] Extensions => new[] { "hpkg" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("name", FilesystemOptionType.String, "nyafs",
                "Package name (package:name)"),
            new FilesystemOption("version", FilesystemOptionType.String, "1.0.0",
                "Package version: major[.minor[.micro]][-prerelease]"),
            new FilesystemOption("revision", FilesystemOptionType.Integer, "1",
                "Package version revision"),
            new FilesystemOption("arch", FilesystemOptionType.Enum, "x86_64",
                "Package architecture",
                new[] { "any", "x86", "x86_gcc2", "source", "x86_64", "ppc", "arm", "m68k", "sparc", "arm64", "riscv64" }),
            new FilesystemOption("summary", FilesystemOptionType.String, "",
                "Package summary (defaults to the package name)"),
            new FilesystemOption("description", FilesystemOptionType.String, "",
                "Package description"),
            new FilesystemOption("vendor", FilesystemOptionType.String, "NyaImageTool",
                "Package vendor"),
            new FilesystemOption("packager", FilesystemOptionType.String, "NyaImageTool",
                "Package packager"),
            new FilesystemOption("license", FilesystemOptionType.String, "",
                "Package license (optional)"),
            new FilesystemOption("install-path", FilesystemOptionType.String, "",
                "Package install path (optional, e.g. /boot/system)"),
            new FilesystemOption("compression", FilesystemOptionType.Enum, "zlib",
                "Heap compression", new[] { "none", "zlib", "zstd" })
        };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < HpkgFormat.HeaderSize))
                return false;
            return HpkgReader.IsHpkgHeader(Image.ReadArray(0, HpkgFormat.HeaderSize), Image.Length);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new HpkgReader(Data);
            return new BaseFsReader(FsType.Unknown, Reader, Reader.PackageSize);
        }

        private static uint GetRevision(LinuxFilesystem Fs)
        {
            string Value = Fs.GetFilesystemOption("hpkg", "revision", "1");
            return UInt32.TryParse(Value, out uint Result) ? Result : 1u;
        }

        private static string GetOption(LinuxFilesystem Fs, string Name, string Default) =>
            Fs.GetFilesystemOption("hpkg", Name, Default) ?? Default;

        private static HpkgWriter MakeWriter(LinuxFilesystem Fs)
        {
            return new HpkgWriter(
                GetOption(Fs, "name", "nyafs"),
                GetOption(Fs, "version", "1.0.0"),
                GetRevision(Fs),
                GetOption(Fs, "arch", "x86_64"),
                GetOption(Fs, "summary", ""),
                GetOption(Fs, "description", ""),
                GetOption(Fs, "vendor", "NyaImageTool"),
                GetOption(Fs, "packager", "NyaImageTool"),
                GetOption(Fs, "license", ""),
                GetOption(Fs, "install-path", ""),
                GetOption(Fs, "compression", "zlib"));
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => MakeWriter(Fs);

        public override bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            try
            {
                return MakeWriter(Fs).CheckFilesystem(Fs);
            }
            catch
            {
                return false;
            }
        }
    }
}
