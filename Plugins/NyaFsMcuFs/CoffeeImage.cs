using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsMcuFs
{
    /// <summary>
    /// Contiki / Contiki-NG Coffee file system (CFS, flat namespace) with the
    /// standard platform geometry: 256-byte pages, 16-byte name field
    /// (max 15 characters), 26-byte file header and optional micro logs.
    ///
    /// Physical NOR flash images store logical bytes inverted (erased flash
    /// 0xFF = logical 0x00); logical images (erased 0x00) are also accepted.
    /// The parser detects both bit conventions.
    ///
    /// File header (26 bytes, logical little-endian fields):
    ///   0x00 coffee_page_t log_page      (u16)
    ///   0x02 u16 log_records
    ///   0x04 u16 log_record_size
    ///   0x06 coffee_page_t max_pages     (u16)
    ///   0x08 u8  deprecated_eof_hint
    ///   0x09 u8  flags (valid 1, allocated 2, obsolete 4, modified 8, log 16, isolated 32)
    ///   0x0A char name[16]
    ///
    /// A file occupies max_pages consecutive pages; data starts after the
    /// header on the first page and continues through the extent.  The length
    /// is the position of the last non-zero data byte (trailing zero bytes are
    /// not stored by Coffee).  A modified file's header points to an active
    /// log file (flag 0x10); the log extent holds a u16 region index table
    /// followed by log_records region snapshots.  The latest record for a
    /// region overrides bytes at region*log_record_size in the base file.
    ///
    /// Reference: contiki-ng os/storage/cfs/cfs-coffee.c (BSD-3-Clause).
    /// </summary>
    public sealed class CoffeeImage
    {
        public const int PageSize = 256;
        public const int NameLength = 16;
        public const int MaxNameBytes = NameLength - 1;
        public const int HeaderSize = 26;
        public const long MaxSize = 8L * 1024 * 1024;

        public const byte FlagValid = 0x01;
        public const byte FlagAllocated = 0x02;
        public const byte FlagObsolete = 0x04;
        public const byte FlagModified = 0x08;
        public const byte FlagLog = 0x10;
        public const byte FlagIsolated = 0x20;

        public sealed class Entry
        {
            public string Name;
            public byte[] Content;
            public int Page;
            public int MaxPages;
            public bool Modified;
        }

        private sealed class Header
        {
            public int Page;
            public ushort LogPage;
            public ushort LogRecords;
            public ushort LogRecordSize;
            public ushort MaxPages;
            public byte Flags;
            public byte[] NameBytes;
            public string Name;
            public bool IsLog => (Flags & FlagLog) != 0;
            public bool IsObsolete => (Flags & FlagObsolete) != 0;
            public bool IsModified => (Flags & FlagModified) != 0;
        }

        public readonly byte[] Logical;
        public readonly bool Physical;
        public readonly bool Complete;
        public readonly Entry[] Entries;
        public readonly int PageCount;
        public readonly int ValidHeaders;

        public long TotalSize => Logical.Length;

        private CoffeeImage(byte[] Logical, bool Physical, bool Complete, Entry[] Entries,
            int ValidHeaders)
        {
            this.Logical = Logical;
            this.Physical = Physical;
            this.Complete = Complete;
            this.Entries = Entries;
            this.PageCount = Logical.Length / PageSize;
            this.ValidHeaders = ValidHeaders;
        }

        public static bool Detect(byte[] Data) => TryParse(Data, true) != null;

        public static ushort ReadU16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        public static void WriteU16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        public static string NormalizePath(string Path)
        {
            if (string.IsNullOrEmpty(Path))
                return "";
            Path = Path.Replace('\\', '/');
            while (Path.StartsWith("./"))
                Path = Path.Substring(2);
            while (Path.Contains("//"))
                Path = Path.Replace("//", "/");
            if (Path.StartsWith("/"))
                Path = Path.Substring(1);
            return Path.Trim('/');
        }

        private static bool DecodeHeaderName(byte[] Logical, int Offset, out string Name, out byte[] Bytes)
        {
            Name = null;
            Bytes = new byte[NameLength];
            Buffer.BlockCopy(Logical, Offset + 10, Bytes, 0, NameLength);
            // read_header() forces name[COFFEE_NAME_LENGTH - 1] = '\0'.
            int Len = 0;
            while (Len < MaxNameBytes && Bytes[Len] != 0)
                Len++;
            if (Len == 0)
                return false;
            try
            {
                Name = new UTF8Encoding(false, true).GetString(Bytes, 0, Len);
            }
            catch
            {
                return false;
            }
            if (Name.Contains("/") || Name.IndexOf('\0') >= 0)
                return false;
            return true;
        }

        private static int PageCountBytes(long Size, int HeaderSize, int PageSize) =>
            (int)((Size + HeaderSize + PageSize - 1) / PageSize);

        private static bool TryResolveLogCount(Header File, Header Log, out int RecordSize, out int Records)
        {
            RecordSize = (File.LogRecordSize != 0) ? File.LogRecordSize : PageSize;
            Records = 0;
            if ((RecordSize <= 0) || (RecordSize > PageSize))
                return false;
            long CapacityBytes = (long)Log.MaxPages * PageSize - HeaderSize;
            if (File.LogRecords != 0)
            {
                Records = File.LogRecords;
                return (long)Records * (2 + RecordSize) <= CapacityBytes;
            }
            // Header log_records is zero when the platform default
            // COFFEE_LOG_SIZE was used: infer N from the log extent size.
            int Best = 0;
            int MaxN = (int)(CapacityBytes / (2 + RecordSize));
            for (int N = 1; N <= MaxN; N++)
            {
                if (PageCountBytes((long)N * (2 + RecordSize), HeaderSize, PageSize) == Log.MaxPages)
                {
                    if (N > Best)
                        Best = N;
                }
            }
            if (Best == 0)
                return false;
            Records = Best;
            return true;
        }

        private static byte[] ExtractBaseContent(byte[] Logical, int Page, int MaxPages)
        {
            int DataStart = Page * PageSize + HeaderSize;
            int DataEnd = (Page + MaxPages) * PageSize;
            int Last = DataEnd - 1;
            while (Last >= DataStart && Logical[Last] == 0)
                Last--;
            int Len = (Last >= DataStart) ? (Last - DataStart + 1) : 0;
            byte[] Content = new byte[Len];
            if (Len > 0)
                Buffer.BlockCopy(Logical, DataStart, Content, 0, Len);
            return Content;
        }

        private static CoffeeImage TryParseGeometry(byte[] Raw, bool Inverted, bool RequireHeader)
        {
            int PageCount = Raw.Length / PageSize;
            if ((PageCount == 0) || (Raw.Length % PageSize != 0))
                return null;
            byte[] Logical = new byte[Raw.Length];
            bool AllErased = true;
            if (Inverted)
            {
                for (int I = 0; I < Raw.Length; I++)
                {
                    Logical[I] = (byte)(Raw[I] ^ 0xFF);
                    if (Logical[I] != 0)
                        AllErased = false;
                }
            }
            else
            {
                Buffer.BlockCopy(Raw, 0, Logical, 0, Raw.Length);
                for (int I = 0; I < Raw.Length; I++)
                    if (Raw[I] != 0) { AllErased = false; break; }
            }

            bool Complete = true;
            int ValidHeaders = 0;
            var Files = new List<Header>();
            var Logs = new Dictionary<int, Header>();

            for (int Page = 0; Page < PageCount;)
            {
                int Off = Page * PageSize;
                byte Flags = Logical[Off + 9];
                if ((Flags & FlagAllocated) == 0)
                {
                    Page++;
                    continue;
                }
                if ((Flags & FlagIsolated) != 0)
                {
                    Page++;
                    continue;
                }
                ushort MaxPages = ReadU16(Logical, Off + 6);
                if ((MaxPages == 0) || (Page + MaxPages > PageCount))
                {
                    Complete = false;
                    Page++;
                    continue;
                }
                bool IsValid = (Flags & FlagValid) != 0;
                bool IsObsolete = (Flags & FlagObsolete) != 0;
                if (!IsObsolete && !IsValid)
                {
                    Complete = false;
                    Page++;
                    continue;
                }
                ushort LogPage = ReadU16(Logical, Off + 0);
                ushort LogRecords = ReadU16(Logical, Off + 2);
                ushort LogRecordSize = ReadU16(Logical, Off + 4);
                if (LogRecordSize > PageSize)
                {
                    Complete = false;
                    Page += MaxPages;
                    continue;
                }
                if (((Flags & FlagModified) != 0) && (LogPage >= PageCount))
                {
                    Complete = false;
                    Page += MaxPages;
                    continue;
                }
                ValidHeaders++;
                if (!IsObsolete)
                {
                    if (!DecodeHeaderName(Logical, Off, out string Name, out byte[] NameBytes))
                    {
                        Complete = false;
                        Page += MaxPages;
                        continue;
                    }
                    var H = new Header
                    {
                        Page = Page,
                        LogPage = LogPage,
                        LogRecords = LogRecords,
                        LogRecordSize = LogRecordSize,
                        MaxPages = MaxPages,
                        Flags = Flags,
                        NameBytes = NameBytes,
                        Name = Name
                    };
                    if (H.IsLog)
                    {
                        Logs[Page] = H;
                    }
                    else
                    {
                        Files.Add(H);
                    }
                }
                Page += MaxPages;
            }

            if (RequireHeader && ValidHeaders == 0)
                return null;
            if (!RequireHeader && ValidHeaders == 0 && !AllErased)
                return null;

            var Entries = new List<Entry>();
            var SeenNames = new HashSet<string>(StringComparer.Ordinal);
            Files.Sort((A, B) => A.Page.CompareTo(B.Page));
            foreach (var File in Files)
            {
                if (!SeenNames.Add(File.Name))
                {
                    Complete = false;
                    continue;
                }
                byte[] Content = ExtractBaseContent(Logical, File.Page, File.MaxPages);
                bool Modified = File.IsModified;
                if (Modified)
                {
                    if (!Logs.TryGetValue(File.LogPage, out Header Log) || !Log.IsLog ||
                        (Log.IsObsolete) || (Log.Name != File.Name))
                    {
                        Complete = false;
                    }
                    else if (!TryResolveLogCount(File, Log, out int RecordSize, out int Records))
                    {
                        Complete = false;
                    }
                    else
                    {
                        int LogDataStart = Log.Page * PageSize + HeaderSize;
                        int IndexBytes = Records * 2;
                        int RecordBase = LogDataStart + IndexBytes;
                        long LogExtentEnd = (long)(Log.Page + Log.MaxPages) * PageSize;
                        if (RecordBase + (long)Records * RecordSize > LogExtentEnd)
                        {
                            Complete = false;
                        }
                        else
                        {
                            // Records are applied in order; the latest record
                            // for a region wins (matches read_log_page).
                            for (int I = 0; I < Records; I++)
                            {
                                int RegionPlusOne = ReadU16(Logical, LogDataStart + I * 2);
                                if (RegionPlusOne == 0)
                                    continue;
                                long Region = RegionPlusOne - 1;
                                long FileOffset = Region * RecordSize;
                                if (FileOffset >= Content.Length)
                                    continue;
                                int Copy = (int)Math.Min(RecordSize, Content.Length - FileOffset);
                                int Src = RecordBase + I * RecordSize;
                                Buffer.BlockCopy(Logical, Src, Content, (int)FileOffset, Copy);
                            }
                        }
                    }
                }
                Entries.Add(new Entry
                {
                    Name = File.Name,
                    Content = Content,
                    Page = File.Page,
                    MaxPages = File.MaxPages,
                    Modified = Modified
                });
            }

            return new CoffeeImage(Logical, Inverted, Complete, Entries.ToArray(), ValidHeaders);
        }

        public static CoffeeImage TryParse(byte[] Raw, bool RequireHeader = true)
        {
            if ((Raw == null) || (Raw.Length < PageSize) || (Raw.Length > MaxSize) ||
                (Raw.Length % PageSize != 0))
                return null;

            CoffeeImage Inverted = TryParseGeometry(Raw, true, RequireHeader);
            CoffeeImage Direct = TryParseGeometry(Raw, false, RequireHeader);
            if ((Inverted == null) && (Direct == null))
                return null;
            if ((Inverted != null) && (Direct == null))
                return Inverted;
            if ((Direct != null) && (Inverted == null))
                return Direct;
            if (Inverted.ValidHeaders != Direct.ValidHeaders)
                return (Inverted.ValidHeaders > Direct.ValidHeaders) ? Inverted : Direct;
            if (Inverted.Entries.Length != Direct.Entries.Length)
                return (Inverted.Entries.Length > Direct.Entries.Length) ? Inverted : Direct;
            return Inverted;
        }

        public static string Normalize(string Path) => NormalizePath(Path);
    }
}
