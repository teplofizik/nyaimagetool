using System;
using System.Collections.Generic;
using System.Text;
using NyaFs;
using NyaFs.Filesystem.Universal;

namespace NyaFsMcuFs
{
    /// <summary>
    /// JEEFS (JetHome EEPROM filesystem) builder.
    ///
    /// Writes a board header followed by the flat linked list of files. When the
    /// source image header is supplied (the plugin stashes it from a load), the
    /// board identity, MAC and signature bytes are preserved and only the header
    /// CRC is refreshed — but note that refreshing fs_version/CRC does not
    /// re-sign the header.
    /// </summary>
    public sealed class JeefsBuilder : IFilesystemBuilder
    {
        public const int DefaultSize = 8192;

        private sealed class Node
        {
            public string Name;
            public byte[] Content;
        }

        private readonly List<Node> Files = new List<Node>();
        private readonly int TargetSize;
        private readonly byte[] HeaderTemplate;

        private string Error;

        public JeefsBuilder(int Size = 0, byte[] HeaderTemplate = null)
        {
            this.TargetSize = (Size > 0) ? Size : 0;
            this.HeaderTemplate = HeaderTemplate;
        }

        public void Directory(string Path, uint User, uint Group, uint Mode) { }

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode)
        {
            var Name = NormalizeName(Path);
            if (Name.Length == 0)
                return;

            if (!IsValidName(Name))
            {
                Fail($"name '{Name}' is not valid for jeefs (printable ASCII, max {JeefsImage.MaxNameLength} bytes)");
                return;
            }

            var Data = Content ?? Array.Empty<byte>();
            if (Data.Length == 0)
            {
                Fail($"file '{Name}' is empty; jeefs does not allow zero-size files");
                return;
            }

            if (Data.Length > JeefsImage.MaxFileSize)
            {
                Fail($"file '{Name}' is {Data.Length} bytes; jeefs supports at most {JeefsImage.MaxFileSize}");
                return;
            }

            Files.Add(new Node { Name = Name, Content = Data });
        }

        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode) =>
            Fail("jeefs does not support symlinks");

        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("jeefs does not support block devices");

        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("jeefs does not support character devices");

        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            Fail("jeefs does not support fifos");

        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            Fail("jeefs does not support sockets");

        private void Fail(string Message) => Error = Error ?? Message;

        /// <summary>Full path without leading slash, used as the flat file name.</summary>
        public static string NormalizeName(string Path)
        {
            if (string.IsNullOrEmpty(Path)) return "";
            Path = Path.Replace('\\', '/');
            while (Path.StartsWith("./")) Path = Path.Substring(2);
            while (Path.Contains("//")) Path = Path.Replace("//", "/");
            if (Path.StartsWith("/")) Path = Path.Substring(1);
            return Path.TrimEnd('/');
        }

        public static bool IsValidName(string Name)
        {
            if (string.IsNullOrEmpty(Name) || (Name.Length > JeefsImage.MaxNameLength))
                return false;

            foreach (var C in Name)
                if ((C < 0x20) || (C > 0x7E))
                    return false;

            return true;
        }

        private int GetHeaderSize()
        {
            if ((HeaderTemplate != null) && (HeaderTemplate.Length >= JeefsImage.HeaderCompactSize) &&
                JeefsImage.HasMagic(HeaderTemplate))
            {
                int Version = HeaderTemplate[8];
                if ((Version >= 1) && (Version <= 4))
                {
                    int Size = JeefsImage.HeaderSizeForVersion(Version);
                    if (HeaderTemplate.Length >= Size)
                        return Size;
                }
            }

            return JeefsImage.HeaderCompactSize;
        }

        private byte[] BuildHeader(int HeaderSize)
        {
            byte[] Header;

            if ((HeaderTemplate != null) && (HeaderTemplate.Length >= HeaderSize) &&
                JeefsImage.HasMagic(HeaderTemplate) && (GetHeaderSize() == HeaderSize))
            {
                Header = new byte[HeaderSize];
                Array.Copy(HeaderTemplate, Header, HeaderSize);
            }
            else
            {
                // Empty current-version header: zero identity + filesystem version 1.
                Header = new byte[HeaderSize];
                for (int i = 0; i < JeefsImage.Magic.Length; i++)
                    Header[i] = (byte)JeefsImage.Magic[i];
                Header[JeefsImage.Magic.Length] = JeefsImage.MagicTerminator;
                Header[8] = 4;                        // header version
                Header[9] = 0;                        // signature: none
            }

            Header[JeefsImage.FsVersionOffset] = JeefsImage.FsVersionCurrent;
            JeefsImage.WriteLe32(Header, HeaderSize - 4, JeefsImage.Crc32(Header, 0, HeaderSize - 4));
            return Header;
        }

        public byte[] GetFilesystemImage()
        {
            if (Error != null)
            {
                Log.Error(0, "Cannot build jeefs image: " + Error);
                return null;
            }

            try
            {
                int HeaderSize = GetHeaderSize();

                if ((TargetSize > 0) && (TargetSize > JeefsImage.MaxImageSize))
                {
                    Log.Error(0, $"jeefs target size ({TargetSize} bytes) exceeds the format limit ({JeefsImage.MaxImageSize} bytes)");
                    return null;
                }

                long Used = HeaderSize;
                foreach (var F in Files)
                    Used += JeefsImage.FileHeaderSize + F.Content.Length;

                if (Used > JeefsImage.MaxImageSize)
                {
                    Log.Error(0, $"jeefs content ({Used} bytes) exceeds the format limit ({JeefsImage.MaxImageSize} bytes)");
                    return null;
                }

                int Total = (TargetSize > 0) ? TargetSize : Math.Max((int)Used, DefaultSize);
                if (Total < Used)
                {
                    Log.Error(0, $"jeefs content ({Used} bytes) does not fit into the target size ({Total} bytes)");
                    return null;
                }

                // Erased EEPROM space reads 0xFF; written structures overwrite it.
                var Image = new byte[Total];
                Array.Fill(Image, (byte)0xFF);

                var Header = BuildHeader(HeaderSize);
                Array.Copy(Header, Image, HeaderSize);

                int Pos = HeaderSize;
                for (int i = 0; i < Files.Count; i++)
                {
                    var F = Files[i];
                    int DataOffset = Pos + JeefsImage.FileHeaderSize;
                    int Next = (i + 1 < Files.Count) ? (DataOffset + F.Content.Length) : 0;

                    var NameBytes = Encoding.ASCII.GetBytes(F.Name);
                    // Inside structures the padding is 0x00 (the 0xFF fill is unmanaged space).
                    Array.Clear(Image, Pos, JeefsImage.FileNameSize);
                    Array.Copy(NameBytes, 0, Image, Pos, NameBytes.Length);

                    JeefsImage.WriteLe16(Image, Pos + 16, (ushort)F.Content.Length);
                    JeefsImage.WriteLe32(Image, Pos + 18, JeefsImage.Crc32(F.Content, 0, F.Content.Length));
                    JeefsImage.WriteLe16(Image, Pos + 22, (ushort)Next);
                    JeefsImage.WriteLe32(Image, Pos + 24, JeefsImage.Crc32(Image, Pos, 24));

                    Array.Copy(F.Content, 0, Image, DataOffset, F.Content.Length);
                    Pos = DataOffset + F.Content.Length;
                }

                return Image;
            }
            catch (Exception E)
            {
                Log.Error(0, "Cannot build jeefs image: " + E.Message);
                return null;
            }
        }
    }
}
