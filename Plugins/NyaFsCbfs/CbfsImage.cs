using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsCbfs
{
    /// <summary>
    /// coreboot CBFS (Coreboot File System): components start with "LARCHIVE";
    /// each component header has data length, type, checksum and name offset.
    /// The master header is a component whose data starts with "ORBC" and gives
    /// the ROM size/alignment. Read-only.
    /// </summary>
    public sealed class CbfsImage
    {
        public const int ComponentHeaderSize = 24;
        public const int MasterHeaderSize = 0x20;

        public sealed class Component
        {
            public readonly string Name;
            public readonly uint Type;
            public readonly long Offset;
            public readonly byte[] Data;

            public Component(string Name, uint Type, long Offset, byte[] Data)
            {
                this.Name = Name;
                this.Type = Type;
                this.Offset = Offset;
                this.Data = Data;
            }
        }

        public readonly bool Correct;
        public readonly byte[] Raw;
        public readonly Component[] Components;
        public readonly uint RomSize;
        public readonly uint BootBlockSize;
        public readonly uint Alignment;
        public readonly uint Architecture;

        private CbfsImage(byte[] Raw, Component[] Components, uint RomSize, uint BootBlockSize,
            uint Alignment, uint Architecture)
        {
            this.Raw = Raw;
            this.Components = Components;
            this.RomSize = RomSize;
            this.BootBlockSize = BootBlockSize;
            this.Alignment = Alignment;
            this.Architecture = Architecture;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static CbfsImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < ComponentHeaderSize))
                return null;

            var Start = FindMagic(Data, 0, Data.Length, Encoding.ASCII.GetBytes("LARCHIVE"));
            if (Start < 0)
                return null;

            var Components = new List<Component>();
            long Position = Start;

            while ((Position + ComponentHeaderSize <= Data.Length) &&
                   Match(Data, Position, Encoding.ASCII.GetBytes("LARCHIVE")))
            {
                var Header = Slice(Data, Position, ComponentHeaderSize);
                var DataLength = ReadBe32(Header, 8);
                var Type = ReadBe32(Header, 12);
                var NameOffset = ReadBe32(Header, 20);

                if ((NameOffset < ComponentHeaderSize) ||
                    (Position + NameOffset + DataLength > Data.Length))
                    return null;

                var Name = ReadString(Data, Position + ComponentHeaderSize,
                    (int)(NameOffset - ComponentHeaderSize));
                var Content = Slice(Data, Position + NameOffset, (int)DataLength);

                // 0xFFFFFFFF marks deleted files / free space; keep advancing but do
                // not expose megabytes of 0xFF fill as regular files.
                if (Type != 0xFFFFFFFF)
                    Components.Add(new Component(String.IsNullOrEmpty(Name) ? "component_" + Position.ToString("x") : Name,
                        Type, Position, Content));

                var Next = Align(Position + NameOffset + DataLength, 64);
                if ((Next + 8 > Data.Length) || !Match(Data, Next, Encoding.ASCII.GetBytes("LARCHIVE")))
                    break;

                Position = Next;
            }

            if (Components.Count == 0)
                return null;

            Component Master = null;
            foreach (var Component in Components)
            {
                if (Component.Data.Length >= MasterHeaderSize &&
                    Match(Component.Data, 0, Encoding.ASCII.GetBytes("ORBC")))
                {
                    Master = Component;
                    break;
                }
            }

            if (Master == null)
                return null;

            var MasterBytes = Slice(Master.Data, 0, MasterHeaderSize);
            var Version = ReadBe32(MasterBytes, 4);
            var RomSize = ReadBe32(MasterBytes, 8);
            var BootBlockSize = ReadBe32(MasterBytes, 12);
            var Alignment = ReadBe32(MasterBytes, 16);
            var Architecture = ReadBe32(MasterBytes, 24);

            if ((Version < 1) || (RomSize == 0) || (RomSize > Data.Length) ||
                (Alignment < 2) || (Alignment > 0x10000))
                return null;

            return new CbfsImage(Data, Components.ToArray(), RomSize, BootBlockSize, Alignment, Architecture);
        }

        public Component Find(string Name)
        {
            foreach (var Component in Components)
                if (String.Equals(Component.Name, Name, StringComparison.OrdinalIgnoreCase))
                    return Component;
            return null;
        }

        public string[] Directories(string Path)
        {
            var Prefix = Normalize(Path);
            var Result = new List<string>();
            var Seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var Component in Components)
            {
                if (IsMaster(Component))
                    continue;

                var Rel = RelativeTo(Normalize(Component.Name), Prefix);
                if (Rel == null)
                    continue;

                var Slash = Rel.IndexOf('/');
                if (Slash < 0)
                    continue;

                var Name = Rel.Substring(0, Slash);
                var Full = (Prefix == "/") ? "/" + Name : Prefix + "/" + Name;
                if (Seen.Add(Full))
                    Result.Add(Full);
            }

            return Result.ToArray();
        }

        public Component[] DirectFiles(string Path)
        {
            var Prefix = Normalize(Path);
            var Result = new List<Component>();

            foreach (var Component in Components)
            {
                if (IsMaster(Component))
                    continue;

                var Rel = RelativeTo(Normalize(Component.Name), Prefix);
                if ((Rel != null) && (Rel.IndexOf('/') < 0))
                    Result.Add(Component);
            }

            return Result.ToArray();
        }

        public Component File(string Path)
        {
            var Normalized = Normalize(Path);
            foreach (var Component in Components)
                if (!IsMaster(Component) && (Normalize(Component.Name) == Normalized))
                    return Component;
            return null;
        }

        private bool IsMaster(Component Component) =>
            Component.Data.Length >= 4 && Match(Component.Data, 0, Encoding.ASCII.GetBytes("ORBC"));

        private static string RelativeTo(string Path, string Prefix)
        {
            if (Prefix == "/")
                return Path.TrimStart('/');

            if (!Path.StartsWith(Prefix + "/", StringComparison.Ordinal))
                return null;

            return Path.Substring(Prefix.Length + 1);
        }

        public static string Normalize(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == ".") || (Path == "/"))
                return "/";

            var Parts = Path.Replace('\\', '/').Split('/');
            var Stack = new List<string>();
            foreach (var Part in Parts)
            {
                if ((Part.Length == 0) || (Part == "."))
                    continue;
                if (Part == "..")
                {
                    if (Stack.Count > 0)
                        Stack.RemoveAt(Stack.Count - 1);
                    continue;
                }
                Stack.Add(Part);
            }

            return (Stack.Count == 0) ? "/" : "/" + String.Join("/", Stack);
        }

        private static long Align(long Value, long Alignment) =>
            (Value + Alignment - 1) / Alignment * Alignment;

        private static int FindMagic(byte[] Data, int Start, int End, byte[] Magic)
        {
            var Limit = Math.Min(End, Data.Length);
            for (var I = Start; I + Magic.Length <= Limit; I++)
            {
                if (Match(Data, I, Magic))
                    return I;
            }
            return -1;
        }

        private static bool Match(byte[] Data, long Offset, byte[] Magic)
        {
            if ((Offset < 0) || (Offset + Magic.Length > Data.Length))
                return false;
            for (var I = 0; I < Magic.Length; I++)
                if (Data[Offset + I] != Magic[I])
                    return false;
            return true;
        }

        private static string ReadString(byte[] Data, long Offset, int Length)
        {
            if ((Offset < 0) || (Length <= 0) || (Offset + Length > Data.Length))
                return null;

            var End = (int)Offset;
            var Limit = (int)Offset + Length;
            while ((End < Limit) && (Data[End] != 0))
                End++;

            for (var I = (int)Offset; I < End; I++)
                if ((Data[I] < 0x20) || (Data[I] > 0x7E))
                    return null;

            return Encoding.ASCII.GetString(Data, (int)Offset, End - (int)Offset);
        }

        private static byte[] Slice(byte[] Data, long Offset, int Length)
        {
            if ((Offset < 0) || (Length < 0) || (Offset + Length > Data.Length))
                return null;

            var Result = new byte[Length];
            Buffer.BlockCopy(Data, (int)Offset, Result, 0, Length);
            return Result;
        }

        private static uint ReadBe32(byte[] Data, int Offset) =>
            (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) | (Data[Offset + 2] << 8) | Data[Offset + 3]);
    }
}
