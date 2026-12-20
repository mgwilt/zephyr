using System;
using System.IO;
using Zephyr.Native;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Zephyr.Verification;

/// <summary>
/// Recognizes just the supported Linux startup sequences and checks their
/// destinations in the final ELF image. No symbol or section table is trusted
/// to locate the kernel, nor is any general-purpose ELF loader required.
/// </summary>
internal static class LinuxImage
{
    public static void Validate(ReadOnlySpan<byte> image, NativeTarget target, ReadOnlySpan<byte> kernel)
    {
        const int Entry = 176;
        bool arm = target == NativeTarget.LinuxArm64;
        if (image.Length < Entry || target is not (NativeTarget.LinuxArm64 or NativeTarget.LinuxX64) ||
            !image[..7].SequenceEqual("\u007fELF\u0002\u0001\u0001"u8) || !Zero(image[7..16]) ||
            ReadUInt16LittleEndian(image[16..]) != 3 || ReadUInt16LittleEndian(image[18..]) != (arm ? 183 : 62) ||
            ReadUInt32LittleEndian(image[20..]) != 1 || ReadUInt64LittleEndian(image[24..]) != Entry ||
            ReadUInt64LittleEndian(image[32..]) != 64 || !Zero(image[40..52]) ||
            ReadUInt16LittleEndian(image[52..]) != 64 || ReadUInt16LittleEndian(image[54..]) != 56 ||
            ReadUInt16LittleEndian(image[56..]) != 2 || !Zero(image[58..64]))
        {
            throw new InvalidDataException("Invalid ELF64 identity, entry address or program header layout.");
        }

        CheckSegment(image[64..120], 1, 5, image.Length, arm ? 65536 : 4096);
        CheckSegment(image[120..Entry], 0x6474e551, 6, 0, 16);
        ReadOnlySpan<byte> text = image[Entry..];
        int size = arm ? 60 : 47;
        if (kernel.IsEmpty || text.Length < size || !text[size..].SequenceEqual(kernel))
        {
            throw new InvalidDataException("The entry call must reach exactly the validated kernel bytes.");
        }

        if (arm)
        {
            ValidateArm64(text[..size]);
        }
        else
        {
            ValidateX64(text[..size]);
        }
    }

    private static bool Zero(ReadOnlySpan<byte> bytes) => bytes.IndexOfAnyExcept((byte)0) < 0;

    private static void CheckSegment(ReadOnlySpan<byte> header, uint kind, uint permissions, int size, int alignment)
    {
        if (ReadUInt32LittleEndian(header) != kind || ReadUInt32LittleEndian(header[4..]) != permissions ||
            !Zero(header[8..32]) || ReadInt64LittleEndian(header[32..]) != size ||
            ReadInt64LittleEndian(header[40..]) != size || ReadInt64LittleEndian(header[48..]) != alignment)
        {
            throw new InvalidDataException("Unexpected ELF program segment, permissions, size or alignment.");
        }
    }

    private static void ValidateX64(ReadOnlySpan<byte> code)
    {
        const int Scan = 14;
        const int Usage = 24;
        const int Invoke = 31;
        const int Exit = 38;
        static int Target(ReadOnlySpan<byte> bytes, int pc) => pc + 2 + unchecked((sbyte)bytes[pc + 1]);

        // argc == 2, pointer from argv[1], zero initial count.
        if (!code[..6].SequenceEqual<byte>([0x48, 0x83, 0x3c, 0x24, 2, 0x75]) || Target(code, 5) != Usage ||
            !code[7..Scan].SequenceEqual<byte>([0x48, 0x8b, 0x7c, 0x24, 16, 0x31, 0xf6]) ||
            // Compare the indexed byte with zero, then increment and test sign.
            !code[Scan..19].SequenceEqual<byte>([0x80, 0x3c, 0x37, 0, 0x74]) || Target(code, 18) != Invoke ||
            !code[20..23].SequenceEqual<byte>([0xff, 0xc6, 0x79]) || Target(code, 22) != Scan ||
            // Invalid input skips the kernel. A valid call returns through eax.
            code[Usage] != 0xbf || ReadUInt32LittleEndian(code[25..]) != 64 ||
            code[29] != 0xeb || Target(code, 29) != Exit || code[Invoke] != 0xe8 ||
            36L + ReadInt32LittleEndian(code[32..]) != code.Length ||
            !code[36..39].SequenceEqual<byte>([0x89, 0xc7, 0xb8]) || ReadUInt32LittleEndian(code[39..]) != 60 ||
            !code[43..].SequenceEqual<byte>([0x0f, 5, 0x0f, 0x0b]))
        {
            throw new InvalidDataException("Unrecognized x64 Linux argument scan, kernel call or exit.");
        }
    }

    private static void ValidateArm64(ReadOnlySpan<byte> code)
    {
        const int Scan = 5;
        const int Usage = 9;
        const int Invoke = 11;
        const int Exit = 12;
        Span<uint> words = stackalloc uint[15];
        for (int i = 0; i < words.Length; i++)
        {
            words[i] = ReadUInt32LittleEndian(code[(4 * i)..]);
        }

        // Match the opcode and registers separately from signed PC-relative
        // offsets, which count instruction words from the branch itself.
        if (words[0] != 0xf94003e9 || words[1] != (0xf100013fu | (2u << 10)) ||
            (words[2] & 0xff00001f) != 0x54000001 || 2 + ((int)words[2] << 8 >> 13) != Usage ||
            words[3] != (0xf94003e0u | (2u << 10)) || words[4] != 0x2a1f03e1 ||
            words[Scan] != 0x3861480a || (words[6] & 0xff00001f) != 0x3400000a ||
            6 + ((int)words[6] << 8 >> 13) != Invoke || words[7] != 0x11000421 ||
            (words[8] & 0xfff8001f) != 0x36f80001 || 8 + ((int)words[8] << 13 >> 18) != Scan ||
            words[Usage] != (0x52800000u | (64u << 5)) || words[10] >> 26 != 5 ||
            10 + ((int)words[10] << 6 >> 6) != Exit || words[Invoke] >> 26 != 37 ||
            Invoke + ((int)words[Invoke] << 6 >> 6) != words.Length ||
            words[Exit] != (0x52800008u | (93u << 5)) || words[13] != 0xd4000001 || words[14] != 0xd4200000)
        {
            throw new InvalidDataException("Unrecognized Arm64 Linux argument scan, kernel call or exit.");
        }
    }
}
