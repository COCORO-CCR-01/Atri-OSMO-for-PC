using System;
using System.Buffers.Binary;

namespace OsmoWin;

/// <summary>DUML packet codec (ports osmo_stream/duml.py).</summary>
internal static partial class Duml
{
    public const byte Magic = 0x55;

    public static byte Crc8(byte init, ReadOnlySpan<byte> data)
    {
        byte c = init;
        foreach (byte b in data) c = Crc8Table[(b ^ c) & 0xFF];
        return c;
    }

    public static ushort Crc16(ushort init, ReadOnlySpan<byte> data)
    {
        ushort c = init;
        foreach (byte b in data)
            c = (ushort)(((c >> 8) ^ Crc16Table[(c ^ b) & 0xFF]) & 0xFFFF);
        return c;
    }

    public static byte[] Build(byte src, byte dst, byte cmdSet, byte cmdId,
                               ReadOnlySpan<byte> data = default, ushort seq = 0, byte flags = 0)
    {
        int total = 13 + data.Length;   // 4 hdr + 2 addr + 2 seq + 3 cmd + data + 2 crc
        var buf = new byte[total];
        int i = 0;
        buf[i++] = Magic;
        buf[i++] = (byte)(total & 0xFF);
        buf[i++] = (byte)(((total >> 8) & 0x03) | 0x04);
        buf[i++] = Crc8(0x77, buf.AsSpan(0, 3));
        buf[i++] = src;
        buf[i++] = dst;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(i, 2), seq); i += 2;
        buf[i++] = flags;
        buf[i++] = cmdSet;
        buf[i++] = cmdId;
        data.CopyTo(buf.AsSpan(i)); i += data.Length;
        ushort crc = Crc16(0x3692, buf.AsSpan(0, total - 2));
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(total - 2, 2), crc);
        return buf;
    }

    public sealed class Packet
    {
        public int Length;
        public byte Src, Dst, Flags, CmdSet, CmdId;
        public ushort Seq;
        public byte[] Data = Array.Empty<byte>();
    }

    /// <summary>Try to parse one packet from the front of <paramref name="buf"/>.</summary>
    public static bool TryParse(ReadOnlySpan<byte> buf, out Packet? pkt, out int consumed)
    {
        pkt = null;
        consumed = 0;
        if (buf.Length < 13 || buf[0] != Magic) return false;
        int total = buf[1] | ((buf[2] & 0x03) << 8);
        if (total < 13 || total > buf.Length) return false;
        var p = new Packet
        {
            Length = total,
            Src = buf[4],
            Dst = buf[5],
            Seq = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(6, 2)),
            Flags = buf[8],
            CmdSet = buf[9],
            CmdId = buf[10],
            Data = buf.Slice(11, total - 13).ToArray(),
        };
        pkt = p;
        consumed = total;
        return true;
    }
}
