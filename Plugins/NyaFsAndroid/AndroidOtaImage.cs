using NyaFs.ImageFormat.Compressors;
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace NyaFsAndroid
{
    /// <summary>
    /// Android A/B OTA update payload (`CrAU`, update_engine / brillo payload).
    /// Header: magic, u64 version, u64 manifest_size, and for v2 a u32
    /// metadata_signature_size; then a protobuf DeltaArchiveManifest, an
    /// optional metadata signature blob, and operation data blobs.
    /// </summary>
    public sealed class AndroidOtaImage
    {
        public const long MaxExtractBytes = 1024L * 1024 * 1024;
        private static readonly byte[] Magic = { (byte)'C', (byte)'r', (byte)'A', (byte)'U' };

        public enum OperationType : ulong
        {
            Replace = 0,
            ReplaceBz = 1,
            Move = 2,
            Bsdiff = 3,
            SourceCopy = 4,
            SourceBsdiff = 5,
            Zero = 6,
            Discard = 7,
            ReplaceXz = 8,
            Puffdiff = 9,
            BrotliBsdiff = 10,
            Zucchini = 11,
            Lz4diffBsdiff = 12,
            Lz4diffPuffdiff = 13
        }

        public sealed class Extent
        {
            public ulong StartBlock;
            public ulong NumBlocks;
        }

        public sealed class Operation
        {
            public OperationType Type;
            public bool HasDataOffset;
            public ulong DataOffset;
            public bool HasDataLength;
            public ulong DataLength;
            public Extent[] SourceExtents = Array.Empty<Extent>();
            public Extent[] DestinationExtents = Array.Empty<Extent>();
            public ulong? SourceLength;
            public ulong? DestinationLength;

            public bool NeedsSource =>
                (Type == OperationType.Bsdiff) || (Type == OperationType.SourceCopy) ||
                (Type == OperationType.SourceBsdiff) || (Type == OperationType.BrotliBsdiff) ||
                (Type == OperationType.Puffdiff) || (Type == OperationType.Zucchini) ||
                (Type == OperationType.Lz4diffBsdiff) || (Type == OperationType.Lz4diffPuffdiff);

            public string TypeName
            {
                get
                {
                    switch (Type)
                    {
                        case OperationType.Replace: return "REPLACE";
                        case OperationType.ReplaceBz: return "REPLACE_BZ";
                        case OperationType.Move: return "MOVE";
                        case OperationType.Bsdiff: return "BSDIFF";
                        case OperationType.SourceCopy: return "SOURCE_COPY";
                        case OperationType.SourceBsdiff: return "SOURCE_BSDIFF";
                        case OperationType.Zero: return "ZERO";
                        case OperationType.Discard: return "DISCARD";
                        case OperationType.ReplaceXz: return "REPLACE_XZ";
                        case OperationType.Puffdiff: return "PUFFDIFF";
                        case OperationType.BrotliBsdiff: return "BROTLI_BSDIFF";
                        case OperationType.Zucchini: return "ZUCCHINI";
                        case OperationType.Lz4diffBsdiff: return "LZ4DIFF_BSDIFF";
                        case OperationType.Lz4diffPuffdiff: return "LZ4DIFF_PUFFDIFF";
                        default: return "TYPE_" + (ulong)Type;
                    }
                }
            }
        }

        public sealed class Partition
        {
            public string Name;
            public string FilesystemType;
            public string Version;
            public ulong Size;
            public byte[] Hash;
            public Operation[] Operations = Array.Empty<Operation>();
            public byte[] Content;

            public bool SelfContained
            {
                get
                {
                    foreach (var Operation in Operations)
                        if (Operation.NeedsSource)
                            return false;
                    return true;
                }
            }

            public bool Extractable => SelfContained && (Size > 0) && (Size <= MaxExtractBytes);
        }

        public readonly bool Correct;
        public readonly ulong Version;
        public readonly ulong ManifestSize;
        public readonly uint MetadataSignatureSize;
        public readonly uint BlockSize;
        public readonly uint MinorVersion;
        public readonly bool PartialUpdate;
        public readonly string SecurityPatchLevel;
        public readonly ulong MaxTimestamp;
        public readonly long DataStart;
        public readonly Partition[] Partitions;
        public readonly byte[] Manifest;

        private readonly byte[] Data;

        private AndroidOtaImage(byte[] Data, ulong Version, ulong ManifestSize, uint MetadataSignatureSize,
            byte[] ManifestBytes, long DataStart, uint BlockSize, uint MinorVersion, bool PartialUpdate,
            string SecurityPatchLevel, ulong MaxTimestamp, Partition[] Partitions)
        {
            this.Data = Data;
            this.Version = Version;
            this.ManifestSize = ManifestSize;
            this.MetadataSignatureSize = MetadataSignatureSize;
            this.Manifest = ManifestBytes;
            this.DataStart = DataStart;
            this.BlockSize = BlockSize;
            this.MinorVersion = MinorVersion;
            this.PartialUpdate = PartialUpdate;
            this.SecurityPatchLevel = SecurityPatchLevel;
            this.MaxTimestamp = MaxTimestamp;
            this.Partitions = Partitions;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static AndroidOtaImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 20))
                return null;

            for (var I = 0; I < Magic.Length; I++)
                if (Data[I] != Magic[I])
                    return null;

            var Version = ReadU64(Data, 4);
            if ((Version != 1) && (Version != 2))
                return null;

            var ManifestSize = ReadU64(Data, 12);
            var HeaderSize = (Version >= 2) ? 24 : 20;
            if ((ManifestSize == 0) || (ManifestSize > (ulong)(Data.Length - HeaderSize)))
                return null;

            var MetadataSignatureSize = (Version >= 2) ? ReadU32(Data, 20) : 0;
            var DataStart = (long)HeaderSize + (long)ManifestSize + MetadataSignatureSize;
            if ((DataStart < 0) || (DataStart > Data.Length))
                return null;

            var ManifestBytes = new byte[ManifestSize];
            Buffer.BlockCopy(Data, HeaderSize, ManifestBytes, 0, (int)ManifestSize);

            var Manifest = ProtoMessage.TryParse(ManifestBytes);
            if (Manifest == null)
                return null;

            var BlockSize = (uint)(Manifest.Varint(3) ?? 4096);
            var MinorVersion = (uint)(Manifest.Varint(12) ?? 0);
            var PartialUpdate = (Manifest.Varint(16) ?? 0) != 0;
            var SecurityPatch = Manifest.String(18);
            var MaxTimestamp = (ulong)(Manifest.Varint(14) ?? 0);

            if ((BlockSize == 0) || (BlockSize > 1024 * 1024))
                return null;

            var Partitions = new List<Partition>();
            foreach (var PartitionMessage in Manifest.Messages(13))
            {
                var Name = PartitionMessage.String(1);
                if (String.IsNullOrEmpty(Name))
                    return null;

                var Partition = new Partition
                {
                    Name = Name,
                    FilesystemType = PartitionMessage.String(4),
                    Version = PartitionMessage.String(17)
                };

                var Info = PartitionMessage.Message(7);
                if (Info != null)
                {
                    Partition.Size = (ulong)(Info.Varint(1) ?? 0);
                    Partition.Hash = Info.Bytes(2);
                }

                var Operations = new List<Operation>();
                foreach (var OperationMessage in PartitionMessage.Messages(8))
                {
                    var Op = new Operation
                    {
                        Type = (OperationType)(OperationMessage.Varint(1) ?? 0),
                        HasDataOffset = OperationMessage.HasField(2),
                        DataOffset = (ulong)(OperationMessage.Varint(2) ?? 0),
                        HasDataLength = OperationMessage.HasField(3),
                        DataLength = (ulong)(OperationMessage.Varint(3) ?? 0),
                        SourceLength = OperationMessage.Varint(5),
                        DestinationLength = OperationMessage.Varint(7)
                    };
                    Op.SourceExtents = ParseExtents(OperationMessage.Messages(4));
                    Op.DestinationExtents = ParseExtents(OperationMessage.Messages(6));
                    Operations.Add(Op);
                }
                Partition.Operations = Operations.ToArray();

                if (Partition.Size == 0)
                {
                    ulong End = 0;
                    foreach (var Operation in Partition.Operations)
                        foreach (var Extent in Operation.DestinationExtents)
                        {
                            var Current = Extent.StartBlock + Extent.NumBlocks;
                            if (Current > End)
                                End = Current;
                        }
                    Partition.Size = End * BlockSize;
                }

                Partitions.Add(Partition);
            }

            return new AndroidOtaImage(Data, Version, ManifestSize, MetadataSignatureSize, ManifestBytes,
                DataStart, BlockSize, MinorVersion, PartialUpdate, SecurityPatch, MaxTimestamp, Partitions.ToArray());
        }

        public byte[] Extract(Partition Partition, out string Error)
        {
            Error = null;
            if (Partition == null)
            {
                Error = "partition not found";
                return null;
            }

            if (Partition.Content != null)
                return Partition.Content;

            if (!Partition.SelfContained)
            {
                Error = "delta payload: operations require the source partition";
                return null;
            }

            if (Partition.Size == 0)
            {
                Error = "partition size is unknown";
                return null;
            }

            if (Partition.Size > MaxExtractBytes)
            {
                Error = "partition is too large to materialize (" + Partition.Size + " bytes)";
                return null;
            }

            var Output = new byte[(int)Partition.Size];
            foreach (var Operation in Partition.Operations)
            {
                var Raw = GetOperationData(Operation, Output, out Error);
                if (Error != null)
                    return null;

                switch (Operation.Type)
                {
                    case OperationType.Zero:
                    case OperationType.Discard:
                        ClearExtents(Output, Operation.DestinationExtents);
                        break;

                    case OperationType.Replace:
                    case OperationType.ReplaceBz:
                    case OperationType.ReplaceXz:
                    case OperationType.Move:
                        WriteExtents(Output, Operation.DestinationExtents, Raw);
                        break;

                    default:
                        Error = "unsupported operation " + Operation.TypeName;
                        return null;
                }
            }

            if ((Partition.Hash != null) && (Partition.Hash.Length > 0))
            {
                var Actual = SHA256.HashData(Output);
                if (!SameBytes(Actual, Partition.Hash))
                {
                    Error = "partition hash mismatch";
                    return null;
                }
            }

            Partition.Content = Output;
            return Output;
        }

        private byte[] GetOperationData(Operation Operation, byte[] Output, out string Error)
        {
            Error = null;

            switch (Operation.Type)
            {
                case OperationType.Zero:
                case OperationType.Discard:
                    return Array.Empty<byte>();

                case OperationType.Move:
                    return GatherExtents(Output, Operation.SourceExtents);

                case OperationType.Replace:
                case OperationType.ReplaceBz:
                case OperationType.ReplaceXz:
                    if (!Operation.HasDataOffset || !Operation.HasDataLength)
                    {
                        Error = "operation " + Operation.TypeName + " has no data";
                        return null;
                    }

                    var Blob = ReadBlob(Operation.DataOffset, Operation.DataLength);
                    if (Blob == null)
                    {
                        Error = "operation data is outside the payload";
                        return null;
                    }

                    try
                    {
                        if (Operation.Type == OperationType.ReplaceBz)
                            return Bzip2.Decompress(Blob);
                        if (Operation.Type == OperationType.ReplaceXz)
                            return Xz.Decompress(Blob);
                        return Blob;
                    }
                    catch (Exception Ex)
                    {
                        Error = "cannot decompress " + Operation.TypeName + ": " + Ex.Message;
                        return null;
                    }

                default:
                    Error = "unsupported operation " + Operation.TypeName;
                    return null;
            }
        }

        private byte[] ReadBlob(ulong Offset, ulong Length)
        {
            if (Offset > (ulong)(Data.Length - DataStart))
                return null;

            var Start = DataStart + (long)Offset;
            if ((Start < 0) || (Length > (ulong)(Data.Length - Start)))
                return null;

            var Result = new byte[(int)Length];
            Buffer.BlockCopy(Data, (int)Start, Result, 0, (int)Length);
            return Result;
        }

        private void WriteExtents(byte[] Output, Extent[] Extents, byte[] Raw)
        {
            long Position = 0;
            foreach (var Extent in Extents)
            {
                var Start = (long)Extent.StartBlock * BlockSize;
                var Length = (long)Extent.NumBlocks * BlockSize;
                if ((Start < 0) || (Start >= Output.Length) || (Length <= 0))
                    continue;

                if (Length > Output.Length - Start)
                    Length = Output.Length - Start;

                var Available = Math.Max(0, Raw.Length - Position);
                var Copy = (int)Math.Min(Length, Available);
                if (Copy > 0)
                    Buffer.BlockCopy(Raw, (int)Position, Output, (int)Start, Copy);
                if (Copy < Length)
                    Array.Clear(Output, (int)(Start + Copy), (int)(Length - Copy));
                Position += Copy;
            }
        }

        private void ClearExtents(byte[] Output, Extent[] Extents)
        {
            foreach (var Extent in Extents)
            {
                var Start = (long)Extent.StartBlock * BlockSize;
                var Length = (long)Extent.NumBlocks * BlockSize;
                if ((Start < 0) || (Start >= Output.Length) || (Length <= 0))
                    continue;

                if (Length > Output.Length - Start)
                    Length = Output.Length - Start;
                Array.Clear(Output, (int)Start, (int)Length);
            }
        }

        private byte[] GatherExtents(byte[] Output, Extent[] Extents)
        {
            var Result = new List<byte>();
            foreach (var Extent in Extents)
            {
                var Start = (long)Extent.StartBlock * BlockSize;
                var Length = (long)Extent.NumBlocks * BlockSize;
                if ((Start < 0) || (Start >= Output.Length) || (Length <= 0))
                    continue;

                if (Length > Output.Length - Start)
                    Length = Output.Length - Start;

                var Chunk = new byte[Length];
                Buffer.BlockCopy(Output, (int)Start, Chunk, 0, (int)Length);
                Result.AddRange(Chunk);
            }
            return Result.ToArray();
        }

        private static Extent[] ParseExtents(List<ProtoMessage> Messages)
        {
            var Result = new List<Extent>();
            foreach (var Message in Messages)
                Result.Add(new Extent
                {
                    StartBlock = (ulong)(Message.Varint(1) ?? 0),
                    NumBlocks = (ulong)(Message.Varint(2) ?? 0)
                });
            return Result.ToArray();
        }

        private static bool SameBytes(byte[] A, byte[] B)
        {
            if (A.Length != B.Length)
                return false;
            for (var I = 0; I < A.Length; I++)
                if (A[I] != B[I])
                    return false;
            return true;
        }

        private static ulong ReadU64(byte[] Data, long Offset) =>
            ((ulong)Data[Offset] << 56) | ((ulong)Data[Offset + 1] << 48) |
            ((ulong)Data[Offset + 2] << 40) | ((ulong)Data[Offset + 3] << 32) |
            ((ulong)Data[Offset + 4] << 24) | ((ulong)Data[Offset + 5] << 16) |
            ((ulong)Data[Offset + 6] << 8) | Data[Offset + 7];

        private static uint ReadU32(byte[] Data, long Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
            ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];

        /// <summary>Minimal protobuf wire-format reader (varint / length-delimited / skip).</summary>
        private sealed class ProtoMessage
        {
            private sealed class Field
            {
                public int Number;
                public int Wire;
                public ulong Value;
                public byte[] Data;
            }

            private readonly List<Field> Fields = new List<Field>();

            public static ProtoMessage TryParse(byte[] Data)
            {
                try
                {
                    var Result = new ProtoMessage();
                    var Position = 0;
                    while (Position < Data.Length)
                    {
                        var Key = ReadVarint(Data, ref Position);
                        var Number = (int)(Key >> 3);
                        var Wire = (int)(Key & 7);
                        if (Number <= 0)
                            return null;

                        var Field = new Field { Number = Number, Wire = Wire };
                        switch (Wire)
                        {
                            case 0:
                                Field.Value = ReadVarint(Data, ref Position);
                                break;

                            case 1:
                                if (Position + 8 > Data.Length)
                                    return null;
                                Position += 8;
                                break;

                            case 2:
                                var Length = ReadVarint(Data, ref Position);
                                if (Length > (ulong)(Data.Length - Position))
                                    return null;
                                Field.Data = new byte[Length];
                                Buffer.BlockCopy(Data, Position, Field.Data, 0, (int)Length);
                                Position += (int)Length;
                                break;

                            case 5:
                                if (Position + 4 > Data.Length)
                                    return null;
                                Position += 4;
                                break;

                            default:
                                return null;
                        }

                        Result.Fields.Add(Field);
                    }

                    return Result;
                }
                catch
                {
                    return null;
                }
            }

            public bool HasField(int Number)
            {
                foreach (var Field in Fields)
                    if ((Field.Number == Number) && (Field.Wire == 0))
                        return true;
                return false;
            }

            public ulong? Varint(int Number)
            {
                foreach (var Field in Fields)
                    if ((Field.Number == Number) && (Field.Wire == 0))
                        return Field.Value;
                return null;
            }

            public byte[] Bytes(int Number)
            {
                foreach (var Field in Fields)
                    if ((Field.Number == Number) && (Field.Wire == 2))
                        return Field.Data;
                return null;
            }

            public string String(int Number)
            {
                var Data = Bytes(Number);
                return (Data == null) ? null : Encoding.UTF8.GetString(Data);
            }

            public ProtoMessage Message(int Number)
            {
                var Data = Bytes(Number);
                return (Data == null) ? null : TryParse(Data);
            }

            public List<ProtoMessage> Messages(int Number)
            {
                var Result = new List<ProtoMessage>();
                foreach (var Field in Fields)
                    if ((Field.Number == Number) && (Field.Wire == 2))
                    {
                        var Message = TryParse(Field.Data);
                        if (Message != null)
                            Result.Add(Message);
                    }
                return Result;
            }

            private static ulong ReadVarint(byte[] Data, ref int Position)
            {
                ulong Value = 0;
                var Shift = 0;
                while (true)
                {
                    if (Position >= Data.Length || Shift > 63)
                        throw new InvalidOperationException("bad varint");

                    var Byte = Data[Position++];
                    Value |= (ulong)(Byte & 0x7F) << Shift;
                    if ((Byte & 0x80) == 0)
                        return Value;
                    Shift += 7;
                }
            }
        }
    }
}
