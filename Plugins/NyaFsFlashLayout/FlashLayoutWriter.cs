using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Composite;
using NyaFsFlashLayout.Types;
using System;

namespace NyaFsFlashLayout
{
    /// <summary>
    /// Rewrites a raw flash dump by preserving its layout and replacing only dirty
    /// partitions. A replacement larger than its declared slot is rejected; shorter
    /// content is padded with 0xFF (erased flash).
    /// </summary>
    public static class FlashLayoutWriter
    {
        public static byte[] Build(BaseImageBlob Blob, out string Error)
        {
            Error = null;
            try
            {
                var Root = Blob?.BuildPlan?.Root;
                var Source = Root?.Raw;
                if (Source == null)
                {
                    Error = "Flash layout writer needs an existing source image";
                    return null;
                }

                if (!FlashLayout.TryParse(Source, out var Layout))
                {
                    Error = "Source is not a recognized SPI flash layout";
                    return null;
                }

                if (!IsDirty(Root))
                    return Source;

                var Result = (byte[])Source.Clone();
                foreach (var Region in Layout.Regions)
                {
                    var Child = FindChild(Root, Region.Offset);
                    if (Child == null)
                        continue;

                    if (Child.Removed)
                    {
                        // Dropped region: erase it (0xFF), keep the layout/slot.
                        Array.Fill(Result, (byte)0xFF, (int)Region.Offset, (int)Region.Size);
                        continue;
                    }

                    if (!IsDirty(Child))
                        continue;

                    var Data = GetChildData(Child);
                    if (Data == null)
                        continue;
                    if (Data.Length > Region.Size)
                    {
                        Error = $"Partition '{Region.Name}' is too large for its source slot " +
                            $"({Data.Length} > {Region.Size} bytes)";
                        return null;
                    }

                    var Offset = (int)Region.Offset;
                    Buffer.BlockCopy(Data, 0, Result, Offset, Data.Length);
                    if (Data.Length < Region.Size)
                        Array.Fill(Result, (byte)0xFF, Offset + Data.Length, (int)(Region.Size - Data.Length));
                }

                return Result;
            }
            catch (Exception E)
            {
                Error = E.Message;
                return null;
            }
        }

        private static bool IsDirty(ImageBuildNode Node)
        {
            if (Node == null)
                return false;
            if (Node.Dirty)
                return true;

            foreach (var Child in Node.Children)
                if (IsDirty(Child))
                    return true;

            return false;
        }

        private static ImageBuildNode FindChild(ImageBuildNode Root, long Offset)
        {
            foreach (var Child in Root.Children)
                if (Child.Offset.HasValue && (Child.Offset.Value == Offset))
                    return Child;

            return null;
        }

        private static byte[] GetChildData(ImageBuildNode Child)
        {
            if (!Child.Dirty && (Child.Raw != null))
                return Child.Raw;

            var Writer = new ImageBuildPlanWriter(new ImageBuildPlan(Child));
            var Result = Writer.Build(out _);
            return (Result != null) ? Result : Child.Raw;
        }
    }
}
