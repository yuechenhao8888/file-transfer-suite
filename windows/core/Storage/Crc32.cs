using System.Buffers.Binary;

namespace FT.Windows.Core.Storage;

public sealed class Crc32
{
    private static readonly uint[][] Tables = BuildTables();
    private uint _value = uint.MaxValue;

    public void Append(ReadOnlySpan<byte> data)
    {
        var value = _value;
        while (data.Length >= 8)
        {
            value ^= BinaryPrimitives.ReadUInt32LittleEndian(data);
            value = Tables[7][(byte)value] ^ Tables[6][(byte)(value >> 8)] ^ Tables[5][(byte)(value >> 16)] ^ Tables[4][value >> 24]
                ^ Tables[3][data[4]] ^ Tables[2][data[5]] ^ Tables[1][data[6]] ^ Tables[0][data[7]];
            data = data[8..];
        }
        foreach (var item in data) value = Tables[0][(byte)(value ^ item)] ^ (value >> 8);
        _value = value;
    }

    public uint GetCurrent() => ~_value;

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        var crc = new Crc32();
        crc.Append(data);
        return crc.GetCurrent();
    }

    private static uint[][] BuildTables()
    {
        var tables = Enumerable.Range(0, 8).Select(_ => new uint[256]).ToArray();
        for (uint index = 0; index < tables[0].Length; index++)
        {
            var value = index;
            for (var bit = 0; bit < 8; bit++) value = (value & 1) == 0 ? value >> 1 : (value >> 1) ^ 0xEDB88320u;
            tables[0][index] = value;
        }
        for (var table = 1; table < tables.Length; table++)
        {
            for (var index = 0; index < tables[table].Length; index++)
            {
                var value = tables[table - 1][index];
                tables[table][index] = tables[0][(byte)value] ^ (value >> 8);
            }
        }
        return tables;
    }
}
