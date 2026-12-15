using NyaFs.Filesystem.SquashFs;
using NyaFs.Filesystem.SquashFs.Types;
using NyaFs.ImageFormat;
using NyaFsAllwinner;
using System;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class AllwinnerSquashFsTests
    {
        [Fact]
        public void Standard_Superblock_Is_Left_To_Core()
        {
            var Image = SmallRootfs();
            var Plugin = new SunxiSquashFsFilesystemPlugin();

            Assert.True(SunxiSquashFs.IsStandard(Image));
            Assert.False(SunxiSquashFs.IsShuffled(Image));
            Assert.False(Plugin.DetectFilesystem(new ImageData(Image)));
        }

        [Fact]
        public void Shuffled_Superblock_Is_Detected_And_Fixed()
        {
            var Image = SmallRootfs();
            ShuffleSuperblock(Image);

            var Plugin = new SunxiSquashFsFilesystemPlugin();
            Assert.False(SunxiSquashFs.IsStandard(Image));
            Assert.True(SunxiSquashFs.IsShuffled(Image));
            Assert.True(Plugin.DetectFilesystem(new ImageData(Image)));

            var Copy = (byte[])Image.Clone();
            var Reader = Plugin.GetFilesystemReader(Copy);
            Assert.NotNull(Reader);
            Assert.True(SunxiSquashFs.IsStandard(Copy));

            var Core = new NyaFs.Filesystem.SquashFs.SquashFsReader(Copy);
            Assert.Equal("allwinner-squashfs",
                Encoding.UTF8.GetString(Core.Read("/etc/device_info")));
        }

        [Fact]
        public void Fix_Is_Idempotent_On_Standard_Image()
        {
            var Image = SmallRootfs();
            Assert.True(SunxiSquashFs.TryFix(Image));
            Assert.True(SunxiSquashFs.IsStandard(Image));
            Assert.True(SunxiSquashFs.TryFix(Image));
        }

        private static byte[] SmallRootfs()
        {
            var Builder = new SquashFsBuilder(SqCompressionType.Xz, 0x40000);
            Builder.Directory("/", 0, 0, 0x1ED);
            Builder.Directory("/etc", 0, 0, 0x1ED);
            Builder.File("/etc/device_info", Encoding.ASCII.GetBytes("allwinner-squashfs"), 0, 0, 0x1A4);
            return Builder.GetFilesystemImage();
        }

        /// <summary>Inverse of the vendor shuffle: inode_count at 0x1C, rest shifted by -4.</summary>
        private static void ShuffleSuperblock(byte[] Image)
        {
            var Standard = new byte[0x20];
            Buffer.BlockCopy(Image, 0, Standard, 0, 0x20);

            var Shuffled = new byte[0x20];
            Buffer.BlockCopy(Standard, 0, Shuffled, 0, 4);
            Buffer.BlockCopy(Standard, 0x08, Shuffled, 0x04, 0x18);
            Buffer.BlockCopy(Standard, 0x04, Shuffled, 0x1C, 4);
            Buffer.BlockCopy(Shuffled, 0, Image, 0, 0x20);
        }
    }
}
