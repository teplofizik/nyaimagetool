using System;
using NyaFs.Filesystem.Universal;

namespace NyaFsQcow2
{
    /// <summary>Read-only IRandomAccessStore view over a QCOW2 virtual disk.</summary>
    public sealed class Qcow2DiskStore : IRandomAccessStore
    {
        private readonly Qcow2Image Image;

        public Qcow2DiskStore(Qcow2Image Image)
        {
            this.Image = Image ?? throw new ArgumentNullException(nameof(Image));
        }

        public long Length => Image.VirtualSize;

        public void Read(long Offset, byte[] Buffer, int BufferOffset, int Count) =>
            Image.ReadBytes(Offset, Buffer, BufferOffset, Count);

        public void Write(long Offset, byte[] Buffer, int BufferOffset, int Count) =>
            throw new NotSupportedException("QCOW2 write is not supported");

        public void Dispose()
        {
        }
    }
}
