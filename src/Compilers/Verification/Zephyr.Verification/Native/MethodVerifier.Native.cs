using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Metadata;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    // Each target specifies where the ABI places arguments and where a loop
    // preserves its live values. Scratch registers start unconstrained.
    private sealed record NativeLayout(int Capacity, int[] Arguments, int[] LiveSlots, int SecondResult);

    private readonly record struct NativeControl(int Offset, bool Returns = false,
        int? Target = null, int? Condition = null, int WrittenSlot = NotScalar, ulong Inputs = 0);

    private sealed class Machine(State state, BitVecExpr[] registers)
    {
        public State State { get; } = state;
        public BitVecExpr[] Registers { get; } = registers;
        public int Pc { get; set; }
        public LoopMapping? Loop { get; init; }
        public (BitVecExpr Left, BitVecExpr Right)? Comparison { get; set; }
        public bool HasScalarAccess { get; set; }
        public byte? FillByte { get; set; }
        public Reduction? Reduced { get; set; }
        public ByteSearch? Search { get; set; }
        public List<VectorAccess>? VectorAccesses { get; set; }
        public List<ElementTransfer>? Transfers { get; init; }

        public Machine Fork(int pc, BoolExpr condition) => new(State.Fork(condition), [.. Registers])
        {
            Pc = pc,
            Loop = Loop,
            Comparison = Comparison,
            HasScalarAccess = HasScalarAccess,
            FillByte = FillByte,
            Reduced = Reduced,
            Search = Search,
            VectorAccesses = VectorAccesses == null ? null : [.. VectorAccesses]
        };
    }

    private void VerifyNative(NativeControl[] instructions, NativeLayout layout,
        Action<Machine, int> execute, Func<Machine, int, BoolExpr> test)
    {
        State entry = _entry.Fork();
        InitializeNativeBuffers(entry);
        Dictionary<int, LoopMapping[]> loops = MatchNativeLoops(instructions);
        var initial = new Machine(entry, NativeRegisters(entry, layout));
        ExploreNative(instructions, layout, initial, loops, execute, test);
        foreach (LoopMapping loop in loops.Values.SelectMany(group => group))
        {
            State head = loop.Source.Head.Fork();
            ConstrainNativeBuffers(head);
            var iteration = new Machine(head, NativeRegisters(head, layout, loop.Locals)) { Pc = loop.Guard, Loop = loop };
            ExploreNative(instructions, layout, iteration, loops, execute, test);
        }
    }

    private void ExploreNative(NativeControl[] instructions, NativeLayout layout, Machine initial,
        Dictionary<int, LoopMapping[]> loops, Action<Machine, int> execute, Func<Machine, int, BoolExpr> test)
    {
        var work = new Stack<Machine>();
        work.Push(initial);
        bool first = true;
        while (work.TryPop(out Machine? machine))
        {
            while (true)
            {
                _cancellation.ThrowIfCancellationRequested();
                int pc = machine.Pc;
                if (!first && loops.TryGetValue(pc, out LoopMapping[]? choices))
                {
                    MatchNativeState(machine, choices, layout, instructions[pc].Offset);
                    break;
                }

                first = false;
                if (_bulkLoops.TryGetValue(pc, out int branch))
                {
                    CheckBulkLoop(machine, instructions, branch, execute, test);
                    continue;
                }

                if ((uint)pc >= instructions.Length)
                {
                    throw NativeFailure("Execution falls off the end of the function.");
                }

                NativeControl instruction = instructions[pc];
                if (instruction.Returns)
                {
                    CheckNativeExit(machine, layout, instruction.Offset);
                    break;
                }

                machine.Pc++;
                if (instruction.Target is not { } target)
                {
                    execute(machine, pc);
                }
                else if (instruction.Condition is { } condition)
                {
                    CountPath(_method.Location);
                    BoolExpr guard = test(machine, condition);
                    work.Push(machine.Fork(target, guard));
                    Assume(machine.State, Z.MkNot(guard));
                }
                else
                {
                    machine.Pc = target;
                }
            }
        }
    }

    private void CheckNativeExit(Machine machine, NativeLayout layout, int byteOffset)
    {
        if (machine.Search != null)
        {
            CheckSearchExit(machine, byteOffset);
            return;
        }

        if (machine.VectorAccesses != null || machine.Reduced != null)
        {
            throw NativeFailure("A vector block must return to its loop guard.");
        }

        Value? result = null;
        if (CilImage.ParameterType(_method.Symbol.ReturnType) is { IsTuple: true })
        {
            result = ReadNativeTuple(machine, layout);
        }
        else if (!_method.Symbol.ReturnsVoid)
        {
            SignatureTypeCode type = CilImage.TypeCode(_method.Symbol.ReturnType);
            BitVecExpr bits = _numbers.Resize(machine.Registers[0], false, StackWidth(type));
            result = FromStack(bits, type);
            _prover.Prove(machine.State, Z.MkEq(bits, PushValue(result.Value)), "ZPH5002",
                "The return value is not correctly extended for the ABI.", _method.Location);
        }

        result = CompareReturn(machine.State, result, "ZPH5002",
            $"{_prover.Layer} code at byte offset {byteOffset} can produce a different result or memory from C#.",
            "Do not use this object. Report the discrepancy with the source and input witness.");
        CheckExit(machine.State, result, _method.Location, fromCil: true);
    }

    private VerificationFailure NativeFailure(string message) =>
        new("ZPH5001", message, _method.Location, "Native validation accepts only modeled leaf instructions and ABI locations.");
}
