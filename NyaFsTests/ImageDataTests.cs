using NyaFs.ImageFormat;
using Xunit;

namespace NyaFsTests
{
    public class ImageDataTests
    {
        [Fact]
        public void Window_Materialize_Returns_Slice()
        {
            var Raw = new byte[64];
            for (var I = 0; I < Raw.Length; I++)
                Raw[I] = (byte)I;

            var Full = new ImageData(Raw, "x.bin");
            Assert.Same(Raw, Full.Materialize());

            var Window = Full.Window(16, 16);

            // Raw is the backing array by contract (it ignores Offset)...
            Assert.Equal(64, Window.Raw.Length);

            // ...while Materialize returns exactly the window payload, and caches it.
            var Slice = Window.Materialize();
            Assert.Equal(16, Slice.Length);
            Assert.Equal(16, Slice[0]);
            Assert.Equal(31, Slice[15]);
            Assert.Same(Slice, Window.Materialize());

            // Store-backed window: Offset is normalized to 0, same bytes.
            var StoreView = new ImageData(Full.ToStore(), 32, 8, "");
            var Stored = StoreView.Materialize();
            Assert.Equal(8, Stored.Length);
            Assert.Equal(32, Stored[0]);
            Assert.Equal(39, Stored[7]);
        }
    }
}
