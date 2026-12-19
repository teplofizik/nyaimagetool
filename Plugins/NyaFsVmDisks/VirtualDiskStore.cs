using System;
using NyaFs.Filesystem.Universal;

namespace NyaFsVmDisks
{
    public interface IVirtualDiskImage : IDisposable
    {
        long VirtualSize { get; }
        void ReadBytes(long Offset, byte[] Buffer, int BufferOffset, int Count);
    }

    /// <summary>Read-only store view over any supported VM virtual disk image.</summary>
    public sealed class VirtualDiskStore : IRandomAccessStore
    {
        private readonly IVirtualDiskImage Image;

        internal VirtualDiskStore(IVirtualDiskImage Image)
        {
            this.Image = Image ?? throw new ArgumentNullException(nameof(Image));
        }

        public long Length => Image.VirtualSize;

        public void Read(long Offset, byte[] Buffer, int BufferOffset, int Count) =>
            Image.ReadBytes(Offset, Buffer, BufferOffset, Count);

        public void Write(long Offset, byte[] Buffer, int BufferOffset, int Count) =>
            throw new NotSupportedException("Virtual disk write is not supported");

        public void Dispose()
        {
            Image.Dispose();
        }
    }
}
