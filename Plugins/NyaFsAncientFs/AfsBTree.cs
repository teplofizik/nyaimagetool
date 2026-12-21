using System;
using System.Collections.Generic;

namespace NyaFsAncientFs
{
    public sealed class AfsBTreeEntry
    {
        public byte[] Key;
        public long Value;

        public AfsBTreeEntry(byte[] Key, long Value)
        {
            this.Key = Key;
            this.Value = Value;
        }
    }

    public sealed class AfsBTreeNode
    {
        public int Offset;
        public bool IsLeaf;
        public long Left = AfsFormat.NullValue;
        public long Right = AfsFormat.NullValue;
        public long Overflow = AfsFormat.NullValue;
        public byte[] FirstKey;
        public readonly List<byte[]> Keys = new List<byte[]>();
        public readonly List<long> Values = new List<long>();
    }

    public sealed class AfsBTreePlan
    {
        public readonly List<AfsBTreeNode> Nodes = new List<AfsBTreeNode>();
        public int Depth;
        public int RootOffset;
        public int Size;
    }

    /// <summary>
    /// Builds and serializes AFS B+tree directory streams (BTree_s header at
    /// offset 0, nodes in 1024-byte blocks, leaf list linked by bn_nLeft/Right,
    /// internal node key[i]/value[i] + bn_nOverflow semantics).
    /// </summary>
    public static class AfsBTree
    {
        public static int CompareKeys(byte[] A, byte[] B)
        {
            if (ReferenceEquals(A, B))
                return 0;
            if (A == null)
                return (B == null) ? 0 : -1;
            if (B == null)
                return 1;
            int Min = Math.Min(A.Length, B.Length);
            for (int I = 0; I < Min; I++)
            {
                int D = A[I] - B[I];
                if (D != 0)
                    return D;
            }
            return A.Length - B.Length;
        }

        private static bool NodeFits(IList<byte[]> Keys)
        {
            long Total = 0;
            foreach (byte[] Key in Keys)
            {
                if ((Key == null) || (Key.Length <= 0) ||
                    (Key.Length >= AfsFormat.BTreeMaxKeySize))
                    return false;
                Total += Key.Length;
            }
            long Size = AfsFormat.BTreeHeaderSize +
                ((Total + 3) & ~3L) + Keys.Count * (2L + 8L);
            return Size <= AfsFormat.BTreeNodeSize;
        }

        /// <summary>Build a tree plan for entries already sorted by ascending raw key.</summary>
        public static AfsBTreePlan BuildPlan(IList<AfsBTreeEntry> SortedEntries)
        {
            if ((SortedEntries == null) || (SortedEntries.Count == 0))
                return null;
            var Plan = new AfsBTreePlan();
            int NextOffset = AfsFormat.BTreeNodeSize; // skip BTree_s header block
            var Leaves = new List<AfsBTreeNode>();

            var CurKeys = new List<byte[]>();
            var CurValues = new List<long>();
            byte[] PrevKey = null;
            foreach (var Entry in SortedEntries)
            {
                if ((Entry == null) || (Entry.Key == null) ||
                    (Entry.Key.Length <= 0) ||
                    (Entry.Key.Length >= AfsFormat.BTreeMaxKeySize))
                    throw new ArgumentException("Invalid AFS B-tree key");
                if (PrevKey != null)
                {
                    int Cmp = CompareKeys(PrevKey, Entry.Key);
                    if (Cmp >= 0)
                        throw new ArgumentException("AFS B-tree keys must be strictly increasing");
                }
                PrevKey = Entry.Key;

                CurKeys.Add(Entry.Key);
                if (!NodeFits(CurKeys))
                {
                    CurKeys.RemoveAt(CurKeys.Count - 1);
                    Leaves.Add(MakeLeaf(CurKeys, CurValues, NextOffset, null));
                    Plan.Nodes.Add(Leaves[Leaves.Count - 1]);
                    NextOffset += AfsFormat.BTreeNodeSize;
                    CurKeys = new List<byte[]>();
                    CurValues = new List<long>();
                    CurKeys.Add(Entry.Key);
                }
                CurValues.Add(Entry.Value);
            }
            if (CurKeys.Count > 0)
            {
                Leaves.Add(MakeLeaf(CurKeys, CurValues, NextOffset, null));
                Plan.Nodes.Add(Leaves[Leaves.Count - 1]);
                NextOffset += AfsFormat.BTreeNodeSize;
            }

            for (int I = 0; I < Leaves.Count; I++)
            {
                Leaves[I].Left = (I > 0) ? Leaves[I - 1].Offset : AfsFormat.NullValue;
                Leaves[I].Right = (I + 1 < Leaves.Count) ? Leaves[I + 1].Offset : AfsFormat.NullValue;
            }

            int Depth = 1;
            var Level = Leaves;
            while (Level.Count > 1)
            {
                var Groups = new List<List<AfsBTreeNode>>();
                var Group = new List<AfsBTreeNode>();
                var GroupKeys = new List<byte[]>();
                foreach (var Child in Level)
                {
                    // Adding a non-first child adds one separator key: the
                    // first key of that (right) child.
                    if (Group.Count > 0)
                    {
                        GroupKeys.Add(Child.FirstKey);
                        if (!NodeFits(GroupKeys))
                        {
                            GroupKeys.RemoveAt(GroupKeys.Count - 1);
                            Groups.Add(Group);
                            Group = new List<AfsBTreeNode>();
                            GroupKeys = new List<byte[]>();
                        }
                    }
                    Group.Add(Child);
                }
                if (Group.Count > 0)
                    Groups.Add(Group);

                // A parent with a single child is not useful; if the last group
                // ended up alone, move one child from the previous group.
                if ((Groups.Count > 1) && (Groups[Groups.Count - 1].Count == 1))
                {
                    var Prev = Groups[Groups.Count - 2];
                    var Last = Groups[Groups.Count - 1];
                    if (Prev.Count <= 2)
                        throw new InvalidOperationException("AFS B-tree group balance failure");
                    var Moved = Prev[Prev.Count - 1];
                    Prev.RemoveAt(Prev.Count - 1);
                    Last.Insert(0, Moved);
                }

                var NextLevel = new List<AfsBTreeNode>();
                foreach (var Children in Groups)
                {
                    if (Children.Count < 2)
                        throw new InvalidOperationException("AFS B-tree internal node needs two children");
                    var Parent = new AfsBTreeNode
                    {
                        IsLeaf = false,
                        Offset = NextOffset,
                        FirstKey = Children[0].FirstKey,
                        Left = AfsFormat.NullValue,
                        Right = AfsFormat.NullValue
                    };
                    NextOffset += AfsFormat.BTreeNodeSize;
                    for (int I = 1; I < Children.Count; I++)
                        Parent.Keys.Add(Children[I].FirstKey);
                    for (int I = 0; I < Children.Count - 1; I++)
                        Parent.Values.Add(Children[I].Offset);
                    Parent.Overflow = Children[Children.Count - 1].Offset;
                    Plan.Nodes.Add(Parent);
                    NextLevel.Add(Parent);
                }
                Level = NextLevel;
                Depth++;
                if (Depth > 100)
                    throw new InvalidOperationException("AFS B-tree is too deep");
            }

            Plan.Depth = Depth;
            Plan.RootOffset = Level[0].Offset;
            Plan.Size = NextOffset;
            return Plan;
        }

        private static AfsBTreeNode MakeLeaf(List<byte[]> Keys, List<long> Values,
            int Offset, byte[] Unused)
        {
            var Node = new AfsBTreeNode
            {
                IsLeaf = true,
                Offset = Offset,
                FirstKey = Keys[0],
                Left = AfsFormat.NullValue,
                Right = AfsFormat.NullValue,
                Overflow = AfsFormat.NullValue
            };
            Node.Keys.AddRange(Keys);
            Node.Values.AddRange(Values);
            return Node;
        }

        public static byte[] Serialize(AfsBTreePlan Plan)
        {
            var Data = new byte[Plan.Size];
            AfsFormat.WriteU32(Data, 0, AfsFormat.BTreeMagic);
            AfsFormat.WriteI64(Data, 4, Plan.RootOffset);
            AfsFormat.WriteI32(Data, 12, Plan.Depth);
            AfsFormat.WriteI64(Data, 16, Plan.Size);
            AfsFormat.WriteI64(Data, 24, AfsFormat.NullValue);

            foreach (var Node in Plan.Nodes)
            {
                int O = Node.Offset;
                if ((O < AfsFormat.BTreeNodeSize) || (O + AfsFormat.BTreeNodeSize > Data.Length))
                    throw new InvalidOperationException("AFS B-tree node outside stream");
                AfsFormat.WriteI64(Data, O, Node.Left);
                AfsFormat.WriteI64(Data, O + 8, Node.Right);
                AfsFormat.WriteI64(Data, O + 16, Node.Overflow);
                AfsFormat.WriteI32(Data, O + 24, Node.Keys.Count);
                int Total = 0;
                foreach (byte[] Key in Node.Keys)
                    Total += Key.Length;
                AfsFormat.WriteI32(Data, O + 28, Total);

                int KeyPos = O + AfsFormat.BTreeHeaderSize;
                int Cum = 0;
                foreach (byte[] Key in Node.Keys)
                {
                    Array.Copy(Key, 0, Data, KeyPos, Key.Length);
                    KeyPos += Key.Length;
                    Cum += Key.Length;
                }
                int IndexOff = O + ((AfsFormat.BTreeHeaderSize + Total + 3) & ~3);
                Cum = 0;
                for (int I = 0; I < Node.Keys.Count; I++)
                {
                    Cum += Node.Keys[I].Length;
                    AfsFormat.WriteU16(Data, IndexOff + I * 2, Cum);
                }
                int ValueOff = IndexOff + Node.Keys.Count * 2;
                for (int I = 0; I < Node.Values.Count; I++)
                    AfsFormat.WriteI64(Data, ValueOff + I * 8, Node.Values[I]);
                if ((ValueOff + Node.Values.Count * 8) > O + AfsFormat.BTreeNodeSize)
                    throw new InvalidOperationException("AFS B-tree node overflow");
            }
            return Data;
        }
    }
}
