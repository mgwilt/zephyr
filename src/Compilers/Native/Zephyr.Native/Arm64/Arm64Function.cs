using System;
using System.Collections.Immutable;

namespace Zephyr.Native.Arm64;

internal sealed record Arm64Function(string Symbol, string Prototype, ImmutableArray<uint> Words)
{
    internal byte[] GetBytes()
    {
        byte[] data = new byte[checked(Words.Length * sizeof(uint))];
        InstructionWriter.WriteArm64(Words.AsSpan(), data);
        return data;
    }
}
