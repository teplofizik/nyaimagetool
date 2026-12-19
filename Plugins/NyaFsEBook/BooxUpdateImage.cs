using NyaFs.Filesystem.Universal;
using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace NyaFsEBook
{
    /// <summary>
    /// Onyx Boox `update.upx` firmware package. The file is a ZIP archive
    /// encrypted with AES-128-CFB (128-bit segments) using a per-model key/IV;
    /// the public key database lives in BooxKeys.cs. Reference:
    /// Hagb/decryptBooxUpdateUpx (WTFPL) and PeronGH/boox-decrypt.
    /// </summary>
    public sealed class BooxUpdateImage
    {
        public sealed class Entry
        {
            public string Name;
            public long Size;
            public long CompressedSize;
            internal ZipArchiveEntry ZipEntry;
        }

        public bool Correct { get; private set; }
        public string DeviceName { get; private set; }
        public string Model { get; private set; }
        public long ImageSize { get; private set; }
        public Entry[] Entries { get; private set; }

        internal ZipArchive Zip;
        internal object ZipLock = new object();
        internal BooxKeys.Key KeyRow;

        private BooxUpdateImage()
        {
            Correct = true;
            DeviceName = "";
            Model = "";
            Entries = Array.Empty<Entry>();
        }

        public static bool TryIdentify(byte[] FirstBlock, out string DeviceName, out string Model)
        {
            DeviceName = null;
            Model = null;
            if (!TryIdentifyRow(FirstBlock, out var Row))
                return false;
            DeviceName = Row.Name;
            Model = Row.Model;
            return true;
        }

        private static bool TryIdentifyRow(byte[] FirstBlock, out BooxKeys.Key Row)
        {
            Row = null;
            if (FirstBlock == null || FirstBlock.Length < 16)
                return false;

            byte[] C0 = new byte[16];
            Buffer.BlockCopy(FirstBlock, 0, C0, 0, 16);
            foreach (var Candidate in BooxKeys.All)
            {
                byte[] Key = Hex(Candidate.KeyHex);
                byte[] IV = Hex(Candidate.IvHex);
                if (Key == null || IV == null)
                    continue;

                using (var Algorithm = Aes.Create())
                {
                    Algorithm.KeySize = 128;
                    Algorithm.Mode = CipherMode.ECB;
                    Algorithm.Padding = PaddingMode.None;
                    Algorithm.Key = Key;
                    using (var Encryptor = Algorithm.CreateEncryptor())
                    {
                        byte[] Keystream = Encryptor.TransformFinalBlock(IV, 0, 16);
                        byte P0 = (byte)(C0[0] ^ Keystream[0]);
                        byte P1 = (byte)(C0[1] ^ Keystream[1]);
                        byte P2 = (byte)(C0[2] ^ Keystream[2]);
                        byte P3 = (byte)(C0[3] ^ Keystream[3]);
                        byte Version = (byte)(C0[4] ^ Keystream[4]);
                        if (P0 == (byte)'P' && P1 == (byte)'K' && P2 == 0x03 && P3 == 0x04 &&
                            Version >= 10 && Version <= 63)
                        {
                            Row = Candidate;
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        public static BooxUpdateImage TryParse(byte[] Data) =>
            (Data == null) ? null : TryParse(new ImageData(Data));

        public static BooxUpdateImage TryParse(ImageData Image)
        {
            if (Image == null || Image.Length < 22)
                return null;

            try
            {
                byte[] Head = Image.ReadArray(0, 16);
                if (!TryIdentifyRow(Head, out var Row))
                    return null;

                byte[] Key = Hex(Row.KeyHex);
                byte[] IV = Hex(Row.IvHex);
                if (Key == null || IV == null)
                    return null;

                var Store = new BooxCfbDecryptStore(Image, Key, IV);
                var Stream = new BooxDecryptStream(Store);
                ZipArchive Zip = null;
                try
                {
                    Zip = new ZipArchive(Stream, ZipArchiveMode.Read, true);
                    var List = new List<Entry>();
                    foreach (var Item in Zip.Entries)
                    {
                        var Full = Item.FullName;
                        if (String.IsNullOrEmpty(Full) || Full.EndsWith("/", StringComparison.Ordinal))
                            continue;
                        var Name = NormalizeName(Full);
                        if (Name.Length == 0)
                            continue;
                        List.Add(new Entry
                        {
                            Name = Name,
                            Size = Item.Length,
                            CompressedSize = Item.CompressedLength,
                            ZipEntry = Item
                        });
                    }

                    if (List.Count == 0)
                    {
                        Zip.Dispose();
                        Stream.Dispose();
                        Store.Dispose();
                        return null;
                    }

                    var Result = new BooxUpdateImage
                    {
                        DeviceName = Row.Name,
                        Model = Row.Model,
                        ImageSize = Image.Length,
                        Entries = List.ToArray(),
                        Zip = Zip,
                        KeyRow = Row
                    };
                    return Result;
                }
                catch
                {
                    Zip?.Dispose();
                    Stream.Dispose();
                    Store.Dispose();
                    return null;
                }
            }
            catch
            {
                return null;
            }
        }

        public ImageData OpenEntry(Entry Entry) =>
            (Entry == null) ? null : new ImageData(new BooxZipEntryStore(this, Entry), SourceName: Entry.Name);

        private static string NormalizeName(string Name)
        {
            var Result = Name.Replace('\\', '/').TrimStart('/');
            return Result;
        }

        private static byte[] Hex(string Value)
        {
            if (String.IsNullOrEmpty(Value) || (Value.Length & 1) != 0)
                return null;
            try
            {
                var Result = new byte[Value.Length / 2];
                for (var I = 0; I < Result.Length; I++)
                    Result[I] = Convert.ToByte(Value.Substring(I * 2, 2), 16);
                return Result;
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Random-access AES-128-CFB128 decryption view over an encrypted update.upx
    /// image. CFB-128 can be addressed at 16-byte block boundaries because
    /// P_i = C_i XOR AES-ECB-Encrypt(C_{i-1}) (with IV as C_-1).
    /// </summary>
    public sealed class BooxCfbDecryptStore : IRandomAccessStore
    {
        private readonly ImageData Source;
        private readonly byte[] IV;
        private readonly long LengthValue;
        private readonly object Sync = new object();
        private readonly Aes Algorithm;
        private readonly ICryptoTransform Encryptor;

        public BooxCfbDecryptStore(ImageData Source, byte[] Key, byte[] IV)
        {
            this.Source = Source ?? throw new ArgumentNullException(nameof(Source));
            this.IV = IV ?? throw new ArgumentNullException(nameof(IV));
            if (Key == null || Key.Length != 16)
                throw new ArgumentException("Onyx Boox key must be 16 bytes", nameof(Key));
            if (IV.Length != 16)
                throw new ArgumentException("Onyx Boox IV must be 16 bytes", nameof(IV));
            LengthValue = Source.Length;

            Algorithm = Aes.Create();
            Algorithm.KeySize = 128;
            Algorithm.Mode = CipherMode.ECB;
            Algorithm.Padding = PaddingMode.None;
            Algorithm.Key = Key;
            Encryptor = Algorithm.CreateEncryptor();
        }

        public long Length => LengthValue;

        public void Read(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            if (Offset < 0 || BufferOffset < 0 || Count < 0 ||
                Offset + Count > LengthValue || BufferOffset + Count > Buffer.Length)
                throw new ArgumentOutOfRangeException(nameof(Offset));
            if (Count == 0)
                return;

            lock (Sync)
            {
                long FirstBlock = Offset / 16;
                long LastBlock = (Offset + Count - 1) / 16;
                int Blocks = (int)(LastBlock - FirstBlock + 1);
                long Start = FirstBlock * 16;
                int CipherBytes = (int)(Math.Min(LengthValue, (LastBlock + 1) * 16) - Start);

                byte[] Cipher = new byte[Blocks * 16];
                if (CipherBytes > 0)
                {
                    byte[] Raw = Source.ReadArray(Start, CipherBytes);
                    System.Buffer.BlockCopy(Raw, 0, Cipher, 0, CipherBytes);
                }

                byte[] Prev = (FirstBlock == 0) ? IV : Source.ReadArray((FirstBlock - 1) * 16, 16);
                byte[] Input = new byte[Blocks * 16];
                System.Buffer.BlockCopy(Prev, 0, Input, 0, 16);
                for (var B = 1; B < Blocks; B++)
                    System.Buffer.BlockCopy(Cipher, (B - 1) * 16, Input, B * 16, 16);

                byte[] Keystream = new byte[Blocks * 16];
                Encryptor.TransformBlock(Input, 0, Input.Length, Keystream, 0);

                long InBlock = Offset - Start;
                for (var I = 0; I < Count; I++)
                {
                    long P = InBlock + I;
                    int BlockIndex = (int)(P / 16);
                    int Pos = (int)(P % 16);
                    Buffer[BufferOffset + I] = (byte)(Cipher[BlockIndex * 16 + Pos] ^ Keystream[BlockIndex * 16 + Pos]);
                }
            }
        }

        public void Write(long Offset, byte[] Buffer, int BufferOffset, int Count) =>
            throw new NotSupportedException("Read-only store");

        public void Dispose()
        {
            Encryptor.Dispose();
            Algorithm.Dispose();
        }
    }

    /// <summary>Seekable read-only Stream over an IRandomAccessStore.</summary>
    public sealed class BooxDecryptStream : Stream
    {
        private readonly IRandomAccessStore Store;
        private long PositionValue;

        public BooxDecryptStream(IRandomAccessStore Store)
        {
            this.Store = Store ?? throw new ArgumentNullException(nameof(Store));
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => Store.Length;

        public override long Position
        {
            get => PositionValue;
            set => Seek(value, SeekOrigin.Begin);
        }

        public override void Flush() { }

        public override int Read(byte[] Buffer, int Offset, int Count)
        {
            if (Buffer == null)
                throw new ArgumentNullException(nameof(Buffer));
            if (Offset < 0 || Count < 0 || Offset + Count > Buffer.Length)
                throw new ArgumentOutOfRangeException(nameof(Offset));
            if (PositionValue >= Store.Length || Count == 0)
                return 0;
            int Available = (int)Math.Min(Count, Store.Length - PositionValue);
            if (Available <= 0)
                return 0;
            Store.Read(PositionValue, Buffer, Offset, Available);
            PositionValue += Available;
            return Available;
        }

        public override long Seek(long Offset, SeekOrigin Origin)
        {
            long NewPos;
            switch (Origin)
            {
                case SeekOrigin.Begin: NewPos = Offset; break;
                case SeekOrigin.Current: NewPos = PositionValue + Offset; break;
                case SeekOrigin.End: NewPos = Store.Length + Offset; break;
                default: throw new ArgumentOutOfRangeException(nameof(Origin));
            }
            if (NewPos < 0)
                throw new IOException("Cannot seek before the beginning of the stream");
            PositionValue = NewPos;
            return PositionValue;
        }

        public override void SetLength(long Value) => throw new NotSupportedException();
        public override void Write(byte[] Buffer, int Offset, int Count) => throw new NotSupportedException();
    }

    /// <summary>
    /// Lazy IRandomAccessStore for one entry of an Onyx Boox ZIP: opens the
    /// deflate stream on demand and keeps it positioned for sequential reads.
    /// </summary>
    public sealed class BooxZipEntryStore : IRandomAccessStore
    {
        private readonly BooxUpdateImage Owner;
        private readonly BooxUpdateImage.Entry Entry;
        private Stream OpenStream;
        private long OpenPos = -1;
        private bool Disposed;

        public BooxZipEntryStore(BooxUpdateImage Owner, BooxUpdateImage.Entry Entry)
        {
            this.Owner = Owner ?? throw new ArgumentNullException(nameof(Owner));
            this.Entry = Entry ?? throw new ArgumentNullException(nameof(Entry));
        }

        public long Length => Entry.Size;

        public void Read(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            if (Offset < 0 || BufferOffset < 0 || Count < 0 ||
                Offset + Count > Entry.Size || BufferOffset + Count > Buffer.Length)
                throw new ArgumentOutOfRangeException(nameof(Offset));
            if (Count == 0)
                return;

            lock (Owner.ZipLock)
            {
                if (Disposed)
                    throw new ObjectDisposedException(nameof(BooxZipEntryStore));

                if (OpenStream == null || OpenPos != Offset)
                {
                    OpenStream?.Dispose();
                    OpenStream = Entry.ZipEntry.Open();
                    OpenPos = 0;
                    long Skip = Offset;
                    var Junk = new byte[Math.Min(65536, Math.Max(1, Skip))];
                    while (Skip > 0)
                    {
                        int N = OpenStream.Read(Junk, 0, (int)Math.Min(Junk.Length, Skip));
                        if (N <= 0)
                            break;
                        Skip -= N;
                    }
                    OpenPos = Offset;
                }

                int Total = 0;
                while (Total < Count)
                {
                    int N = OpenStream.Read(Buffer, BufferOffset + Total, Count - Total);
                    if (N <= 0)
                        break;
                    Total += N;
                }
                if (Total < Count)
                    Array.Clear(Buffer, BufferOffset + Total, Count - Total);
                OpenPos += Total;
            }
        }

        public void Write(long Offset, byte[] Buffer, int BufferOffset, int Count) =>
            throw new NotSupportedException("Read-only store");

        public void Dispose()
        {
            lock (Owner.ZipLock)
            {
                if (Disposed)
                    return;
                Disposed = true;
                OpenStream?.Dispose();
                OpenStream = null;
            }
        }
    }
}
