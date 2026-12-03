using NyaFs.Archives;
using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace NyaFsInstar
{
    /// <summary>
    /// INSTAR `update.pkg` (newer cameras, e.g. IN-8015).
    ///
    /// The file is a normal ZIP whose structure signatures are permuted and
    /// which carries a 128-byte vendor trailer after the EOCD:
    ///   local header      50 4B 03 07  (instead of 50 4B 03 04)
    ///   central directory 50 4B 01 08  (instead of 50 4B 01 02)
    ///   EOCD              50 4B 05 09  (instead of 50 4B 05 06)
    ///
    /// The plugin walks the real structures (so payload bytes are never touched),
    /// restores the standard signatures in a copy, drops the trailer and hands the
    /// result to the standard ZIP reader.
    /// </summary>
    public sealed class InstarPkgArchivePlugin : ArchivePlugin
    {
        private const uint LocalSig = 0x07034B50;    // 50 4B 03 07
        private const uint CentralSig = 0x08014B50;  // 50 4B 01 08
        private const uint EocdSig = 0x09054B50;     // 50 4B 05 09

        public InstarPkgArchivePlugin() : base("archive.instar-pkg", "instar-pkg")
        {
        }

        public override string DisplayName => "INSTAR update.pkg";
        public override string[] Aliases => new[] { "instar-pkg", "instar-pkg-archive" };
        public override int Priority => 110;
        public override string Description => "INSTAR update.pkg (ZIP with permuted signatures)";

        public override bool DetectArchive(ImageData Data)
        {
            if ((Data == null) || (Data.Length < 30))
                return false;

            if (Data.ReadUInt32(0) != LocalSig)
                return false;

            // The EOCD must be present in the tail (the file may carry a trailer).
            var Tail = (int)Math.Min(Data.Length, 0x10000);
            var Bytes = Data.ReadArray(Data.Length - Tail, Tail);
            return LastIndexOf(Bytes, EocdSig) >= 0;
        }

        public override IArchive Open(byte[] Data, out string Error)
        {
            Error = null;

            try
            {
                var Normalized = Normalize(Data);
                if (Normalized == null)
                {
                    Error = "cannot find INSTAR update.pkg structures";
                    return null;
                }

                return new Reader(Normalized);
            }
            catch (Exception E)
            {
                Error = "cannot open INSTAR update.pkg: " + E.Message;
                return null;
            }
        }

        private static byte[] Normalize(byte[] Data)
        {
            var Copy = (byte[])Data.Clone();

            // 1) Local headers, walked by their own sizes (payload untouched).
            var P = 0;
            var Locals = 0;
            while ((P + 30 <= Copy.Length) && (ReadU32(Copy, P) == LocalSig))
            {
                var NameLength = ReadU16(Copy, P + 26);
                var ExtraLength = ReadU16(Copy, P + 28);
                var CompressedSize = ReadU32(Copy, P + 18);

                Copy[P] = 0x50;
                Copy[P + 1] = 0x4B;
                Copy[P + 2] = 0x03;
                Copy[P + 3] = 0x04;

                P += 30 + NameLength + ExtraLength + (int)CompressedSize;
                Locals++;
            }

            if ((Locals == 0) || (P > Copy.Length))
                return null;

            // 2) EOCD (search from the tail; the vendor trailer follows it).
            var Eocd = LastIndexOf(Copy, EocdSig);
            if ((Eocd < 0) || (Eocd + 22 > Copy.Length))
                return null;

            var Entries = ReadU16(Copy, Eocd + 10);
            var CentralOffset = ReadU32(Copy, Eocd + 16);

            if ((CentralOffset != (uint)P) || (Entries != Locals))
                return null;

            // 3) Central directory entries.
            var Q = (int)CentralOffset;
            var Centrals = 0;
            while ((Q + 46 <= Eocd) && (ReadU32(Copy, Q) == CentralSig))
            {
                var NameLength = ReadU16(Copy, Q + 28);
                var ExtraLength = ReadU16(Copy, Q + 30);
                var CommentLength = ReadU16(Copy, Q + 32);

                Copy[Q] = 0x50;
                Copy[Q + 1] = 0x4B;
                Copy[Q + 2] = 0x01;
                Copy[Q + 3] = 0x02;

                Q += 46 + NameLength + ExtraLength + CommentLength;
                Centrals++;
            }

            if ((Centrals != Entries) || (Q != Eocd))
                return null;

            Copy[Eocd] = 0x50;
            Copy[Eocd + 1] = 0x4B;
            Copy[Eocd + 2] = 0x05;
            Copy[Eocd + 3] = 0x06;

            // 4) Drop the vendor trailer after the EOCD.
            var Result = new byte[Eocd + 22];
            Array.Copy(Copy, 0, Result, 0, Result.Length);
            return Result;
        }

        private static int LastIndexOf(byte[] Data, uint Signature)
        {
            for (var I = Data.Length - 4; I >= 0; I--)
                if (ReadU32(Data, I) == Signature)
                    return I;
            return -1;
        }

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static int ReadU16(byte[] Data, int Offset) =>
            Data[Offset] | (Data[Offset + 1] << 8);

        private sealed class Reader : IArchive
        {
            private readonly MemoryStream Stream;
            private readonly ZipArchive Zip;
            private readonly List<ArchiveEntry> Items = new List<ArchiveEntry>();

            public Reader(byte[] Data)
            {
                Stream = new MemoryStream(Data, false);
                Zip = new ZipArchive(Stream, ZipArchiveMode.Read, false);
                foreach (var Entry in Zip.Entries)
                {
                    var Name = Entry.FullName.Replace('\\', '/').TrimStart('/');
                    var IsDirectory = String.IsNullOrEmpty(Entry.Name) || Name.EndsWith("/", StringComparison.Ordinal);
                    if (String.IsNullOrEmpty(Name))
                        continue;

                    Items.Add(new ArchiveEntry
                    {
                        Name = IsDirectory ? Name.TrimEnd('/') : Name,
                        Size = Entry.Length,
                        IsDirectory = IsDirectory,
                        Reader = IsDirectory ? null : new Func<byte[]>(() => ReadEntry(Entry))
                    });
                }
            }

            public IEnumerable<ArchiveEntry> Entries => Items;

            private static byte[] ReadEntry(ZipArchiveEntry Entry)
            {
                if (Entry.Length > Int32.MaxValue)
                    return null;

                try
                {
                    using (var Input = Entry.Open())
                    using (var Output = new MemoryStream((int)Entry.Length))
                    {
                        Input.CopyTo(Output);
                        return Output.ToArray();
                    }
                }
                catch
                {
                    return null;
                }
            }

            public void Dispose()
            {
                Zip.Dispose();
                Stream.Dispose();
            }
        }
    }
}
