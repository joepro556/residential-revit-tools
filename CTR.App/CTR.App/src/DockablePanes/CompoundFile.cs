// =============================================================================
// CTR.App — Minimal OLE2 / Compound File Binary (MS-CFB) reader
// =============================================================================
// Just enough of the MS-CFB structured-storage format to pull a SINGLE named
// stream out of a .rfa — specifically Revit's embedded preview stream
// ("RevitPreview4.0"). No external dependencies (in the spirit of the in-house
// Markdown converter).
//
// Why not byte-scan the raw file for a PNG? An .rfa stores several PNGs (the
// preview, plus textures / cached element images in the "Latest" / "Contents"
// streams). A linear scan grabs whichever appears first physically, which is
// often NOT the preview. Reading the preview straight out of its own stream is
// deterministic. Reads are seek-based (only the needed sectors), so a large
// family is not loaded wholesale just to fetch a ~1.5 KB preview.
//
// Spec: [MS-CFB]. Handles both 512-byte (v3) and 4096-byte (v4) sectors, the
// DIFAT/FAT chains, the directory, and the mini-FAT / mini-stream used for
// streams smaller than the mini-stream cutoff (the preview is one of these).
// =============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace CTR.App.DockablePanes;

internal sealed class CompoundFile
{
    private const uint ENDOFCHAIN = 0xFFFFFFFE;
    private const uint MAXREG     = 0xFFFFFFFA;   // highest valid (regular) sector id

    private readonly Stream _s;
    private readonly int _sectorSize;
    private readonly int _miniSectorSize;
    private readonly int _miniCutoff;
    private readonly uint[] _fat;
    private readonly uint[] _miniFat;
    private readonly byte[] _miniStream;
    private readonly List<Entry> _entries = new();

    private readonly struct Entry
    {
        public Entry(string name, byte type, uint start, long size)
        { Name = name; Type = type; Start = start; Size = size; }
        public string Name { get; }
        public byte Type { get; }     // 1=storage, 2=stream, 5=root
        public uint Start { get; }
        public long Size { get; }
    }

    /// <summary>
    /// Opens <paramref name="path"/> and returns the raw bytes of the named
    /// stream, or null if the file isn't a compound file or has no such stream.
    /// </summary>
    public static byte[]? ReadNamedStream(string path, string streamName)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var cf = new CompoundFile(fs);
        foreach (var e in cf._entries)
            if (e.Type == 2 && string.Equals(e.Name, streamName, StringComparison.Ordinal))
                return cf.ReadStream(e);
        return null;
    }

    private CompoundFile(Stream s)
    {
        _s = s;
        byte[] header = ReadAt(0, 512);
        if (header[0] != 0xD0 || header[1] != 0xCF || header[2] != 0x11 || header[3] != 0xE0)
            throw new InvalidDataException("Not a compound file.");

        _sectorSize     = 1 << BitConverter.ToUInt16(header, 30);
        _miniSectorSize = 1 << BitConverter.ToUInt16(header, 32);
        uint firstDir     = BitConverter.ToUInt32(header, 48);
        _miniCutoff       = (int)BitConverter.ToUInt32(header, 56);
        uint firstMiniFat = BitConverter.ToUInt32(header, 60);
        int  numMiniFat   = (int)BitConverter.ToUInt32(header, 64);
        uint firstDifat   = BitConverter.ToUInt32(header, 68);
        int  numDifat     = (int)BitConverter.ToUInt32(header, 72);
        int  perSector    = _sectorSize / 4;

        // DIFAT: first 109 FAT-sector locations live in the header; the rest are
        // chained through dedicated DIFAT sectors.
        var fatSectors = new List<uint>();
        for (int i = 0; i < 109; i++)
        {
            uint v = BitConverter.ToUInt32(header, 76 + i * 4);
            if (v <= MAXREG) fatSectors.Add(v);
        }
        uint ds = firstDifat;
        while (numDifat-- > 0 && ds != ENDOFCHAIN && ds <= MAXREG)
        {
            byte[] sec = ReadSector(ds);
            for (int i = 0; i < perSector - 1; i++)
            {
                uint v = BitConverter.ToUInt32(sec, i * 4);
                if (v <= MAXREG) fatSectors.Add(v);
            }
            ds = BitConverter.ToUInt32(sec, (perSector - 1) * 4);
        }

        // FAT — concatenation of every FAT sector's entries.
        _fat = new uint[fatSectors.Count * perSector];
        int idx = 0;
        foreach (uint fs in fatSectors)
        {
            byte[] sec = ReadSector(fs);
            for (int i = 0; i < perSector; i++) _fat[idx++] = BitConverter.ToUInt32(sec, i * 4);
        }

        // Directory — entries are a flat 128-byte array (we don't need the
        // red-black tree structure, just to find a stream by name).
        byte[] dir = ReadChain(firstDir);
        Entry? root = null;
        for (int o = 0; o + 128 <= dir.Length; o += 128)
        {
            byte type = dir[o + 66];
            if (type == 0) continue;   // unallocated entry
            int nameLen = BitConverter.ToUInt16(dir, o + 64);
            string name = nameLen > 2 ? Encoding.Unicode.GetString(dir, o, nameLen - 2) : string.Empty;
            var e = new Entry(name, type,
                BitConverter.ToUInt32(dir, o + 116),
                BitConverter.ToUInt32(dir, o + 120));
            _entries.Add(e);
            if (type == 5) root = e;
        }

        // The mini stream is the root entry's regular-FAT chain; small streams
        // are carved out of it via the mini-FAT.
        _miniStream = root.HasValue ? ReadChain(root.Value.Start, root.Value.Size) : Array.Empty<byte>();

        if (numMiniFat > 0 && firstMiniFat <= MAXREG)
        {
            byte[] mf = ReadChain(firstMiniFat);
            _miniFat = new uint[mf.Length / 4];
            for (int i = 0; i < _miniFat.Length; i++) _miniFat[i] = BitConverter.ToUInt32(mf, i * 4);
        }
        else _miniFat = Array.Empty<uint>();
    }

    private byte[] ReadStream(Entry e)
    {
        if (e.Size >= _miniCutoff) return ReadChain(e.Start, e.Size);

        // Mini-FAT chain indexing into the mini stream.
        using var ms = new MemoryStream();
        uint s = e.Start; int guard = 0;
        while (s != ENDOFCHAIN && s <= MAXREG && guard++ < 2_000_000)
        {
            int off = (int)(s * (uint)_miniSectorSize);
            int n = Math.Min(_miniSectorSize, _miniStream.Length - off);
            if (n > 0) ms.Write(_miniStream, off, n);
            if (s >= _miniFat.Length) break;
            s = _miniFat[s];
        }
        return Trim(ms.ToArray(), e.Size);
    }

    private byte[] ReadChain(uint start, long limit = long.MaxValue)
    {
        using var ms = new MemoryStream();
        uint s = start; int guard = 0;
        while (s != ENDOFCHAIN && s <= MAXREG && guard++ < 2_000_000 && ms.Length < limit)
        {
            ms.Write(ReadSector(s), 0, _sectorSize);
            if (s >= _fat.Length) break;
            s = _fat[s];
        }
        return Trim(ms.ToArray(), limit);
    }

    private static byte[] Trim(byte[] b, long len)
        => (len >= 0 && len < b.Length) ? b[..(int)len] : b;

    private byte[] ReadSector(uint id) => ReadAt((id + 1L) * _sectorSize, _sectorSize);

    private byte[] ReadAt(long offset, int count)
    {
        _s.Seek(offset, SeekOrigin.Begin);
        byte[] buf = new byte[count];   // short reads leave a zero-padded tail
        int read = 0;
        while (read < count)
        {
            int n = _s.Read(buf, read, count - read);
            if (n <= 0) break;
            read += n;
        }
        return buf;
    }
}
