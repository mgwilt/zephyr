using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace Zephyr.Native.Arm64;

internal enum Condition : uint
{
    Equal = 0,
    NotEqual = 1,
    AboveOrEqual = 2,
    Below = 3,
    Above = 8,
    BelowOrEqual = 9,
    GreaterOrEqual = 10,
    Less = 11,
    Greater = 12,
    LessOrEqual = 13
}

/// <summary>Encoder for A64 leaf functions. Branch labels are local to one function.</summary>
internal sealed partial class Assembler
{
    internal const int Zero = 31;
    internal const int FixedRegisters = 17;
    internal const int Scratch = 30;

    private readonly bool _extendedRegisters;
    public Assembler(bool extendedRegisters = false) => _extendedRegisters = extendedRegisters;
    private int ZeroOperand => _extendedRegisters ? VirtualZero : Zero;

    private readonly List<uint> _words = [];
    private readonly Dictionary<int, int> _labels = [];
    private readonly Dictionary<int, int> _preserve = [];
    private readonly List<(int Offset, int Label, Condition? Test)> _branches = [];
    private bool _returnsPair;

    private static uint Wide(bool wide) => wide ? 0x80000000u : 0;
    private static uint Registers(int destination, int left, int right) =>
        (uint)((right << 16) | (left << 5) | destination);

    public void Add(bool wide, int destination, int left, int right) =>
        _words.Add(0x0B000000 | Wide(wide) | EncodeRegisters(destination, left, right));

    public void Subtract(bool wide, int destination, int left, int right) =>
        _words.Add(0x4B000000 | Wide(wide) | EncodeRegisters(destination, left, right));

    public void Multiply(bool wide, int destination, int left, int right) =>
        _words.Add(0x1B007C00 | Wide(wide) | EncodeRegisters(destination, left, right));

    public void Divide(bool wide, int destination, int left, int right, bool signed) =>
        _words.Add((signed ? 0x1AC00C00u : 0x1AC00800u) | Wide(wide) | EncodeRegisters(destination, left, right));

    public void And(bool wide, int destination, int left, int right) =>
        _words.Add(0x0A000000 | Wide(wide) | EncodeRegisters(destination, left, right));

    public void Or(bool wide, int destination, int left, int right) =>
        _words.Add(0x2A000000 | Wide(wide) | EncodeRegisters(destination, left, right));

    public void Not(bool wide, int destination, int source) =>
        _words.Add(0x2A200000 | Wide(wide) | EncodeRegisters(destination, ZeroOperand, source));

    public void Xor(bool wide, int destination, int left, int right) =>
        _words.Add(0x4A000000 | Wide(wide) | EncodeRegisters(destination, left, right));

    public void ShiftLeft(bool wide, int destination, int left, int right) =>
        _words.Add(0x1AC02000 | Wide(wide) | EncodeRegisters(destination, left, right));

    public void ShiftRight(bool wide, int destination, int left, int right, bool signed) =>
        _words.Add((signed ? 0x1AC02800u : 0x1AC02400u) | Wide(wide) | EncodeRegisters(destination, left, right));

    public void Compare(bool wide, int left, int right) =>
        _words.Add(0x6B000000 | Wide(wide) | EncodeRegisters(ZeroOperand, left, right));

    public void Set(int destination, Condition condition) =>
        _words.Add(0x1A9F07E0 | (((uint)condition ^ 1) << 12) | EncodeRegister(destination, 0));

    public void Select(bool wide, int destination, int yes, int no, Condition condition) =>
        _words.Add(0x1A800000 | Wide(wide) | ((uint)condition << 12) | EncodeRegisters(destination, yes, no));

    public void Move(bool wide, int destination, int source) => Or(wide, destination, ZeroOperand, source);

    // S scales the zero-extended Wm by the access size. A multi-byte
    // integer in a byte span uses a byte index, including odd offsets.
    public void Access(bool store, int width, bool signed, int value, int pointer, int index, bool byteIndex = false)
    {
        uint opcode = width switch
        {
            8 => 0x38204800u,
            16 => 0x78205800u,
            32 => 0xB8205800u,
            64 => 0xF8205800u,
            _ => throw new ArgumentOutOfRangeException(nameof(width))
        };
        if (!store)
        {
            opcode |= signed && width < 32 ? 0x00C00000u : 0x00400000u;
        }

        if (byteIndex)
        {
            opcode &= ~0x1000u;
        }

        _words.Add(opcode | EncodeRegisters(value, pointer, index));
    }

    public void Reverse(int width, int destination, int source)
    {
        uint opcode = width switch
        {
            16 => 0x5AC00400u, // rev16 Wd, Wn
            32 => 0x5AC00800u, // rev Wd, Wn
            64 => 0xDAC00C00u, // rev Xd, Xn
            _ => throw new ArgumentOutOfRangeException(nameof(width))
        };
        _words.Add(opcode | EncodeRegisters(destination, source, 0));
    }

    public void Extend(bool wide, int destination, int source, int width, bool signed)
    {
        uint opcode = signed ? 0x13000000u : 0x53000000u;
        _words.Add(opcode | (wide ? 0x80400000u : 0u) | ((uint)(width - 1) << 10) | EncodeRegisters(destination, source, 0));
    }

    public void Constant(bool wide, int destination, ulong bits)
    {
        bits = wide ? bits : (uint)bits;
        bool first = true;
        for (int half = 0; half < (wide ? 4 : 2); half++)
        {
            uint value = (ushort)(bits >> (16 * half));
            if (value == 0 && (!first || bits != 0))
            {
                continue;
            }

            uint opcode = first ? 0x52800000u : 0x72800000u;
            _words.Add(opcode | Wide(wide) | ((uint)half << 21) | (value << 5) | EncodeRegister(destination, 0));
            first = false;
        }
    }

    public void Label(int id, int preservedMask = 0)
    {
        _labels.Add(id, _words.Count);
        if (preservedMask != 0)
        {
            _preserve[_words.Count] = _preserve.GetValueOrDefault(_words.Count) | preservedMask;
        }
    }

    public void Branch(int label, Condition? condition = null)
    {
        _branches.Add((_words.Count, label, condition));
        _words.Add(0);
    }

    public void Return(bool pair = false)
    {
        _returnsPair |= pair;
        _words.Add(0xD65F03C0);
    }

    public ImmutableArray<uint> Finish()
    {
        if (_extensions != null)
        {
            CompactVirtualRegisters();
        }

        Optimize();
        return ResolveBranches();
    }

    private ImmutableArray<uint> ResolveBranches()
    {
        foreach ((int offset, int label, Condition? condition) in _branches)
        {
            int delta = _labels[label] - offset;
            uint instruction = condition == null
                ? BranchEncoding.Arm64Jump(delta)
                : BranchEncoding.Arm64Conditional(delta, (uint)condition);
            if (instruction == 0)
            {
                throw new InvalidOperationException("An A64 branch has an invalid displacement or condition.");
            }

            _words[offset] = instruction;
        }

        return _words.ToImmutableArray();
    }
}
