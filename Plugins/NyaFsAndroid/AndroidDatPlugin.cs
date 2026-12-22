using NyaFs.Filesystem.Universal;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace NyaFsAndroid
{
    /// <summary>One contiguous target block range written from the `.new.dat` stream.</summary>
    public sealed class AndroidTransferRange
    {
        public readonly long TargetStart;
        public readonly long TargetEnd;
        public readonly long DataBlockOffset;

        public AndroidTransferRange(long TargetStart, long TargetEnd, long DataBlockOffset)
        {
            this.TargetStart = TargetStart;
            this.TargetEnd = TargetEnd;
            this.DataBlockOffset = DataBlockOffset;
        }
    }

    /// <summary>Parsed Android block-OTA `*.transfer.list` (BBOTA v1..4).</summary>
    public sealed class AndroidTransferList
    {
        public const int BlockSize = 4096;

        public readonly string Path;
        public readonly int Version;
        public readonly long TotalBlocks;
        public readonly long OutputBlocks;
        public readonly long NewDataBlocks;
        public readonly long NewCommandBlocks;
        public readonly long ZeroBlocks;
        public readonly long EraseBlocks;
        public readonly int NewRanges;
        public readonly int CommandCount;
        public readonly string[] UnsupportedCommands;
        public readonly AndroidTransferRange[] Ranges;
        public readonly bool Valid;
        public readonly string Error;

        public long OutputSize => OutputBlocks * BlockSize;
        public long NewDataSize => NewDataBlocks * BlockSize;
        public bool Readable => Valid && (UnsupportedCommands.Length == 0);

        private AndroidTransferList(string Path, int Version, long TotalBlocks, long OutputBlocks,
            long NewDataBlocks, long NewCommandBlocks, long ZeroBlocks, long EraseBlocks,
            int NewRanges, int CommandCount, string[] Unsupported, AndroidTransferRange[] Ranges,
            bool Valid, string Error)
        {
            this.Path = Path;
            this.Version = Version;
            this.TotalBlocks = TotalBlocks;
            this.OutputBlocks = OutputBlocks;
            this.NewDataBlocks = NewDataBlocks;
            this.NewCommandBlocks = NewCommandBlocks;
            this.ZeroBlocks = ZeroBlocks;
            this.EraseBlocks = EraseBlocks;
            this.NewRanges = NewRanges;
            this.CommandCount = CommandCount;
            this.UnsupportedCommands = Unsupported ?? Array.Empty<string>();
            this.Ranges = Ranges ?? Array.Empty<AndroidTransferRange>();
            this.Valid = Valid;
            this.Error = Error;
        }

        public static AndroidTransferList Parse(string FilePath)
        {
            try
            {
                var Lines = File.ReadAllLines(FilePath);
                return ParseLines(FilePath, Lines);
            }
            catch (Exception E)
            {
                return new AndroidTransferList(FilePath, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                    Array.Empty<string>(), Array.Empty<AndroidTransferRange>(), false,
                    "cannot read transfer list: " + E.Message);
            }
        }

        public static AndroidTransferList ParseLines(string FilePath, string[] Lines)
        {
            if ((Lines == null) || (Lines.Length < 2))
                return Invalid(FilePath, "transfer list is too short");

            var Index = 0;
            if (!Int32.TryParse(Lines[Index++].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int Version) ||
                (Version < 1) || (Version > 4))
                return Invalid(FilePath, "unsupported transfer list version");

            if (!Int64.TryParse(Lines[Index++].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long TotalBlocks) ||
                (TotalBlocks < 0))
                return Invalid(FilePath, "invalid total block count");

            if (Version >= 2)
            {
                // Number of simultaneous stash entries (unused) and the maximum
                // number of stashed blocks.
                if (Lines.Length < Index + 2)
                    return Invalid(FilePath, "incomplete transfer list header");
                if (!Int64.TryParse(Lines[Index++].Trim(), out _))
                    return Invalid(FilePath, "invalid stash entry count");
                if (!Int64.TryParse(Lines[Index++].Trim(), out _))
                    return Invalid(FilePath, "invalid stash block count");
            }

            long OutputBlocks = 0;
            long NewDataBlocks = 0;
            long NewCommandBlocks = 0;
            long ZeroBlocks = 0;
            long EraseBlocks = 0;
            int CommandCount = 0;
            var Ranges = new List<AndroidTransferRange>();
            var Unsupported = new List<string>();

            for (; Index < Lines.Length; Index++)
            {
                var Line = (Lines[Index] ?? "").Trim();
                if (Line.Length == 0)
                    continue;

                var Parts = Line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (Parts.Length == 0)
                    continue;

                var Cmd = Parts[0];
                if (Char.IsDigit(Cmd[0]))
                    continue;

                CommandCount++;

                if ((Cmd == "new") || (Cmd == "zero") || (Cmd == "erase"))
                {
                    if (Parts.Length < 2)
                        return Invalid(FilePath, $"missing range set for '{Cmd}'");

                    if (!TryParseRanges(Line.Substring(Line.IndexOf(Cmd, StringComparison.Ordinal) + Cmd.Length).Trim(), out var Pairs, out var RangeError))
                        return Invalid(FilePath, $"invalid range set in '{Cmd}': {RangeError}");

                    foreach (var Pair in Pairs)
                    {
                        long Begin = Pair.Item1;
                        long End = Pair.Item2;
                        if ((Begin < 0) || (End <= Begin))
                            return Invalid(FilePath, $"invalid block range {Begin}..{End}");
                        if (End > (Int64.MaxValue / BlockSize))
                            return Invalid(FilePath, "block range is too large");

                        long Count = End - Begin;
                        if (Cmd == "new")
                        {
                            if ((NewDataBlocks > Int64.MaxValue / 2) || (Count > Int64.MaxValue - NewDataBlocks))
                                return Invalid(FilePath, "new data size overflow");
                            Ranges.Add(new AndroidTransferRange(Begin, End, NewDataBlocks));
                            NewDataBlocks += Count;
                            NewCommandBlocks += Count;
                        }
                        else if (Cmd == "zero")
                            ZeroBlocks += Count;
                        else
                            EraseBlocks += Count;

                        if (End > OutputBlocks)
                            OutputBlocks = End;
                    }
                }
                else if ((Cmd == "move") || (Cmd == "bsdiff") || (Cmd == "imgdiff") ||
                         (Cmd == "stash") || (Cmd == "free") || (Cmd == "source"))
                {
                    if (!Unsupported.Contains(Cmd))
                        Unsupported.Add(Cmd);
                    // Best effort: count target ranges for the reported output size.
                    if ((Cmd == "move") || (Cmd == "bsdiff") || (Cmd == "imgdiff"))
                    {
                        int RangeToken = (Cmd == "move") ? 2 : 5;
                        if (Parts.Length > RangeToken)
                        {
                            if (TryParseRanges(Parts[RangeToken], out var Pairs, out _))
                            {
                                foreach (var Pair in Pairs)
                                    if (Pair.Item2 > OutputBlocks)
                                        OutputBlocks = Pair.Item2;
                            }
                        }
                    }
                }
                else
                {
                    if (!Unsupported.Contains(Cmd))
                        Unsupported.Add(Cmd);
                }
            }

            if (Ranges.Count == 0 && Unsupported.Count == 0)
                return Invalid(FilePath, "transfer list has no data commands");

            var Sorted = Ranges.ToArray();
            Array.Sort(Sorted, (A, B) => A.TargetStart.CompareTo(B.TargetStart));
            for (int I = 1; I < Sorted.Length; I++)
            {
                if (Sorted[I].TargetStart < Sorted[I - 1].TargetEnd)
                    return Invalid(FilePath, "overlapping target ranges in transfer list");
            }

            return new AndroidTransferList(FilePath, Version, TotalBlocks, OutputBlocks,
                NewDataBlocks, NewCommandBlocks, ZeroBlocks, EraseBlocks,
                Ranges.Count, CommandCount, Unsupported.ToArray(), Sorted, true, null);
        }

        private static AndroidTransferList Invalid(string Path, string Error) =>
            new AndroidTransferList(Path, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                Array.Empty<string>(), Array.Empty<AndroidTransferRange>(), false, Error);

        /// <summary>
        /// Parse a RangeSet raw string: `count,x0,x1,x2,x3,...` where count is the
        /// number of endpoint values and pairs are end-exclusive [begin, end).
        /// </summary>
        private static bool TryParseRanges(string Text, out List<(long, long)> Pairs, out string Error)
        {
            Pairs = new List<(long, long)>();
            Error = null;
            if (String.IsNullOrEmpty(Text))
            {
                Error = "empty range set";
                return false;
            }

            var Tokens = Text.Split(',');
            if (Tokens.Length < 3)
            {
                Error = "range set is too short";
                return false;
            }

            if (!Int32.TryParse(Tokens[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int Count) ||
                (Count <= 0) || ((Count & 1) != 0) || (Tokens.Length != Count + 1))
            {
                Error = "range count does not match";
                return false;
            }

            for (int I = 0; I < Count; I += 2)
            {
                if (!Int64.TryParse(Tokens[I + 1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long Begin) ||
                    !Int64.TryParse(Tokens[I + 2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long End))
                {
                    Error = "non-numeric range endpoint";
                    return false;
                }
                Pairs.Add((Begin, End));
            }
            return true;
        }
    }

    /// <summary>
    /// Read-only random access view of the raw partition image reconstructed
    /// from an Android `.new.dat(.br)` stream plus its `transfer.list`.
    /// The decompressed data stream is materialized lazily into memory (small
    /// images) or a delete-on-close temporary file (large images).
    /// </summary>
    public sealed class AndroidDataStore : IRandomAccessStore
    {
        private const long MemoryLimit = 256L * 1024 * 1024;

        private readonly AndroidTransferList Transfer;
        private readonly byte[] SourceBytes;
        private readonly string SourcePath;
        private readonly bool Brotli;

        private readonly object DataLock = new object();
        private bool DataReady;
        private byte[] DataBytes;
        private FileStream DataFile;
        private bool Disposed;

        internal AndroidDataStore(AndroidTransferList Transfer, byte[] SourceBytes, string SourcePath, bool Brotli)
        {
            this.Transfer = Transfer;
            this.SourceBytes = SourceBytes;
            this.SourcePath = SourcePath;
            this.Brotli = Brotli;
        }

        ~AndroidDataStore()
        {
            Dispose(false);
        }

        public long Length => Transfer.OutputSize;

        public void Read(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            if ((Offset < 0) || (Count < 0) || (Offset + Count > Length))
                throw new ArgumentOutOfRangeException(nameof(Offset));
            if ((Buffer == null) || (BufferOffset < 0) || (BufferOffset + Count > Buffer.Length))
                throw new ArgumentException("buffer range is invalid");
            if (Count == 0)
                return;

            int Done = 0;
            while (Done < Count)
            {
                long Pos = Offset + Done;
                long Block = Pos / AndroidTransferList.BlockSize;
                int InBlock = (int)(Pos % AndroidTransferList.BlockSize);
                int Chunk = Math.Min(Count - Done, AndroidTransferList.BlockSize - InBlock);
                var Range = FindRange(Block);
                if (Range == null)
                {
                    Array.Clear(Buffer, BufferOffset + Done, Chunk);
                }
                else
                {
                    long DataOffset = (Range.DataBlockOffset + (Block - Range.TargetStart)) * AndroidTransferList.BlockSize + InBlock;
                    ReadNewData(DataOffset, Buffer, BufferOffset + Done, Chunk);
                }
                Done += Chunk;
            }
        }

        private AndroidTransferRange FindRange(long Block)
        {
            var Ranges = Transfer.Ranges;
            int Lo = 0;
            int Hi = Ranges.Length - 1;
            while (Lo <= Hi)
            {
                int Mid = Lo + ((Hi - Lo) >> 1);
                var R = Ranges[Mid];
                if (Block < R.TargetStart)
                    Hi = Mid - 1;
                else if (Block >= R.TargetEnd)
                    Lo = Mid + 1;
                else
                    return R;
            }
            return null;
        }

        private void ReadNewData(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            lock (DataLock)
            {
                if (Disposed)
                    throw new ObjectDisposedException(nameof(AndroidDataStore));
                EnsureData();
                long Expected = Transfer.NewDataSize;
                if ((Offset < 0) || (Offset >= Expected))
                    throw new InvalidDataException("Android .new.dat stream is shorter than declared by transfer.list");
                int Readable = (int)Math.Min(Count, Expected - Offset);
                if (Readable < Count)
                {
                    if (DataBytes != null)
                    {
                        System.Buffer.BlockCopy(DataBytes, (int)Offset, Buffer, BufferOffset, Readable);
                    }
                    else
                    {
                        ReadFromFile(Offset, Buffer, BufferOffset, Readable);
                    }
                    Array.Clear(Buffer, BufferOffset + Readable, Count - Readable);
                    return;
                }

                if (DataBytes != null)
                    System.Buffer.BlockCopy(DataBytes, (int)Offset, Buffer, BufferOffset, Count);
                else
                    ReadFromFile(Offset, Buffer, BufferOffset, Count);
            }
        }

        private void ReadFromFile(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            if (DataFile == null)
                throw new InvalidDataException("Android .new.dat temporary file is unavailable");
            DataFile.Position = Offset;
            int Done = 0;
            while (Done < Count)
            {
                int Read = DataFile.Read(Buffer, BufferOffset + Done, Count - Done);
                if (Read <= 0)
                    throw new InvalidDataException("unexpected end of Android .new.dat data");
                Done += Read;
            }
        }

        private void EnsureData()
        {
            if (DataReady)
                return;
            DataReady = true;

            long Expected = Transfer.NewDataSize;
            if (Expected == 0)
            {
                DataBytes = Array.Empty<byte>();
                return;
            }

            Stream Base = null;
            Stream Input = null;
            FileStream Temp = null;
            try
            {
                if (SourceBytes != null)
                    Base = new MemoryStream(SourceBytes, false);
                else if (!String.IsNullOrEmpty(SourcePath) && File.Exists(SourcePath))
                    Base = new FileStream(SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
                else
                    throw new InvalidDataException("Android .new.dat source is unavailable");

                Input = Brotli
                    ? new BrotliStream(Base, CompressionMode.Decompress)
                    : (Stream)Base;

                if ((Expected <= MemoryLimit) && (Expected <= Int32.MaxValue))
                {
                    var Result = new byte[Expected];
                    int Done = 0;
                    while (Done < Expected)
                    {
                        int Read = Input.Read(Result, Done, (int)Math.Min(1 << 20, Expected - Done));
                        if (Read <= 0)
                            throw new InvalidDataException($"Android .new.dat is truncated: {Done} of {Expected} bytes");
                        Done += Read;
                    }
                    DataBytes = Result;
                }
                else
                {
                    var TempPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                        "nya-android-dat-" + Guid.NewGuid().ToString("N") + ".bin");
                    Temp = new FileStream(TempPath, FileMode.CreateNew, FileAccess.ReadWrite,
                        FileShare.Read, 1 << 16, FileOptions.DeleteOnClose);
                    var Buffer = new byte[1 << 20];
                    long Done = 0;
                    while (Done < Expected)
                    {
                        int Want = (int)Math.Min(Buffer.Length, Expected - Done);
                        int Read = Input.Read(Buffer, 0, Want);
                        if (Read <= 0)
                            throw new InvalidDataException($"Android .new.dat is truncated: {Done} of {Expected} bytes");
                        Temp.Write(Buffer, 0, Read);
                        Done += Read;
                    }
                    Temp.Flush();
                    DataFile = Temp;
                    Temp = null;
                }
            }
            catch
            {
                if (Temp != null)
                {
                    try { Temp.Dispose(); } catch { }
                }
                DataReady = false;
                throw;
            }
            finally
            {
                if (Input != null && !ReferenceEquals(Input, Base))
                {
                    try { Input.Dispose(); } catch { }
                }
                if (Base != null)
                {
                    try { Base.Dispose(); } catch { }
                }
            }
        }

        public void Write(long Offset, byte[] Buffer, int BufferOffset, int Count) =>
            throw new NotSupportedException("Android block OTA data is read-only");

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        private void Dispose(bool Disposing)
        {
            lock (DataLock)
            {
                if (Disposed)
                    return;
                Disposed = true;
                DataBytes = null;
                if (DataFile != null)
                {
                    try { DataFile.Dispose(); } catch { }
                    DataFile = null;
                }
            }
        }
    }

    /// <summary>
    /// Android full-OTA block data (`system.new.dat` / `system.new.dat.br`)
    /// combined with the sibling `system.transfer.list`. Read-only.
    /// </summary>
    public sealed class NyaFsDatPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Android full-OTA block data (`system.new.dat` / `system.new.dat.br`) combined with the sibling " +
            "`system.transfer.list`. Read-only.";

        public NyaFsDatPlugin() : base("image.android-dat", "android-dat")
        {
        }

        public override string DisplayName => "Android block OTA data";
        public override string[] Aliases => new[] { "android-dat", "newdat", "new-dat", "transfer-list", "sdat" };
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Magic | DetectionCapabilities.ExplicitFormat;
        public override int Priority => 105;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private sealed class Parsed
        {
            public string TransferPath;
            public AndroidTransferList Transfer;
            public bool Brotli;
            public string DataName;
            public byte[] SourceBytes;
            public string SourcePath;
            public string Error;
        }

        private static bool IsBlockDataName(string Name, out bool Brotli, out string BaseName)
        {
            Brotli = false;
            BaseName = null;
            if (String.IsNullOrEmpty(Name))
                return false;

            var FileName = System.IO.Path.GetFileName(Name);
            if (FileName.EndsWith(".new.dat.br", StringComparison.OrdinalIgnoreCase))
            {
                Brotli = true;
                BaseName = FileName.Substring(0, FileName.Length - ".new.dat.br".Length);
                return true;
            }
            if (FileName.EndsWith(".new.dat", StringComparison.OrdinalIgnoreCase))
            {
                BaseName = FileName.Substring(0, FileName.Length - ".new.dat".Length);
                return true;
            }
            return false;
        }

        private static Parsed Parse(ImageData Image)
        {
            var Result = new Parsed();
            if (Image == null)
            {
                Result.Error = "no image data";
                return Result;
            }

            var SourceName = Image.SourceName;
            if (!IsBlockDataName(SourceName, out bool Brotli, out var BaseName))
            {
                Result.Error = "file name does not end with .new.dat or .new.dat.br";
                return Result;
            }
            Result.Brotli = Brotli;
            Result.DataName = String.IsNullOrEmpty(BaseName) ? "system" : BaseName;

            string Full = SourceName;
            try { Full = System.IO.Path.GetFullPath(SourceName); } catch { }
            var Dir = System.IO.Path.GetDirectoryName(Full) ?? "";
            var TransferPath = System.IO.Path.Combine(Dir, BaseName + ".transfer.list");
            Result.TransferPath = TransferPath;
            if (!File.Exists(TransferPath))
            {
                Result.Error = $"sibling transfer list '{System.IO.Path.GetFileName(TransferPath)}' not found";
                return Result;
            }

            Result.Transfer = AndroidTransferList.Parse(TransferPath);
            if (!Result.Transfer.Valid)
            {
                Result.Error = Result.Transfer.Error;
                return Result;
            }
            if (!Result.Transfer.Readable)
            {
                Result.Error = "incremental transfer list commands are not supported (" +
                    String.Join(", ", Result.Transfer.UnsupportedCommands) + ")";
                return Result;
            }
            if (Result.Transfer.OutputSize <= 0)
            {
                Result.Error = "transfer list produces an empty image";
                return Result;
            }

            if (Image.RawOrNull != null)
            {
                // Memory-backed input: keep the array itself so the lazily created
                // store is independent of the ImageData lifetime.
                if ((Image.Offset == 0) && (Image.Length == Image.RawOrNull.Length))
                    Result.SourceBytes = Image.RawOrNull;
                else if (Image.Length <= Int32.MaxValue)
                    Result.SourceBytes = Image.ReadArray(0, Image.Length);
            }
            else if (!String.IsNullOrEmpty(Image.SourceName) && File.Exists(Image.SourceName))
            {
                Result.SourcePath = Image.SourceName;
            }
            else if (Image.CanMaterialize)
            {
                Result.SourceBytes = Image.Materialize();
            }
            else
            {
                Result.Error = "block data source cannot be read";
            }
            return Result;
        }

        public override bool DetectImage(ImageData Image)
        {
            if (Image == null)
                return false;
            if (!IsBlockDataName(Image.SourceName, out _, out _))
                return false;
            var Parsed = Parse(Image);
            return Parsed.Transfer != null;
        }

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var P = Parse(Image);
            if ((P.Transfer == null) || (P.Error != null) || (P.Transfer.OutputSize <= 0))
                return Array.Empty<ContainedImage>();
            if ((P.SourceBytes == null) && (P.SourcePath == null))
                return Array.Empty<ContainedImage>();

            var Store = new AndroidDataStore(P.Transfer, P.SourceBytes, P.SourcePath, P.Brotli);
            var ChildName = P.DataName + ".img";
            var Data = new ImageData(Store, 0, P.Transfer.OutputSize, ChildName);
            var Desc = $"Android block OTA image v{P.Transfer.Version}, " +
                $"{P.Transfer.OutputBlocks} blocks, {P.Transfer.CommandCount} commands";
            return new[]
            {
                new ContainedImage(ChildName, ImageKind.Unknown, null, 0, P.Transfer.OutputSize,
                    null, CompressionType.IH_COMP_NONE, null, Desc,
                    null, false, true, Data)
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var P = Parse(Image);
            if (P.Transfer == null)
            {
                yield return new KeyValuePair<string, string>("readable", "false");
                if (!String.IsNullOrEmpty(P.Error))
                    yield return new KeyValuePair<string, string>("unsupported", P.Error);
                yield break;
            }

            var T = P.Transfer;
            yield return new KeyValuePair<string, string>("version", T.Version.ToString());
            yield return new KeyValuePair<string, string>("blocks", T.OutputBlocks.ToString());
            yield return new KeyValuePair<string, string>("output-size", T.OutputSize.ToString());
            yield return new KeyValuePair<string, string>("total-blocks", T.TotalBlocks.ToString());
            yield return new KeyValuePair<string, string>("commands", T.CommandCount.ToString());
            yield return new KeyValuePair<string, string>("new-blocks", T.NewCommandBlocks.ToString());
            yield return new KeyValuePair<string, string>("new-ranges", T.NewRanges.ToString());
            yield return new KeyValuePair<string, string>("zero-blocks", T.ZeroBlocks.ToString());
            yield return new KeyValuePair<string, string>("erase-blocks", T.EraseBlocks.ToString());
            yield return new KeyValuePair<string, string>("data-size", T.NewDataSize.ToString());
            yield return new KeyValuePair<string, string>("compression", P.Brotli ? "brotli" : "none");
            yield return new KeyValuePair<string, string>("transfer-list", System.IO.Path.GetFileName(P.TransferPath ?? ""));
            yield return new KeyValuePair<string, string>("readable", T.Readable && (P.Error == null) ? "true" : "false");
            if ((P.Error != null) || !T.Readable)
                yield return new KeyValuePair<string, string>("unsupported",
                    P.Error ?? ("transfer list commands: " + String.Join(", ", T.UnsupportedCommands)));
        }

        public override string ReadDescription(ImageData Image)
        {
            var P = Parse(Image);
            if (P.Transfer == null)
                return "Android block OTA data" + (String.IsNullOrEmpty(P.Error) ? "" : " (" + P.Error + ")");
            var T = P.Transfer;
            return $"Android block OTA data v{T.Version} ({(P.Brotli ? "brotli" : "raw")}, " +
                $"{T.OutputBlocks} blocks, {T.NewCommandBlocks} new blocks)";
        }
    }
}
