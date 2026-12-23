using System;

namespace NyaFsMcuFs
{
    /// <summary>
    /// LZF block compression/decompression used by NuttX CROMFS.
    /// Compressed stream layout: literals use control bytes 0..31 (len-1),
    /// back references use 3-bit length / 13-bit offset words; a length of 7
    /// adds one extra byte. The compressor follows the NuttX liblzf/gencromfs
    /// algorithm (hash log 13, 512-byte blocks).
    /// </summary>
    public static class CromfsLzf
    {
        private const int Hlog = 13;
        private const int Hsize = 1 << Hlog;
        private const int MaxLit = 1 << 5;
        private const int MaxOff = 1 << Hlog;
        private const int MaxRef = (1 << 8) + (1 << 3);

        /// <summary>
        /// Decompress LZF bytes. Returns the number of output bytes written,
        /// or -1 if the stream is malformed or would exceed outLen.
        /// </summary>
        public static int Decompress(byte[] Input, int InOffset, int InLength,
            byte[] Output, int OutLength)
        {
            if ((Input == null) || (Output == null) || (InOffset < 0) ||
                (InLength < 0) || (InOffset + InLength > Input.Length) ||
                (OutLength < 0) || (OutLength > Output.Length))
                return -1;
            int Ip = InOffset;
            int InEnd = InOffset + InLength;
            int Op = 0;
            int OutEnd = OutLength;
            while (Ip < InEnd)
            {
                int Ctrl = Input[Ip++];
                if (Ctrl < 32)
                {
                    int Len = Ctrl + 1;
                    if ((Op + Len > OutEnd) || (Ip + Len > InEnd))
                        return -1;
                    Buffer.BlockCopy(Input, Ip, Output, Op, Len);
                    Ip += Len;
                    Op += Len;
                }
                else
                {
                    int Len = Ctrl >> 5;
                    int Ref = Op - ((Ctrl & 0x1F) << 8) - 1;
                    if (Len == 7)
                    {
                        if (Ip >= InEnd)
                            return -1;
                        Len += Input[Ip++];
                    }
                    if (Ip >= InEnd)
                        return -1;
                    Ref -= Input[Ip++];
                    if ((Ref < 0) || (Op + Len + 2 > OutEnd))
                        return -1;
                    Len += 2;
                    for (int I = 0; I < Len; I++)
                        Output[Op++] = Output[Ref++];
                }
            }
            return Op;
        }

        private static uint Next(uint V, byte B) => (V << 8) | B;

        private static int HashIndex(uint Hval)
        {
            unchecked
            {
                return (int)(((((Hval ^ (Hval << 5)) >> (24 - Hlog)) - Hval * 5) & (Hsize - 1)));
            }
        }

        /// <summary>
        /// Compress one 512-byte CROMFS block. Returns null when the compressed
        /// stream would not fit the reference 512-byte compressed buffer (the
        /// caller then stores a type-0 uncompressed block). Output excludes the
        /// 7-byte ZV type-1 header.
        /// </summary>
        public static byte[] Compress(byte[] Input, int Offset, int Length)
        {
            if ((Input == null) || (Offset < 0) || (Length < 0) ||
                (Offset + Length > Input.Length) || (Length == 0))
                return null;
            const int OutLimit = 512;
            byte[] Out = new byte[OutLimit + 32];
            int[] Htab = new int[Hsize];
            for (int I = 0; I < Hsize; I++)
                Htab[I] = -1;

            int Ip = 0;
            int InEnd = Length;
            int Op = 1;
            int OutEnd = OutLimit;
            int Lit = 0;
            uint Hval = 0;
            if (Length >= 2)
                Hval = (uint)((Input[Offset] << 8) | Input[Offset + 1]);

            while (Ip < InEnd - 2)
            {
                Hval = Next(Hval, Input[Offset + Ip + 2]);
                int Hslot = HashIndex(Hval);
                int Ref = Htab[Hslot];
                Htab[Hslot] = Ip;

                if ((Ref >= 0) && (Ref < Ip) && ((Ip - Ref - 1) < MaxOff) && (Ref > 0) &&
                    (Input[Offset + Ref + 2] == Input[Offset + Ip + 2]) &&
                    (((Input[Offset + Ref + 1] << 8) | Input[Offset + Ref]) ==
                     ((Input[Offset + Ip + 1] << 8) | Input[Offset + Ip])))
                {
                    int Off = Ip - Ref - 1;
                    int Len = 2;
                    int MaxLen = InEnd - Ip - Len;
                    if (MaxLen > MaxRef)
                        MaxLen = MaxRef;
                    if ((Op + 3 + 1) >= OutEnd)
                    {
                        if ((Op - (Lit == 0 ? 1 : 0) + 3 + 1) >= OutEnd)
                            return null;
                    }
                    Out[Op - Lit - 1] = (byte)(Lit - 1);
                    if (Lit == 0)
                        Op--;

                    for (;;)
                    {
                        if (MaxLen > 16)
                        {
                            Len++;
                            if (Input[Offset + Ref + Len] != Input[Offset + Ip + Len]) break;
                            Len++;
                            if (Input[Offset + Ref + Len] != Input[Offset + Ip + Len]) break;
                            Len++;
                            if (Input[Offset + Ref + Len] != Input[Offset + Ip + Len]) break;
                            Len++;
                            if (Input[Offset + Ref + Len] != Input[Offset + Ip + Len]) break;
                            Len++;
                            if (Input[Offset + Ref + Len] != Input[Offset + Ip + Len]) break;
                            Len++;
                            if (Input[Offset + Ref + Len] != Input[Offset + Ip + Len]) break;
                            Len++;
                            if (Input[Offset + Ref + Len] != Input[Offset + Ip + Len]) break;
                            Len++;
                            if (Input[Offset + Ref + Len] != Input[Offset + Ip + Len]) break;
                            Len++;
                            if (Input[Offset + Ref + Len] != Input[Offset + Ip + Len]) break;
                            Len++;
                            if (Input[Offset + Ref + Len] != Input[Offset + Ip + Len]) break;
                            Len++;
                            if (Input[Offset + Ref + Len] != Input[Offset + Ip + Len]) break;
                            Len++;
                            if (Input[Offset + Ref + Len] != Input[Offset + Ip + Len]) break;
                            Len++;
                            if (Input[Offset + Ref + Len] != Input[Offset + Ip + Len]) break;
                            Len++;
                            if (Input[Offset + Ref + Len] != Input[Offset + Ip + Len]) break;
                            Len++;
                            if (Input[Offset + Ref + Len] != Input[Offset + Ip + Len]) break;
                            Len++;
                            if (Input[Offset + Ref + Len] != Input[Offset + Ip + Len]) break;
                        }
                        do
                        {
                            Len++;
                        }
                        while ((Len < MaxLen) &&
                               (Input[Offset + Ref + Len] == Input[Offset + Ip + Len]));
                        break;
                    }

                    Len -= 2;
                    Ip++;
                    if (Len < 7)
                    {
                        if (Op >= Out.Length) return null;
                        Out[Op++] = (byte)((Off >> 8) + (Len << 5));
                    }
                    else
                    {
                        if (Op + 2 > Out.Length) return null;
                        Out[Op++] = (byte)((Off >> 8) + (7 << 5));
                        Out[Op++] = (byte)(Len - 7);
                    }
                    if (Op >= Out.Length) return null;
                    Out[Op++] = (byte)Off;
                    Lit = 0;
                    Op++;

                    Ip += Len + 1;
                    if (Ip >= InEnd - 2)
                        break;
                    Ip -= Len + 1;
                    do
                    {
                        Hval = Next(Hval, Input[Offset + Ip + 2]);
                        Htab[HashIndex(Hval)] = Ip;
                        Ip++;
                    }
                    while (Len-- != 0);
                }
                else
                {
                    if (Op >= OutEnd)
                        return null;
                    Lit++;
                    Out[Op++] = Input[Offset + Ip++];
                    if (Lit == MaxLit)
                    {
                        Out[Op - Lit - 1] = (byte)(Lit - 1);
                        Lit = 0;
                        Op++;
                    }
                }
            }

            if (Op + 3 > OutEnd)
                return null;
            while (Ip < InEnd)
            {
                Lit++;
                Out[Op++] = Input[Offset + Ip++];
                if (Lit == MaxLit)
                {
                    Out[Op - Lit - 1] = (byte)(Lit - 1);
                    Lit = 0;
                    Op++;
                }
            }
            Out[Op - Lit - 1] = (byte)(Lit - 1);
            if (Lit == 0)
                Op--;
            if ((Op <= 0) || (Op > OutEnd))
                return null;
            byte[] Result = new byte[Op];
            Buffer.BlockCopy(Out, 0, Result, 0, Op);
            return Result;
        }
    }
}
