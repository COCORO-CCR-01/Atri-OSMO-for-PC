using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace OsmoWin;

internal static class AlbumWire
{
    internal sealed record Entry(uint Index, uint Size, byte Type, string? Path)
    {
        public string DisplayName => string.IsNullOrEmpty(Path) ? $"{Index} ({(Type == 0 ? "JPEG" : $"类型 {Type}")})" : Path;
        public string SizeText => Size == 0 ? "—" : $"{Size:N0} 字节";
    }
    internal sealed record Chunk(byte Kind, byte Type, ushort Session, uint Sequence, bool Last, byte[] Bytes);
    private static ReadOnlySpan<byte> Marker => [0, 0, 1, 255];

    internal static byte[] Request(byte kind, byte type, ushort session, ReadOnlySpan<byte> content)
    {
        if (kind > 7 || type > 31 || content.Length > 255) throw new ArgumentOutOfRangeException();
        var data = new byte[10 + content.Length];
        data[0] = 0x4a; data[1] = (byte)((kind << 5) | type);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2), (ushort)data.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), session);
        content.CopyTo(data.AsSpan(10));
        return data;
    }

    internal static byte[] ListRequest(ushort session) => Request(0, 0, session, [1, 0, 0, 0, 255, 255, 0]);

    internal static byte[] OriginalRequest(ushort session, uint index)
    {
        Span<byte> b = stackalloc byte[16];
        b.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(b, index);
        b[4] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(b[12..], uint.MaxValue);
        return Request(1, 0, session, b);
    }

    // The media UDT stream multiplexes video NALs and outer 00 00 01 FF frames.
    // Do not accept a candidate without both DUML CRCs and consistent nested lengths.
    internal sealed class Decoder
    {
        private readonly byte[] _buffer = new byte[8192];
        private int _count;

        internal IEnumerable<Chunk> Feed(byte[] data, int count)
        {
            if (count < 0 || count > data.Length || _count + count > _buffer.Length)
                throw new ArgumentOutOfRangeException(nameof(count));
            Buffer.BlockCopy(data, 0, _buffer, _count, count);
            _count += count;
            int at = 0;
            while (at + 12 <= _count)
            {
                int hit = _buffer.AsSpan(at, _count - at).IndexOf(Marker);
                if (hit < 0) { at = _count - 3; break; }
                at += hit;
                if (at + 12 > _count) break;
                int length = BinaryPrimitives.ReadInt32LittleEndian(_buffer.AsSpan(at + 4));
                if (length is < 35 or > 1035 || _buffer[at + 8] != 0x4c || _buffer[at + 9] != 0x10)
                { at++; continue; }
                if (at + length > _count) break;
                if (Decode(_buffer.AsSpan(at + 12, length - 12)) is not { } chunk) { at++; continue; }
                at += length;
                yield return chunk;
            }
            Buffer.BlockCopy(_buffer, at, _buffer, 0, _count - at);
            _count -= at;
        }
    }

    private static Chunk? Decode(ReadOnlySpan<byte> f)
    {
        if (f[0] != 0x55 || (f[1] | ((f[2] & 3) << 8)) != f.Length || f[4] != 1 || f[5] != 2 ||
            f[9] != 0 || f[10] != 0x27 || Duml.Crc8(0x77, f[..3]) != f[3] ||
            Duml.Crc16(0x3692, f[..^2]) != BinaryPrimitives.ReadUInt16LittleEndian(f[^2..])) return null;
        var d = f[11..^2];
        ushort packedLength = BinaryPrimitives.ReadUInt16LittleEndian(d[2..]);
        if (d[0] != 0x4a || (packedLength & 4095) != d.Length) return null;
        return new((byte)(d[1] >> 5), (byte)(d[1] & 31),
            BinaryPrimitives.ReadUInt16LittleEndian(d[4..]), BinaryPrimitives.ReadUInt32LittleEndian(d[6..]),
            (packedLength >> 12) != 0, d[10..].ToArray());
    }

    internal static List<Entry> ParseList(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8 || BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) != data.Length)
            throw new InvalidDataException("相册列表长度不匹配。");
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (count > (data.Length - 8) / 23) throw new InvalidDataException("相册条目数量异常。");
        var entries = new List<Entry>((int)count);
        int i = 8;
        for (uint row = 0; row < count; row++)
        {
            if (i > data.Length - 23) throw new InvalidDataException("相册条目截断。");
            int pathLength = data[i + 22];
            if (pathLength > data.Length - i - 23) throw new InvalidDataException("相册名称截断。");
            var path = data.Slice(i + 23, pathLength);
            bool printable = pathLength != 0;
            foreach (byte value in path) if (value < 32 || value > 126) printable = false;
            entries.Add(new(BinaryPrimitives.ReadUInt32LittleEndian(data[(i + 8)..]),
                BinaryPrimitives.ReadUInt32LittleEndian(data[(i + 4)..]), data[i + 16],
                printable ? System.Text.Encoding.ASCII.GetString(path) : null));
            i += 23 + pathLength;
        }
        if (i != data.Length) throw new InvalidDataException("相册列表有未识别的尾部数据。");
        return entries;
    }
}
