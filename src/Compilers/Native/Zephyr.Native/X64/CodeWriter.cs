using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace Zephyr.Native.X64;

internal enum Register
{
    Rax, Rcx, Rdx,
    Rsi = 6, Rdi, R8, R9, R10, R11
}

internal enum Condition
{
    Below = 2, AboveOrEqual, Equal, NotEqual, BelowOrEqual, Above,
    Less = 12, GreaterOrEqual, LessOrEqual, Greater
}

/// <summary>
/// Integer subset of the System V AMD64 ABI. All general registers used here
/// are caller-saved. Locals can occupy eight-byte slots in the leaf red zone.
/// </summary>
internal sealed partial class CodeWriter
{
    private readonly List<byte> _bytes = [];
    private readonly Dictionary<int, int> _labels = [];
    private readonly List<(int Site, int Label)> _branches = [];

    public void Label(int label) => _labels.Add(label, _bytes.Count);

    public void Branch(int label, Condition? test = null)
    {
        if (test is { } condition)
        {
            _bytes.Add(0x0f);
            _bytes.Add((byte)(0x80 + condition));
        }
        else
        {
            _bytes.Add(0xe9);
        }

        _branches.Add((_bytes.Count, label));
        _bytes.AddRange([0, 0, 0, 0]);
    }

    public ImmutableArray<byte> Finish()
    {
        byte[] bytes = _bytes.ToArray();
        foreach ((int site, int label) in _branches)
        {
            BranchEncoding.PatchX64(bytes, site, _labels[label]);
        }

        return ImmutableArray.Create(bytes);
    }

    private void Prefix(bool wide, Register reg = Register.Rax, Register rm = Register.Rax)
    {
        int rex = 0x40 | (wide ? 8 : 0) | ((int)reg >> 3) << 2 | ((int)rm >> 3);
        if (rex != 0x40)
        {
            _bytes.Add((byte)rex);
        }
    }

    private void Registers(bool wide, byte opcode, Register destination, Register source)
    {
        Prefix(wide, source, destination);
        _bytes.Add(opcode);
        _bytes.Add((byte)(0xc0 | ((int)source & 7) << 3 | ((int)destination & 7)));
    }

    public void Move(bool wide, Register destination, Register source)
    {
        // A write to a 32-bit register clears its upper half even for mov eax,eax.
        if (!wide || source != destination)
        {
            Registers(wide, 0x89, destination, source);
        }
    }

    public void Immediate(bool wide, Register destination, ulong value)
    {
        // A zero-extending mov r32,imm32 is sufficient whenever the high half vanishes.
        wide &= value > uint.MaxValue;
        Prefix(wide, rm: destination);
        _bytes.Add((byte)(0xb8 + ((int)destination & 7)));
        for (int offset = 0; offset < (wide ? 64 : 32); offset += 8)
        {
            _bytes.Add((byte)(value >> offset));
        }
    }

    public void Stack(bool store, Register register, int displacement, bool wide = true)
    {
        if (displacement % 8 != 0 || displacement is < -128 or > 16 or 0 || store && (!wide || displacement > 0))
        {
            throw new ArgumentOutOfRangeException(nameof(displacement));
        }

        Prefix(wide, register);
        _bytes.Add(store ? (byte)0x89 : (byte)0x8b);
        _bytes.Add((byte)(0x44 | ((int)register & 7) << 3));
        _bytes.Add(0x24); // [rsp + disp8]
        _bytes.Add(unchecked((byte)displacement));
    }

    public void Add(bool wide) => Registers(wide, 0x01, Register.Rax, Register.Rcx);
    public void Subtract(bool wide) => Registers(wide, 0x29, Register.Rax, Register.Rcx);
    public void And(bool wide) => Registers(wide, 0x21, Register.Rax, Register.Rcx);
    public void Or(bool wide) => Registers(wide, 0x09, Register.Rax, Register.Rcx);
    public void Xor(bool wide) => Registers(wide, 0x31, Register.Rax, Register.Rcx);
    public void Compare(bool wide) => Registers(wide, 0x39, Register.Rax, Register.Rcx);

    public void ComplementRight(bool wide)
    {
        Prefix(wide);
        _bytes.AddRange([0xf7, 0xd1]); // not (r/e)cx
    }

    public void Multiply(bool wide)
    {
        Prefix(wide);
        _bytes.AddRange([0x0f, 0xaf, 0xc1]); // imul (r/e)ax, (r/e)cx
    }

    public void Divide(bool wide, bool signed)
    {
        if (signed)
        {
            Prefix(wide);
            _bytes.Add(0x99); // cdq or cqo
        }
        else
        {
            Registers(false, 0x31, Register.Rdx, Register.Rdx);
        }

        Prefix(wide);
        _bytes.Add(0xf7);
        _bytes.Add(signed ? (byte)0xf9 : (byte)0xf1);
    }

    public void Shift(bool wide, bool left, bool signed)
    {
        Prefix(wide);
        _bytes.Add(0xd3);
        _bytes.Add((byte)(left ? 0xe0 : signed ? 0xf8 : 0xe8));
    }

    public void Extend(bool wide, uint width, bool signed)
    {
        if (width == 32)
        {
            if (wide && signed)
            {
                _bytes.AddRange([0x48, 0x63, 0xc0]);
            }
            else
            {
                Move(false, Register.Rax, Register.Rax);
            }

            return;
        }

        Prefix(wide);
        _bytes.Add(0x0f);
        _bytes.Add(ExtensionOpcode(width, signed));
        _bytes.Add(0xc0);
    }

    private static byte ExtensionOpcode(uint width, bool signed) => width switch
    {
        8 => (byte)(signed ? 0xbe : 0xb6),
        16 => (byte)(signed ? 0xbf : 0xb7),
        _ => throw new ArgumentOutOfRangeException(nameof(width))
    };

    public void Set(Condition test)
    {
        Immediate(false, Register.Rax, 0);
        _bytes.AddRange([0x0f, (byte)(0x90 + test), 0xc0]);
    }

    public void Select(bool wide, Condition test)
    {
        Prefix(wide);
        _bytes.AddRange([0x0f, (byte)(0x40 + test), 0xc1]);
    }

    public void Broadcast(byte value)
    {
        Immediate(false, Register.Rax, value * 0x01010101u);
        _bytes.AddRange([0x66, 0x0f, 0x6e, 0xc0]); // movd xmm0, eax
        _bytes.AddRange([0x66, 0x0f, 0x70, 0xc0, 0x00]); // pshufd xmm0, xmm0, 0
    }

    // SSE2 MOVDQU between xmm0 and the unscaled byte address [rdx+rcx].
    public void VectorAccess(bool store) =>
        _bytes.AddRange([0xf3, 0x0f, store ? (byte)0x7f : (byte)0x6f, 0x04, 0x0a]);

    public void Reverse(uint width)
    {
        if (width == 16)
        {
            _bytes.AddRange([0x86, 0xc4]); // xchg al, ah
            return;
        }

        Prefix(width == 64);
        _bytes.AddRange([0x0f, 0xc8]); // bswap eax or rax
    }

    // The effective address is rdx + rcx * scale. Data passes through rax.
    public void Access(bool store, uint width, bool signed, bool byteIndex)
    {
        if (store && width == 16)
        {
            _bytes.Add(0x66);
        }

        Prefix(width == 64);
        if (store)
        {
            _bytes.Add((byte)(width == 8 ? 0x88 : 0x89));
        }
        else if (width < 32)
        {
            _bytes.Add(0x0f);
            _bytes.Add(ExtensionOpcode(width, signed));
        }
        else
        {
            _bytes.Add(0x8b);
        }

        _bytes.Add(0x04);
        _bytes.Add((byteIndex ? 8u : width) switch
        {
            8 => 0x0a,
            16 => 0x4a,
            32 => 0x8a,
            64 => 0xca,
            _ => throw new ArgumentOutOfRangeException(nameof(width))
        });
    }

    public void Return() => _bytes.Add(0xc3);
}
