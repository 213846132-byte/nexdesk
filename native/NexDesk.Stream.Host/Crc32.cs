using System;

namespace NexDesk.Stream.Host;

/// <summary>Standard IEEE 802.3 CRC32 (polynomial 0xEDB88320, reflected, init/final 0xFFFFFFFF).</summary>
public static class Crc32
{
    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint crc = i;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            table[i] = crc;
        }
        return table;
    }

    /// <summary>Computes the CRC32 of a buffer.</summary>
    public static uint Compute(ReadOnlySpan<byte> data)
    {
        uint state = Begin();
        state = Append(state, data);
        return End(state);
    }

    public static uint Begin() => 0xFFFFFFFFu;

    public static uint End(uint state) => state ^ 0xFFFFFFFFu;

    /// <summary>Incrementally appends bytes to an in-progress CRC32 state.</summary>
    public static uint Append(uint state, ReadOnlySpan<byte> data)
    {
        uint crc = state;
        uint[] table = Table;
        for (int i = 0; i < data.Length; i++)
            crc = table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        return crc;
    }
}
