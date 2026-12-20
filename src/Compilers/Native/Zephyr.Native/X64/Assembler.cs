using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using static Zephyr.Native.X64.Register;

namespace Zephyr.Native.X64;

/// <summary>
/// Eliminates redundant transfers inside a basic block. Operand identities
/// are local to the block and never used by machine-code verification.
/// </summary>
internal sealed class Assembler
{
    private const ulong Accumulator = 1UL << (int)Rax;
    private const ulong Counter = 1UL << (int)Rcx;
    private const ulong Data = 1UL << (int)Rdx;
    private const ulong Preserved = ~(Accumulator | Counter | Data);

    private readonly CodeWriter _writer = new();
    private readonly List<Step> _block = [];
    private readonly Content[] _locations = new Content[34];
    private int _nextIdentity;

    private readonly record struct Step(ulong Inputs, ulong Outputs, Action<CodeWriter> Write,
        bool Transfer = false, bool FullCopy = false);

    // A 32-bit move clears the high half. The original and narrowed value
    // still have identical low halves. Constants use a common identity (0).
    private readonly record struct Content(int Identity, bool Narrow, ulong Bits = 0)
    {
        public Content Low => new(Identity, true, (uint)Bits);
        public static Content Constant(ulong bits) => new(0, bits <= uint.MaxValue, bits);
    }

    public Assembler() => ForgetCopies();

    private void ForgetCopies()
    {
        for (int i = 0; i < _locations.Length; i++)
        {
            _locations[i] = new Content(++_nextIdentity, false);
        }
    }

    public void Label(int label)
    {
        Flush(Preserved);
        _writer.Label(label);
    }

    public void Branch(int label, Condition? test = null)
    {
        Flush(Preserved);
        _writer.Branch(label, test);
    }

    public void Return(bool hasResult, bool pair = false)
    {
        Flush(pair ? Accumulator | Data : hasResult ? Accumulator : 0);
        _writer.Return();
    }

    public ImmutableArray<byte> Finish()
    {
        Flush(Preserved);
        return _writer.Finish();
    }

    // At a branch or join all non-scratch locations may be live, including
    // those needed by loop invariants. Results use rax and optionally rdx.
    private void Flush(ulong live)
    {
        if (_block.Count == 0)
        {
            return;
        }

        RemoveDeadTransfers(live);
        // Eliminating intermediate copies often exposes a spill immediately
        // followed by its own reload. The reload is redundant and the spill
        // itself may become dead. A 32-bit move is not a full copy.
        Step previous = default;
        for (int i = 0; i < _block.Count; i++)
        {
            Step step = _block[i];
            if (previous.FullCopy && step.FullCopy &&
                previous.Inputs == step.Outputs && previous.Outputs == step.Inputs)
            {
                _block[i] = default;
            }
            else
            {
                previous = step;
            }
        }

        RemoveDeadTransfers(live);
        foreach (Step step in _block)
        {
            step.Write(_writer);
        }

        _block.Clear();
        ForgetCopies();
    }

    private void RemoveDeadTransfers(ulong live)
    {
        for (int i = _block.Count - 1; i >= 0; i--)
        {
            Step step = _block[i];
            if (step.Transfer && (step.Outputs & live) == 0)
            {
                _block[i] = default;
                continue;
            }

            live = RegisterRules.LiveBefore(live, step.Inputs, step.Outputs);
        }

        _block.RemoveAll(static step => step.Write == null);
    }

    public void Stack(bool store, Register register, int displacement)
    {
        int slot = RegisterRules.X64Slot(displacement);
        if (store)
        {
            Transfer(true, slot, (int)register);
        }
        else
        {
            Transfer(true, (int)register, slot);
        }
    }

    public void Move(bool wide, Register destination, Register source) =>
        Transfer(wide, (int)destination, (int)source);

    private void Transfer(bool wide, int destination, int source)
    {
        Content value = wide ? _locations[source] : _locations[source].Low;
        if (_locations[destination] == value)
        {
            return;
        }

        if (destination < 16)
        {
            if (value.Identity == 0)
            {
                Immediate(wide, (Register)destination, value.Bits);
                return;
            }

            // Prefer an equivalent register to a spill load, including
            // zero-extending copies directly from incoming arguments.
            for (int i = 0; i < 12; i++)
            {
                if (_locations[i] == value || value.Narrow && _locations[i].Low == value)
                {
                    wide = !value.Narrow;
                    source = i;
                    break;
                }
            }

            if (source >= 16)
            {
                for (int i = 32; i < _locations.Length; i++)
                {
                    if (_locations[i] == value || value.Narrow && _locations[i].Low == value)
                    {
                        wide = !value.Narrow;
                        source = i;
                        break;
                    }
                }
            }
        }

        _locations[destination] = value;
        _block.Add(new Step(1UL << source, 1UL << destination, writer =>
        {
            if (destination >= 16)
            {
                writer.Stack(true, (Register)source, RegisterRules.X64Displacement(destination));
            }
            else if (source >= 16)
            {
                writer.Stack(false, (Register)destination, RegisterRules.X64Displacement(source), wide);
            }
            else
            {
                writer.Move(wide, (Register)destination, (Register)source);
            }
        }, Transfer: true, FullCopy: wide));
    }

    public void Immediate(bool wide, Register destination, ulong value)
    {
        Content literal = Content.Constant(wide ? value : (uint)value);
        if (_locations[(int)destination] != literal)
        {
            _locations[(int)destination] = literal;
            _block.Add(new Step(0, 1UL << (int)destination, writer => writer.Immediate(wide, destination, value), Transfer: true));
        }
    }

    private void Binary(bool wide, Action<CodeWriter> write)
    {
        _locations[(int)Rax] = new Content(++_nextIdentity, !wide);
        _block.Add(new Step(Accumulator | Counter, Accumulator, write));
    }

    public void Add(bool wide) => Binary(wide, writer => writer.Add(wide));
    public void Subtract(bool wide) => Binary(wide, writer => writer.Subtract(wide));
    public void Multiply(bool wide) => Binary(wide, writer => writer.Multiply(wide));
    public void And(bool wide) => Binary(wide, writer => writer.And(wide));
    public void Or(bool wide) => Binary(wide, writer => writer.Or(wide));
    public void Xor(bool wide) => Binary(wide, writer => writer.Xor(wide));
    public void Shift(bool wide, bool left, bool signed) => Binary(wide, writer => writer.Shift(wide, left, signed));
    public void Select(bool wide, Condition test) => Binary(wide, writer => writer.Select(wide, test));

    public void Compare(bool wide) => _block.Add(new Step(Accumulator | Counter, 0, writer => writer.Compare(wide)));

    public void Divide(bool wide, bool signed)
    {
        _locations[(int)Rax] = new Content(++_nextIdentity, !wide);
        _locations[(int)Rdx] = new Content(++_nextIdentity, !wide);
        _block.Add(new Step(Accumulator | Counter, Accumulator | Data, writer => writer.Divide(wide, signed)));
    }

    public void ComplementRight(bool wide)
    {
        _locations[(int)Rcx] = new Content(++_nextIdentity, !wide);
        _block.Add(new Step(Counter, Counter, writer => writer.ComplementRight(wide)));
    }

    public void Extend(bool wide, uint width, bool signed)
    {
        if (width == 32 && !(wide && signed))
        {
            Move(false, Rax, Rax);
            return;
        }

        _locations[(int)Rax] = new Content(++_nextIdentity, !wide || !signed);
        _block.Add(new Step(Accumulator, Accumulator, writer => writer.Extend(wide, width, signed)));
    }

    public void Set(Condition test)
    {
        _locations[(int)Rax] = new Content(++_nextIdentity, true);
        _block.Add(new Step(0, Accumulator, writer => writer.Set(test)));
    }

    public void Broadcast(byte value)
    {
        _locations[(int)Rax] = Content.Constant(value * 0x01010101u);
        _block.Add(new Step(0, Accumulator, writer => writer.Broadcast(value)));
    }

    public void VectorAccess(bool store) =>
        _block.Add(new Step(Data | Counter, 0, writer => writer.VectorAccess(store)));

    public void Reduce(bool signed, byte? marker, bool search)
    {
        ulong inputs = 1UL << (int)Rdi | 1UL << (int)R11 | (search ? 1UL << (int)R10 : 0);
        ulong outputs = Accumulator | Data | 1UL << (int)R9;
        if (search)
        {
            outputs |= Counter;
            _locations[(int)Rcx] = new Content(++_nextIdentity, true);
        }
        _locations[(int)Rax] = new Content(++_nextIdentity, true);
        _locations[(int)Rdx] = new Content(++_nextIdentity, false);
        _locations[(int)R9] = new Content(++_nextIdentity, marker.HasValue || search);
        _block.Add(new Step(inputs, outputs, writer => writer.Reduce(signed, marker, search)));
    }

    public void Reverse(uint width)
    {
        _locations[(int)Rax] = new Content(++_nextIdentity, width == 32);
        _block.Add(new Step(Accumulator, Accumulator, writer => writer.Reverse(width)));
    }

    public void Access(bool store, uint width, bool signed, bool byteIndex)
    {
        if (!store)
        {
            _locations[(int)Rax] = new Content(++_nextIdentity, width < 64);
        }

        _block.Add(new Step(Data | Counter | (store ? Accumulator : 0), store ? 0 : Accumulator,
            writer => writer.Access(store, width, signed, byteIndex)));
    }
}
