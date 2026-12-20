using System;
using System.Buffers.Binary;
using System.Collections.Immutable;

namespace Zephyr.Native.Arm64;

internal sealed record Arm64Function(string Symbol, string Prototype, ImmutableArray<uint> Words)
{
    internal byte[] GetBytes()
    {
        byte[] data = new byte[Words.Length * sizeof(uint)];
        for (int i = 0; i < Words.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i * sizeof(uint)), Words[i]);
        }

        return data;
    }
}
