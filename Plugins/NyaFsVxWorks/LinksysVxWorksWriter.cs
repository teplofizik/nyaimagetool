using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;

namespace NyaFsVxWorks
{
    /// <summary>
    /// Rebuilds a Linksys VxWorks image: preserves the original 0x200 header fields
    /// (model, vendor, code pattern, date, versions, unknown bytes), rewrites the
    /// primary/trailing descriptors and file data, and recalculates the checksum.
    /// </summary>
    public sealed class LinksysVxWorksWriter
    {
        public byte[] Build(BaseImageBlob Blob, out string Error)
        {
            Error = null;

            var Root = (Blob != null) && (Blob.BuildPlan != null) ? Blob.BuildPlan.Root : null;
            var Source = Root?.Raw;
            if ((Source == null) || (Source.Length < LinksysVxWorksImage.HeaderSize))
            {
                Error = "Linksys VxWorks: source image is not loaded";
                return null;
            }

            var Image = LinksysVxWorksImage.TryParse(new ImageData(Source));
            if (Image == null)
            {
                Error = "Linksys VxWorks: source image header is invalid";
                return null;
            }

            var Parts = new List<(LinksysVxWorksImage.File File, byte[] Data)>();
            foreach (var File in Image.Files)
            {
                var Node = FindChild(Root, File.Name);
                if ((Node != null) && Node.Removed)
                    continue;

                var Data = GetData(Node, Source, File);
                if (Data == null)
                {
                    Error = "Linksys VxWorks: cannot read '" + File.Name + "'";
                    return null;
                }

                Parts.Add((File, Data));
            }

            if (Parts.Count == 0)
            {
                Error = "Linksys VxWorks: no files to write";
                return null;
            }

            if (!IsDirty(Root) && (Parts.Count == Image.Files.Length))
                return Source;

            long Total = LinksysVxWorksImage.HeaderSize;
            foreach (var Part in Parts)
                Total += Part.Data.Length;

            var Result = new byte[(Total + 3) / 4 * 4];
            Buffer.BlockCopy(Source, 0, Result, 0, LinksysVxWorksImage.HeaderSize);

            // Clear both descriptor arrays; they are rewritten in packing order.
            Array.Clear(Result, LinksysVxWorksImage.TrailingOffset, 8 * 8 * 2);

            long Offset = LinksysVxWorksImage.HeaderSize;
            var Primary = 0;
            var Trailing = 0;

            foreach (var Part in Parts)
            {
                var SlotBase = Part.File.Trailing
                    ? LinksysVxWorksImage.TrailingOffset
                    : LinksysVxWorksImage.DescriptorOffset;
                var Slot = Part.File.Trailing ? Trailing++ : Primary++;

                if (Slot >= LinksysVxWorksImage.DescriptorCount)
                {
                    Error = "Linksys VxWorks: too many files";
                    return null;
                }

                Buffer.BlockCopy(Part.Data, 0, Result, (int)Offset, Part.Data.Length);

                WriteBe32(Result, SlotBase + Slot * 8, (uint)Part.File.Id);
                WriteBe32(Result, SlotBase + Slot * 8 + 4, (uint)Part.Data.Length);

                Offset += Part.Data.Length;
            }

            WriteBe32(Result, 0x108, 0);
            uint Sum = 0;
            for (var I = 0; I < Result.Length; I += 4)
                Sum += ReadBe32(Result, I);
            WriteBe32(Result, 0x108, ~(Sum - 1));

            return Result;
        }

        private static ImageBuildNode FindChild(ImageBuildNode Root, string Name)
        {
            if (Root == null)
                return null;

            foreach (var Child in Root.Children)
                if (String.Equals(Child.Name, Name, StringComparison.OrdinalIgnoreCase))
                    return Child;

            return null;
        }

        private static byte[] GetData(ImageBuildNode Node, byte[] Source, LinksysVxWorksImage.File File)
        {
            if ((Node != null) && (Node.Raw != null) && (Node.Raw.Length > 0))
                return Node.Raw;

            if ((File.Offset < 0) || (File.Offset + File.Size > Source.Length))
                return null;

            var Data = new byte[File.Size];
            Buffer.BlockCopy(Source, (int)File.Offset, Data, 0, (int)File.Size);
            return Data;
        }

        private static bool IsDirty(ImageBuildNode Node)
        {
            if (Node == null)
                return false;
            if (Node.Dirty || Node.Removed)
                return true;

            foreach (var Child in Node.Children)
                if (IsDirty(Child))
                    return true;

            return false;
        }

        private static void WriteBe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 24);
            Data[Offset + 1] = (byte)(Value >> 16);
            Data[Offset + 2] = (byte)(Value >> 8);
            Data[Offset + 3] = (byte)Value;
        }

        private static uint ReadBe32(byte[] Data, int Offset) =>
            (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) | (Data[Offset + 2] << 8) | Data[Offset + 3]);
    }
}
