namespace Zephyr.Native.X64;

internal sealed partial class CodeWriter
{
    // RDI points to the input, R11D is the current element index.
    // Four unaligned loads feed an SSE2 reduction. R9 holds the result.
    public void Reduce(bool signed, byte? marker, bool search)
    {
        Move(false, Register.Rax, Register.R11);
        _bytes.AddRange([0x48, 0x8d, 0x14, marker.HasValue || search ? (byte)0x07 : (byte)0x87]); // lea rdx, [rdi+rax*scale]
        _bytes.AddRange([0xf3, 0x0f, 0x6f, 0x02]); // movdqu xmm0, [rdx]
        for (int i = 1; i < 4; i++)
        {
            _bytes.AddRange([0xf3, 0x0f, 0x6f, (byte)(0x42 + 8 * i), (byte)(16 * i)]);
        }

        if (search)
        {
            FindByte();
        }
        else if (marker.HasValue)
        {
            CountBytes(marker.Value);
        }
        else
        {
            SumWords(signed);
        }
    }

    private void Packed(byte opcode, int destination, int source) =>
        _bytes.AddRange([0x66, 0x0f, opcode, (byte)(0xc0 | destination << 3 | source)]);

    private void Combine(byte opcode)
    {
        Packed(opcode, 0, 1);
        Packed(opcode, 2, 3);
        Packed(opcode, 0, 2);
    }

    private void SumWords(bool signed)
    {
        if (!signed)
        {
            Packed(0xef, 4, 4); // pxor xmm4, xmm4
        }

        for (int i = 0; i < 4; i++)
        {
            if (signed)
            {
                Packed(0x6f, 4, i); // movdqa xmm4, xmmN
                _bytes.AddRange([0x66, 0x0f, 0x72, 0xe4, 31]); // psrad xmm4, 31
            }

            // Interleave each low and high pair with zeros or sign masks.
            Packed(0x6f, 5, i); // movdqa xmm5, xmmN
            Packed(0x62, i, 4); // punpckldq xmmN, xmm4
            Packed(0x6a, 5, 4); // punpckhdq xmm5, xmm4
            Packed(0xd4, i, 5); // paddq xmmN, xmm5
        }

        Combine(0xd4); // paddq
        _bytes.AddRange([0x66, 0x0f, 0x70, 0xc8, 0x4e]); // pshufd xmm1, xmm0, 0x4e
        Packed(0xd4, 0, 1);
        _bytes.AddRange([0x66, 0x49, 0x0f, 0x7e, 0xc1]); // movq r9, xmm0
    }

    private void FindByte()
    {
        _bytes.AddRange([0x66, 0x41, 0x0f, 0x6e, 0xe2]); // movd xmm4, r10d
        Packed(0x60, 4, 4); // punpcklbw xmm4, xmm4
        Packed(0x61, 4, 4); // punpcklwd xmm4, xmm4
        CompareBytes();
        // Collect the high bits of all 64 comparison bytes in RAX.
        _bytes.AddRange([0x66, 0x0f, 0xd7, 0xc0]); // pmovmskb eax, xmm0
        _bytes.AddRange([0x66, 0x0f, 0xd7, 0xc9]); // pmovmskb ecx, xmm1
        _bytes.AddRange([0x66, 0x0f, 0xd7, 0xd2]); // pmovmskb edx, xmm2
        _bytes.AddRange([0x66, 0x44, 0x0f, 0xd7, 0xcb]); // pmovmskb r9d, xmm3
        _bytes.AddRange([0xc1, 0xe1, 16, 0x09, 0xc8]); // shl ecx, 16 / or eax, ecx
        _bytes.AddRange([0x41, 0xc1, 0xe1, 16, 0x44, 0x09, 0xca]); // shl r9d, 16 / or edx, r9d
        _bytes.AddRange([0x48, 0xc1, 0xe2, 32, 0x48, 0x09, 0xd0]); // shl rdx, 32 / or rax, rdx
        _bytes.AddRange([0x4c, 0x0f, 0xbc, 0xc8]); // bsf r9, rax
        Immediate(false, Register.Rax, 64);
        _bytes.AddRange([0x4c, 0x0f, 0x44, 0xc8]); // cmovz r9, rax
    }

    private void CompareBytes()
    {
        _bytes.AddRange([0x66, 0x0f, 0x70, 0xe4, 0x00]); // pshufd xmm4, xmm4, 0
        for (int i = 0; i < 4; i++)
        {
            Packed(0x74, i, 4); // pcmpeqb xmmN, xmm4
        }
    }

    private void CountBytes(byte marker)
    {
        Immediate(false, Register.Rax, marker * 0x01010101u);
        _bytes.AddRange([0x66, 0x0f, 0x6e, 0xe0]); // movd xmm4, eax
        CompareBytes();

        Combine(0xfc); // paddb
        Packed(0xef, 4, 4); // pxor xmm4, xmm4
        Packed(0xef, 5, 5); // pxor xmm5, xmm5
        Packed(0xf8, 4, 0); // psubb xmm4, xmm0
        Packed(0xf6, 4, 5); // psadbw xmm4, xmm5
        _bytes.AddRange([0x66, 0x0f, 0x70, 0xc4, 0x4e]); // pshufd xmm0, xmm4, 0x4e
        Packed(0xd4, 0, 4);
        _bytes.AddRange([0x66, 0x41, 0x0f, 0x7e, 0xc1]); // movd r9d, xmm0
    }
}
