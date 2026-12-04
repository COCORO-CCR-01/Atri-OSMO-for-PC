using System;
using System.Buffers.Binary;

namespace OsmoWin;

internal readonly record struct CardInfo(bool Inserted, byte State, uint Total, uint Free)
{
    internal bool HasCapacity => Inserted && Total > 0 && Free <= Total;

    internal static CardInfo? Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 10 || data[0] != 0) return null;
        return new((data[1] & 1) != 0, (byte)((data[1] >> 1) & 15),
            BinaryPrimitives.ReadUInt32LittleEndian(data[2..]), BinaryPrimitives.ReadUInt32LittleEndian(data[6..]));
    }
}
