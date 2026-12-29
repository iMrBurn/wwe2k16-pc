// The catalogue of WWE 2K15, 2K16 and 2K17 (plist360.arc, plist360_4x3.arc) kept right when a mod replaces a .pac.
// One file, no dependency, the same in every launcher: change it in wwe2k-mod-maker (csharp/PacCatalog.cs) and copy it.
//
// The games don't read a .pac's own table: they take each entry's place and size from the catalogue. A .pac saved by a
// tool has other places and sizes, so its rows must be written again.
//
// .pac files, whole or XMemCompress'd (0x0FF512ED: the catalogue speaks of the unpacked file):
//   EPAC / EPK8   table at 0x800 (little-endian), data at 0x4000. Groups {type[4], u16 words, u16 flags, u32}, entries of
//                 12 bytes {name[4], sector, size}, 16 {name[8], ...} or 20 {name[4], sector, size, size, u32} where
//                 longer names are cut. Sectors of 0x800 from the data's start, sizes in 0x100. +4: the table's length,
//                 which tells the three kinds apart.
//   HSPC (2K17)   {u64 hash, u32, u32 place in the second table, i32} then {sector from the file's start, size, flags}.
// Catalogue (big-endian): plist360.def has one .pac per line, its line number is the pac's number. plist360.arc is
//   'HCRA' (2K16, 2K17): {offset, size} of four tables at 12: rows {u64 hash, u32 place in 2, u32 place in 3, i32}, pacs
//                 {u32 stamp, u32 name, u32}, places {u32 sector from the file's start, u32 size, u32 flags}, names.
//   older (2K15)  per pac {u16 0xFFFF, u16 number}, its groups {type[4], u32 words << 20 | 0x1000 for 16-byte entries, u32}
//                 and entries {name[4 or 8], u32 sector from the data's start, u32 size}; 0xFFFFFFFF at the end.
// hash: MurmurHash64A of "/GROUP/NAME", spaces at the end dropped, seed 0x12345678.
//
// Copyright (c) 2026 iMrBurn. GPL-3.0. The archive formats after KaikoClanworth1's svrfmt (MIT, SvR 2011 PC port), the
// 'HCRA' tables after the WWE 2K16 PC launcher, MurmurHash64A by Austin Appleby (public domain).
#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Wwe2kMods;

public sealed record PacEntry(string Group, string Name, ulong Hash, uint Sector, uint Size);

/// <summary>What a .pac's own table says. Sectors are from the start of the unpacked file.</summary>
public sealed class PacTable
{
    public List<PacEntry> Entries { get; } = new();
    public bool Hashed { get; private set; }      // HSPC
    public bool CutNames { get; private set; }    // 20-byte entries: longer names are cut to 4 letters
    public uint Stamp { get; private set; }       // HSPC: also in the catalogue
    public long Length { get; private set; }      // of the unpacked file

    const int Data = 0x4000;

    public static PacTable Read(string path)
    {
        using var f = File.OpenRead(path);
        return Read(f);
    }

    /// <summary>Throws InvalidDataException when the file isn't an archive these games can use.</summary>
    public static PacTable Read(Stream f)
    {
        try
        {
            var head = Prefix(f, Data, out long length);
            if (head.Length < 0x1000) throw new InvalidDataException("too short");
            var t = new PacTable { Length = length };
            string magic = Encoding.Latin1.GetString(head, 0, 4);
            if (magic is "EPAC" or "EPK8") t.ReadEpac(head, magic == "EPK8");
            else if (magic == "HSPC") t.ReadHspc(f, head);
            else throw new InvalidDataException("not an EPAC, EPK8 or HSPC archive");
            foreach (var e in t.Entries)
                if (e.Size != 0 && e.Sector * 0x800L + e.Size * 0x100L > length + 0x800)
                    throw new InvalidDataException("an entry is past the end of the file");
            return t;
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or OverflowException)
        {
            throw new InvalidDataException("damaged archive", ex);
        }
    }

    static uint Le(byte[] b, long at) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(checked((int)at), 4));

    static string Text(byte[] b, int at, int n)
    {
        int len = 0;
        while (len < n && b[at + len] != 0) len++;
        return Encoding.Latin1.GetString(b, at, len);
    }

    void ReadHspc(Stream f, byte[] head)
    {
        Hashed = true;
        Stamp = Le(head, 0x10);
        long rows = Le(head, 0x18), places = Le(head, 0x20), count = Le(head, 0x38);
        long second = 0x800 + ((rows + 0x7FF) & ~0x7FFL);
        if (count * 20 > rows || count * 12 > places || second + places > Length) throw new InvalidDataException("damaged archive");
        var b = second + places <= head.Length ? head : Prefix(f, checked((int)(second + places)), out _);
        for (long i = 0; i < count; i++)
        {
            long r = 0x800 + 20 * i, p = second + Le(b, r + 12);
            Entries.Add(new PacEntry("", "", Le(b, r) | (ulong)Le(b, r + 4) << 32, Le(b, p), Le(b, p + 4)));
        }
    }

    void ReadEpac(byte[] b, bool epk8)
    {
        if (b.Length < Data) throw new InvalidDataException("too short");
        bool flag16 = Le(b, 0x800) != 0 && (b[0x806] & 1) != 0;
        int[] sizes = { flag16 ? 16 : 12, epk8 ? 16 : 12, epk8 ? 12 : 16, 20 };
        foreach (bool exact in new[] { true, false })
            foreach (int size in sizes)
            {
                Entries.Clear();
                if (TryEpac(b, size, out uint used) && (!exact || used == Le(b, 4)))
                {
                    CutNames = size == 20;
                    return;
                }
            }
        throw new InvalidDataException("unknown table");
    }

    bool TryEpac(byte[] b, int esz, out uint used)
    {
        used = 0;
        int nlen = esz == 16 ? 8 : 4, words = esz == 12 ? 3 : 4, p = 0x800;
        while (p + 12 <= Data && Le(b, p) != 0)
        {
            string group = Encoding.Latin1.GetString(b, p, 4);
            int w = b[p + 4] | b[p + 5] << 8, count = w / words;
            p += 12;
            if (w % words != 0 || p + esz * count > Data) return false;
            for (int k = 0; k < count; k++, p += esz)
            {
                for (int c = 0; c < nlen && b[p + c] != 0; c++)
                    if (b[p + c] < 0x20) return false;
                uint sector = Le(b, p + nlen), size = Le(b, p + nlen + 4);
                if (sector >= 0x200000 || esz == 20 && Le(b, p + 12) != size) return false;
                if (Data + sector * 0x800L + size * 0x100L > Length + 0x800) return false;
                string name = Text(b, p, nlen);
                Entries.Add(new PacEntry(group, name, PacCatalog.HashOf(group, name), sector + Data / 0x800, size));
            }
            used += (uint)(12 + esz * count);
        }
        return true;
    }

    // ---- the first bytes of the unpacked file

    static byte[] ReadAt(Stream f, long at, long n)
    {
        n = Math.Clamp(f.Length - at, 0, n);
        var b = new byte[n];
        f.Position = at;
        f.ReadExactly(b);
        return b;
    }

    static byte[] Prefix(Stream f, int want, out long length)
    {
        var h = ReadAt(f, 0, 16);
        length = f.Length;
        if (h.Length < 16 || BinaryPrimitives.ReadUInt32BigEndian(h) != 0x0FF512ED) return ReadAt(f, 0, want);

        // flags: bits 4-5 chunk = 32 KB << n, 6-21 chunks, 22-23 width of a size in the table (20 or 32 bits)
        uint flags = BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(12));
        int count = (int)(flags >> 6 & 0xFFFF), bits = (flags & 0xC00000) != 0 ? 32 : 20, window = 15 + (int)(flags >> 4 & 3);
        var table = ReadAt(f, 16, (bits * (long)count + 31) / 32 * 4);
        long data = 16 + table.Length, next = data;
        var sizes = new int[count];
        length = 0;
        for (int i = 0; i < count; i++)
        {
            uint v = 0;
            for (long q = (long)i * bits; q < (long)(i + 1) * bits; q++) v = v << 1 | (uint)(table[q / 8] >> (int)(7 - q % 8) & 1);
            sizes[i] = checked((int)v);
            length += v;
        }
        var result = new byte[Math.Min(want, length)];
        int done = 0;
        for (int i = 0; i < count && done < result.Length; i++)
        {
            // chunk i is at i * chunk (the first one after the table); some files have them back to back
            long slot = i == 0 ? data : (long)i << window;
            int need = Math.Min(sizes[i], result.Length - done);
            byte[]? plain = null;
            foreach (long start in slot == next ? new[] { slot } : new[] { slot, next })
                if ((plain = Chunk(f, start, sizes[i], need, window, out next)) != null) break;
            if (plain == null) throw new InvalidDataException("damaged compression");
            Array.Copy(plain, 0, result, done, need);
            done += need;
        }
        return result;
    }

    static byte[]? Chunk(Stream f, long start, int size, int need, int window, out long after)
    {
        var b = ReadAt(f, start, size + size / 8 + 0x1000L);
        after = start;
        if (b.Length < 2) return null;
        if (b[0] == 0 && b[1] == 0)   // stored
        {
            after = start + 2 + size;
            return b.Length >= 2 + size ? b[2..(2 + size)] : null;
        }
        // frames: {u16 packed size} for 32 KB, or {0xFF, u16 unpacked size, u16 packed size}
        var frames = new List<(int At, int Packed, int Plain)>();
        int p = 0, total = 0;
        while (total < size)
        {
            int plain = 0x8000, packed;
            if (p + 5 > b.Length) return null;
            if (b[p] == 0xFF)
            {
                plain = b[p + 1] << 8 | b[p + 2];
                packed = b[p + 3] << 8 | b[p + 4];
                p += 5;
            }
            else
            {
                packed = b[p] << 8 | b[p + 1];
                p += 2;
            }
            if (packed == 0 || plain == 0 || p + packed > b.Length) return null;
            frames.Add((p, packed, plain));
            p += packed;
            total += plain;
        }
        after = start + p;
        try { return new Lzx(b, window).Decode(frames, size, need); }
        catch (Exception ex) when (ex is InvalidDataException or IndexOutOfRangeException) { return null; }
    }

    // LZX as the Xbox 360 writes it: each frame starts on a new 16-bit word, and a stored block of odd length has no
    // byte added after it.
    sealed class Lzx
    {
        readonly byte[] src;
        readonly int slots;
        readonly byte[] mainLen, lengthLen = new byte[249];
        readonly int[] r = { 1, 1, 1 };
        int pos, end, left;
        uint word;
        Tree main = null!, length = null!, aligned = null!;
        static readonly int[] Extra = Enumerable.Range(0, 36).Select(i => i < 4 ? 0 : i / 2 - 1).ToArray();
        static readonly int[] Base = Enumerable.Range(0, 36).Select(i => Extra.Take(i).Sum(e => 1 << e)).ToArray();

        public Lzx(byte[] source, int window)
        {
            src = source;
            slots = window * 2;   // 30, 32, 34, 36
            mainLen = new byte[256 + slots * 8];
        }

        // Canonical Huffman codes, read a bit at a time (only the first chunk or two of a file are ever read).
        sealed class Tree
        {
            readonly int[] count = new int[17];
            readonly int[] symbols;

            public Tree(byte[] lengths)
            {
                symbols = new int[lengths.Length];
                foreach (byte l in lengths) count[l]++;
                count[0] = 0;
                var at = new int[18];
                for (int i = 1; i <= 16; i++) at[i + 1] = at[i] + count[i];
                for (int s = 0; s < lengths.Length; s++)
                    if (lengths[s] != 0) symbols[at[lengths[s]]++] = s;
            }

            public int Next(Lzx z)
            {
                int code = 0, first = 0, index = 0;
                for (int l = 1; l <= 16; l++)
                {
                    code |= z.Bit();
                    if (code - first < count[l]) return symbols[index + code - first];
                    index += count[l];
                    first = first + count[l] << 1;
                    code <<= 1;
                }
                throw new InvalidDataException("bad code");
            }
        }

        int Bit()
        {
            if (left == 0)
            {
                word = (uint)((pos < end ? src[pos] : 0) | (pos + 1 < end ? src[pos + 1] : 0) << 8);
                pos += 2;
                left = 16;
                if (pos > end + 8) throw new InvalidDataException("past the end");
            }
            return (int)(word >> --left & 1);
        }

        int Bits(int n)
        {
            int v = 0;
            while (n-- > 0) v = v << 1 | Bit();
            return v;
        }

        void Lengths(byte[] l, int from, int to)
        {
            var pre = new byte[20];
            for (int i = 0; i < 20; i++) pre[i] = (byte)Bits(4);
            var t = new Tree(pre);
            while (from < to)
            {
                int s = t.Next(this), run = 1;
                byte v = 0;
                if (s < 17) v = (byte)((l[from] - s + 17) % 17);
                else if (s == 17) run = Bits(4) + 4;
                else if (s == 18) run = Bits(5) + 20;
                else
                {
                    run = Bits(1) + 4;
                    v = (byte)((l[from] - t.Next(this) + 17) % 17);
                }
                if (from + run > to) throw new InvalidDataException("bad lengths");
                while (run-- > 0) l[from++] = v;
            }
        }

        public byte[] Decode(List<(int At, int Packed, int Plain)> frames, int size, int need)
        {
            var o = new byte[size];
            int at = 0, block = 0, type = 0;
            bool first = true;
            foreach (var (start, packed, plain) in frames)
            {
                pos = start;
                end = start + packed;
                left = 0;
                if (first && Bit() != 0) throw new InvalidDataException("E8 translation");   // (no pac has it)
                first = false;
                int stop = Math.Min(size, at + plain);
                while (at < stop)
                {
                    if (block == 0)
                    {
                        type = Bits(3);
                        block = Bits(24);
                        if (type == 3)
                        {
                            if (left == 0) pos += 2;   // (1 to 16 bits up to the next word)
                            left = 0;
                            for (int i = 0; i < 3; i++, pos += 4) r[i] = checked((int)Le(src, pos));
                        }
                        else if (type is 1 or 2)
                        {
                            if (type == 2)
                            {
                                var a = new byte[8];
                                for (int i = 0; i < 8; i++) a[i] = (byte)Bits(3);
                                aligned = new Tree(a);
                            }
                            Lengths(mainLen, 0, 256);
                            Lengths(mainLen, 256, mainLen.Length);
                            main = new Tree(mainLen);
                            Lengths(lengthLen, 0, 249);
                            length = new Tree(lengthLen);
                        }
                        else throw new InvalidDataException("bad block");
                        continue;
                    }
                    if (type == 3)
                    {
                        int n = Math.Min(block, stop - at);
                        if (pos + n > end) throw new InvalidDataException("short frame");
                        Array.Copy(src, pos, o, at, n);
                        pos += n;
                        at += n;
                        block -= n;
                        continue;
                    }
                    int s = main.Next(this);
                    if (s < 256)
                    {
                        o[at++] = (byte)s;
                        block--;
                        continue;
                    }
                    s -= 256;
                    int len = s & 7, slot = s >> 3, back;
                    if (len == 7) len += length.Next(this);
                    len += 2;
                    if (slot < 3)
                    {
                        back = r[slot];
                        r[slot] = r[0];
                        r[0] = back;
                    }
                    else
                    {
                        int e = Extra[slot];
                        back = Base[slot] - 2 + (type == 2 && e >= 3 ? (Bits(e - 3) << 3) + aligned.Next(this) : Bits(e));
                        r[2] = r[1];
                        r[1] = r[0];
                        r[0] = back;
                    }
                    if (back <= 0 || back > at || at + len > stop || len > block) throw new InvalidDataException("bad match");
                    for (int i = 0; i < len; i++, at++) o[at] = o[at - back];
                    block -= len;
                }
                if (at >= need) return o;
            }
            return o;
        }
    }
}

public enum CatalogIssue
{
    Unreadable,       // the .pac isn't an archive the game can use
    OtherEntries,     // it hasn't the entries the game expects: Missing of the catalogue's, Extra of its own
    BadCatalog,       // plist360.arc can't be read
}

public sealed record CatalogProblem(CatalogIssue Issue, string File, int Missing = 0, int Extra = 0, string Detail = "");

/// <summary>A plist360.arc in memory, with its plist360.def.</summary>
public sealed class PacCatalog
{
    public static readonly string[] Names = { "plist360.arc", "plist360_4x3.arc" };

    // One row: At = where its {sector, size} is in Bytes; Bias = the file's sector its sectors start from.
    readonly record struct Row(string Group, string Name, ulong Hash, int At, uint Bias);

    public byte[] Bytes { get; }
    public IReadOnlyList<string> Pacs { get; }
    readonly Dictionary<string, int> number = new(StringComparer.OrdinalIgnoreCase);
    readonly List<Row>[] rows;
    readonly int[] stampAt;

    public static string Key(string pac) => pac.Replace('/', '\\').TrimStart('\\');

    public static ulong HashOf(string group, string name)
    {
        var k = Encoding.Latin1.GetBytes("/" + group.TrimEnd(' ') + "/" + name.TrimEnd(' '));
        const ulong m = 0xc6a4a7935bd1e995;
        unchecked
        {
            ulong h = 0x12345678 ^ (ulong)k.Length * m;
            int i = 0;
            for (; i + 8 <= k.Length; i += 8)
            {
                ulong v = BinaryPrimitives.ReadUInt64LittleEndian(k.AsSpan(i)) * m;
                v ^= v >> 47;
                h = (h ^ v * m) * m;
            }
            if (i < k.Length)
            {
                for (int s = 0; i < k.Length; i++, s += 8) h ^= (ulong)k[i] << s;
                h *= m;
            }
            h ^= h >> 47;
            h *= m;
            return h ^ h >> 47;
        }
    }

    public static List<string> ReadDef(byte[] def) =>
        Encoding.Latin1.GetString(def).Split('\n', '\r', '\0').Select(l => l.TrimEnd(' ', '\t'))
            .Where(l => l.Length > 0 && l[0] != ';').ToList();

    /// <summary>arc is changed by Update. Throws InvalidDataException when it can't be read whole.</summary>
    public PacCatalog(byte[] def, byte[] arc)
    {
        Bytes = arc;
        Pacs = ReadDef(def);
        for (int i = 0; i < Pacs.Count; i++) number.TryAdd(Key(Pacs[i]), i);
        rows = Enumerable.Range(0, Pacs.Count).Select(_ => new List<Row>()).ToArray();
        stampAt = new int[Pacs.Count];
        try
        {
            if (arc.Length >= 44 && arc.AsSpan(0, 4).SequenceEqual("HCRA"u8)) ReadArch();
            else ReadOld();
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            throw new InvalidDataException("damaged catalogue", ex);
        }
    }

    uint Be(long at) => BinaryPrimitives.ReadUInt32BigEndian(Bytes.AsSpan(checked((int)at), 4));
    bool Put(int at, uint v)
    {
        if (Be(at) == v) return false;
        BinaryPrimitives.WriteUInt32BigEndian(Bytes.AsSpan(at, 4), v);
        return true;
    }

    void ReadArch()
    {
        var t = Enumerable.Range(0, 8).Select(i => (long)Be(12 + 4 * i)).ToArray();
        for (int i = 0; i < 8; i += 2)
            if (t[i] + t[i + 1] > Bytes.Length) throw new InvalidDataException("damaged catalogue");
        if (t[3] / 12 != Pacs.Count) throw new InvalidDataException("plist360.def and .arc don't go together");
        for (int i = 0; i < Pacs.Count; i++) stampAt[i] = (int)(t[2] + 12 * i);
        for (long r = t[0]; r + 20 <= t[0] + t[1]; r += 20)
        {
            long pac = Be(r + 8), place = Be(r + 12);
            if (pac % 12 != 0 || pac / 12 >= Pacs.Count || place + 12 > t[5]) throw new InvalidDataException("damaged catalogue");
            rows[pac / 12].Add(new Row("", "", (ulong)Be(r) << 32 | Be(r + 4), (int)(t[4] + place), 0));
        }
    }

    void ReadOld()
    {
        long o = 0;
        for (int pac = 0; ; pac++)
        {
            if (Be(o) == 0xFFFFFFFF)
            {
                if (pac != Pacs.Count) throw new InvalidDataException("plist360.def and .arc don't go together");
                return;
            }
            if (pac >= Pacs.Count || Bytes[o] != 0xFF || (Bytes[o + 2] << 8 | Bytes[o + 3]) != pac) throw new InvalidDataException("damaged catalogue");
            for (o += 4; Bytes[o] != 0xFF;)
            {
                string group = Encoding.Latin1.GetString(Bytes, (int)o, 4);
                uint v = Be(o + 4);
                int size = (v & 0x1000) != 0 ? 16 : 12, count = (int)(v >> 20) / (size / 4);
                o += 12;
                for (int k = 0; k < count; k++, o += size)
                {
                    string name = Encoding.Latin1.GetString(Bytes, (int)o, size - 8).TrimEnd('\0');
                    rows[pac].Add(new Row(group, name, HashOf(group, name), (int)(o + size - 8), 8));
                }
            }
        }
    }

    public bool Lists(string pac) => number.ContainsKey(Key(pac));

    /// <summary>What the catalogue says of a .pac: sector from the file's start, size / 0x100.</summary>
    public List<(ulong Hash, uint Sector, uint Size)> RowsOf(string pac) =>
        number.TryGetValue(Key(pac), out int n) ? rows[n].Select(r => (r.Hash, Be(r.At) + r.Bias, Be(r.At + 4))).ToList() : new();

    public uint StampOf(string pac) => number.TryGetValue(Key(pac), out int n) && stampAt[n] != 0 ? Be(stampAt[n]) : 0;

    /// <summary>Writes a .pac's places and sizes over the catalogue's. changed: at least one number was different.</summary>
    public CatalogProblem? Update(string pac, PacTable table, out bool changed)
    {
        changed = false;
        if (!number.TryGetValue(Key(pac), out int n)) return null;
        var to = rows[n];
        var from = table.Entries;
        int[] entry = Pair(to, from, table.CutNames);
        for (int i = 0; i < to.Count; i++)
        {
            if (entry[i] < 0) continue;
            var e = from[entry[i]];
            changed |= Put(to[i].At, e.Sector - (e.Size == 0 && e.Sector == 0 ? 0 : to[i].Bias)) | Put(to[i].At + 4, e.Size);
        }
        if (table.Hashed && stampAt[n] != 0) changed |= Put(stampAt[n], table.Stamp);
        int missing = entry.Count(e => e < 0), extra = from.Count - (to.Count - missing);
        return missing + extra > 0 ? new CatalogProblem(CatalogIssue.OtherEntries, pac, missing, extra) : null;
    }

    // For each row, its entry in the .pac (-1: none). By name; the names cut to 4 letters in the .pac can't be found that
    // way: they go in order, only when as many are left on both sides and the others didn't change order.
    static int[] Pair(List<Row> to, List<PacEntry> from, bool cut)
    {
        var known = from.Select(e => e.Hash).ToHashSet();
        if (to.Count == from.Count && !to.Where((r, i) => r.Hash != from[i].Hash && !(cut && from[i].Name.Length == 4 && !known.Contains(r.Hash))).Any())
            return Enumerable.Range(0, to.Count).ToArray();   // the usual case: same entries, same order

        var pair = Enumerable.Repeat(-1, to.Count).ToArray();
        var places = new Dictionary<ulong, List<int>>();
        for (int i = 0; i < from.Count; i++)
        {
            if (!places.TryGetValue(from[i].Hash, out var l)) places[from[i].Hash] = l = new();
            l.Add(i);
        }
        var used = new bool[from.Count];
        foreach (var g in to.Select((r, i) => (r.Hash, i)).GroupBy(x => x.Hash))
        {
            // (two cut names can look the same: then nothing says which is which)
            if (!places.TryGetValue(g.Key, out var l) || l.Count != g.Count()) continue;
            foreach (var ((_, i), e) in g.Zip(l))
            {
                pair[i] = e;
                used[e] = true;
            }
        }
        var rowsLeft = Enumerable.Range(0, to.Count).Where(i => pair[i] < 0).ToList();
        var left = Enumerable.Range(0, from.Count).Where(i => !used[i]).ToList();
        var found = pair.Where(e => e >= 0).ToList();
        bool ordered = found.Zip(found.Skip(1)).All(x => x.First < x.Second);
        if (cut && ordered && rowsLeft.Count == left.Count && left.All(i => from[i].Name.Length == 4) && !rowsLeft.Any(i => known.Contains(to[i].Hash)))
            for (int i = 0; i < left.Count; i++) pair[rowsLeft[i]] = left[i];
        return pair;
    }

    /// <summary>
    /// Makes the catalogues of a folder the game will read right for the mods' .pac files that are in it. original: the
    /// game's own folder, never written; its catalogues are used when the staged folder has none. A staged catalogue may
    /// be a hard link to the original: it is replaced, never written in place. handledElsewhere: .pac files whose
    /// problems don't matter here (the update's catalogue is the one read for them).
    /// </summary>
    public static List<CatalogProblem> PatchFolder(string original, string staged, IEnumerable<string> pacs,
                                                   Func<string, bool>? handledElsewhere = null)
    {
        var problems = new List<CatalogProblem>();
        bool found = false;
        var tables = new Dictionary<string, PacTable?>(StringComparer.OrdinalIgnoreCase);
        var files = pacs.Where(p => p.EndsWith(".pac", StringComparison.OrdinalIgnoreCase)).Select(Key)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (string name in Names)
        {
            string arc = First(staged, original, name), def = First(staged, original, Path.ChangeExtension(name, ".def"));
            if (arc.Length == 0 || def.Length == 0) continue;
            found = true;
            try
            {
                var c = new PacCatalog(File.ReadAllBytes(def), File.ReadAllBytes(arc));
                bool changed = false;
                foreach (string pac in files.Where(c.Lists))
                {
                    if (!tables.TryGetValue(pac, out var table))
                    {
                        try { table = PacTable.Read(Path.Combine(staged, pac)); }
                        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                        {
                            // (a few files are listed with no entry, or only empty ones: nothing to write for them)
                            if (c.RowsOf(pac).Any(r => r.Size != 0)) problems.Add(new CatalogProblem(CatalogIssue.Unreadable, pac, Detail: ex.Message));
                        }
                        tables[pac] = table;
                    }
                    if (table == null) continue;
                    var problem = c.Update(pac, table, out bool one);
                    changed |= one;
                    if (problem != null && handledElsewhere?.Invoke(pac) != true && !problems.Contains(problem)) problems.Add(problem);
                }
                if (!changed) continue;
                string target = Path.Combine(staged, name), temp = target + ".new";
                File.WriteAllBytes(temp, c.Bytes);
                File.Move(temp, target, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                problems.Add(new CatalogProblem(CatalogIssue.BadCatalog, name, Detail: ex.Message));
            }
        }
        if (files.Count > 0 && !found) problems.Add(new CatalogProblem(CatalogIssue.BadCatalog, Names[0], Detail: "not found"));
        return problems;
    }

    static string First(string a, string b, string name)
    {
        foreach (string d in new[] { a, b })
            if (File.Exists(Path.Combine(d, name))) return Path.Combine(d, name);
        return "";
    }
}
