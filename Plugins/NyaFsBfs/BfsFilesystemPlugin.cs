using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;

namespace NyaFsBfs
{
    /// <summary>Be File System (BeOS / Haiku BFS) filesystem plugin (read/write).</summary>
    public sealed class BfsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "Be File System (BeOS/Haiku BFS) reader and writer (1/2/4/8 KiB blocks, B+tree directories, attributes, symlinks).";

        public BfsFilesystemPlugin() : base("fs.bfs", "bfs", true, true, false)
        {
        }

        public override string DisplayName => "Be File System (BeOS/Haiku)";
        public override string[] Aliases => new[] { "beos-bfs", "haiku-bfs", "befs" };
        public override string[] Extensions => new[] { "bfs", "be" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("block-size", FilesystemOptionType.Enum, "2048",
                "BFS block/inode size", new[] { "1024", "2048", "4096", "8192" }),
            new FilesystemOption("name", FilesystemOptionType.String, "NyaBFS",
                "Volume label (up to 31 bytes)"),
            new FilesystemOption("max-run-blocks", FilesystemOptionType.Integer, "0",
                "Maximum blocks per data run (0 = coalesce; useful for testing fragmentation)")
        };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < 1024))
                return false;
            return BfsReader.IsBfsHeader(Image.ReadArray(0, 1024));
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new BfsReader(Data);
            return new BaseFsReader(FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        private static uint GetBlockSize(LinuxFilesystem Fs)
        {
            string Value = Fs.GetFilesystemOption("bfs", "block-size", "2048");
            if (!UInt32.TryParse(Value, out uint BlockSize))
                BlockSize = 2048;
            if ((BlockSize != 1024) && (BlockSize != 2048) && (BlockSize != 4096) && (BlockSize != 8192))
                BlockSize = 2048;
            return BlockSize;
        }

        private static int GetMaxRunBlocks(LinuxFilesystem Fs)
        {
            string Value = Fs.GetFilesystemOption("bfs", "max-run-blocks", "0");
            if (!Int32.TryParse(Value, out int Result) || (Result < 0))
                Result = 0;
            return Result;
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            uint BlockSize = GetBlockSize(Fs);
            string Name = Fs.GetFilesystemOption("bfs", "name", "NyaBFS") ?? "NyaBFS";
            int MaxRun = GetMaxRunBlocks(Fs);
            bool Fixed = Fs.FsSize > 0;
            long Size = BfsWriter.ImageSize(Fs, BlockSize);
            return new BfsWriter(Size, BlockSize, Name, MaxRun, !Fixed);
        }

        public override bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            uint BlockSize = GetBlockSize(Fs);
            string Name = Fs.GetFilesystemOption("bfs", "name", "NyaBFS") ?? "NyaBFS";
            int MaxRun = GetMaxRunBlocks(Fs);
            if (System.Text.Encoding.UTF8.GetByteCount(Name) > 31)
                return false;
            bool Fixed = Fs.FsSize > 0;
            long Size = BfsWriter.ImageSize(Fs, BlockSize);
            return new BfsWriter(Size, BlockSize, Name, MaxRun, !Fixed).CheckFilesystem(Fs);
        }
    }
}
