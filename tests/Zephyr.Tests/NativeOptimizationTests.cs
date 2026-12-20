using System;
using System.IO;
using System.Linq;
using Zephyr.Native.Arm64;
using Zephyr.Verification;
using static Zephyr.Verification.Arm64Operation;

namespace Zephyr.Tests;

public sealed class NativeOptimizationTests
{
    private static Arm64Instruction[] Decode(Assembler assembler) =>
        Arm64Instruction.DecodeBody(assembler.Finish().AsSpan(), allowLoop: true);

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(4095, true)]
    [InlineData(4096, false)]
    [InlineData(65535, false)]
    [InlineData(65536, false)]
    [InlineData(65537, false)]
    public void FoldsOnlyRepresentableUnshiftedImmediates(int literal, bool folded)
    {
        foreach (bool wide in new[] { false, true })
        {
            var code = new Assembler();
            code.Constant(wide, 4, (uint)literal);
            code.Add(wide, 1, 0, 4);
            code.Subtract(wide, 2, 1, 4);
            code.Compare(wide, 2, 4);
            code.Set(0, Condition.Equal);
            code.Return();

            Arm64Instruction[] ops = Decode(code);
            Assert.Contains(ops, op => op.Operation == (folded ? AddImmediate : Add));
            Assert.Contains(ops, op => op.Operation == (folded ? SubtractImmediate : Subtract));
            Assert.Contains(ops, op => op.Operation == (folded ? CompareImmediate : Compare));
            if (folded)
            {
                Assert.Equal(5, ops.Length);
                Assert.All(ops.Take(3), op =>
                {
                    Assert.Equal((uint)literal, op.SmallImmediate);
                    Assert.Equal(wide ? 64u : 32u, op.Width);
                });
            }
        }
    }

    [Fact]
    public void AJoinDoesNotAssumeTheLastPredecessorsConstant()
    {
        var code = new Assembler();
        code.Compare(false, 0, 1);
        code.Branch(1, Condition.Equal);
        code.Constant(false, 3, 5);
        code.Branch(2);
        code.Label(1);
        code.Constant(false, 3, 7);
        code.Label(2);
        code.Add(false, 0, 0, 3);
        code.Return();

        Arm64Instruction[] ops = Decode(code);
        Assert.Equal(Add, ops[^2].Operation);
        Assert.Equal(3, ops[^2].Right);
        Assert.Equal([5UL, 7UL], ops.Where(op => op.Operation == MoveZero).Select(op => op.Immediate));
    }

    [Theory]
    [InlineData(0x110007E0u)] // add w0, wsp, #1
    [InlineData(0x9100041Fu)] // add sp, x0, #1
    [InlineData(0x710007FFu)] // cmp wsp, #1
    [InlineData(0xD1400400u)] // sub x0, x0, #1, lsl #12
    [InlineData(0x91000640u)] // add x0, x18, #1
    public void RejectsStackPointerShiftedAndReservedForms(uint word) =>
        Assert.Throws<InvalidDataException>(() => Arm64Instruction.Decode(word, 0, 1));

    [Fact]
    public void AZeroOperandDoesNotBecomeTheStackPointer()
    {
        var code = new Assembler();
        code.Constant(false, 1, 1);
        code.Subtract(false, 0, Assembler.Zero, 1);
        code.Return();
        Arm64Instruction[] ops = Decode(code);
        Assert.Equal(Subtract, ops[^2].Operation);
        Assert.Equal(Assembler.Zero, ops[^2].Left);
    }

    [Theory]
    [InlineData(8, false, false)]
    [InlineData(8, true, true)]
    [InlineData(16, false, false)]
    [InlineData(16, true, false)]
    public void PreservesTheSignBitWhenItCanBeSet(int bits, bool signed, bool required)
    {
        var code = new Assembler();
        code.Access(false, 8, false, 4, 0, 1);
        code.Extend(false, 4, 4, bits, signed);
        code.Move(false, 0, 4);
        code.Return();
        Arm64Instruction[] ops = Decode(code);
        Assert.Equal(required, ops.Any(op => op.Operation is SignExtend or ZeroExtend));
        Assert.Contains(ops, op => op.Operation == Load);
        Assert.Contains(ops, op => op.Destination == 0 && op.Operation != Return);
    }

    [Fact]
    public void CoalescingLeavesALiveTemporaryIntact()
    {
        var code = new Assembler();
        code.Add(false, 4, 0, 1);
        code.Move(false, 0, 4);
        code.Compare(false, 4, 0);
        code.Set(0, Condition.Equal);
        code.Return();
        Arm64Instruction[] ops = Decode(code);
        Assert.Equal(4, ops[0].Destination);
        Assert.Equal(4, ops[1].Left);
        Assert.Equal(4, ops[1].Right);
    }

    [Fact]
    public void AllocatorDoesNotRewriteImmediateBitsAsTemporaryRegisters()
    {
        var code = new Assembler();
        code.Constant(false, 17, 31 * 64 - 1);
        code.Add(false, 19, 0, 17);
        code.Add(false, 0, 19, 1);
        code.Return();
        Arm64Instruction[] ops = Decode(code);
        Assert.Equal(AddImmediate, ops[0].Operation);
        Assert.Equal(1983u, ops[0].SmallImmediate);
        Assert.Equal(ops[0].Destination, ops[1].Left);
        Assert.NotEqual(1, ops[0].Destination);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BranchesUseTheOriginalComparisonWhenAFlagHasNoOtherUses(bool positive)
    {
        var code = new Assembler();
        code.Compare(false, 0, 1);
        code.Set(2, Condition.Greater);
        code.Compare(false, 2, Assembler.Zero);
        code.Branch(1, positive ? Condition.NotEqual : Condition.Equal);
        code.Constant(false, 0, 3);
        code.Return();
        code.Label(1);
        code.Constant(false, 0, 4);
        code.Return();
        Arm64Instruction[] ops = Decode(code);
        Assert.DoesNotContain(ops, op => op.Operation == Set);
        Assert.Single(ops, op => op.Operation == Compare);
        Arm64Instruction branch = Assert.Single(ops, op => op.Operation == BranchConditional);
        Assert.Equal(positive ? (int)Condition.Greater : (int)Condition.LessOrEqual, branch.Test);
    }

    [Fact]
    public void ANewComparisonInvalidatesThePreviousFlags()
    {
        var code = new Assembler();
        code.Compare(false, 0, 1);
        code.Set(2, Condition.Greater);
        code.Compare(false, 0, Assembler.Zero);
        code.Set(0, Condition.Equal);
        code.Compare(false, 2, Assembler.Zero);
        code.Branch(1, Condition.NotEqual);
        code.Constant(false, 0, 5);
        code.Label(1);
        code.Return();
        Arm64Instruction[] ops = Decode(code);
        Assert.Equal(3, ops.Count(op => op.Operation == Compare));
        Assert.Equal(2, ops.Count(op => op.Operation == Set));
        Assert.Equal(2, ops.Last(op => op.Operation == Compare).Left);
    }

    [Fact]
    public void KnownBooleanJoinEliminatesTheSecondTest()
    {
        var code = new Assembler();
        code.Compare(false, 0, 1);
        code.Branch(1, Condition.Less);
        code.Constant(false, 5, 1);
        code.Branch(2);
        code.Label(1);
        code.Constant(false, 5, 0);
        code.Label(2);
        code.Extend(false, 6, 5, 8, false);
        code.Compare(false, 6, Assembler.Zero);
        code.Branch(3, Condition.Equal);
        code.Constant(false, 0, 13);
        code.Return();
        code.Label(3);
        code.Constant(false, 0, 42);
        code.Return();
        Arm64Instruction[] ops = Decode(code);
        Assert.Single(ops, op => op.Operation == BranchConditional);
        Assert.Single(ops, op => op.Operation == Compare);
        Assert.Equal([13UL, 42UL], ops.Where(op => op.Operation == MoveZero).Select(op => op.Immediate));
        Assert.Equal(42UL, ops[1 + ops[1].Displacement].Immediate);
    }

    [Fact]
    public void SaveOnlyRegistersObservedAtTheLoopGuardOrReadLater()
    {
        var code = new Assembler();
        code.Constant(false, 3, 1);
        code.Constant(false, 4, 2);
        code.Constant(false, 5, 3);
        code.Label(1, preservedMask: 1 << 4);
        code.Move(false, 0, 5);
        code.Return();
        Arm64Instruction[] ops = Decode(code);
        Assert.DoesNotContain(ops, op => op.Operation == MoveZero && op.Immediate == 1);
        Assert.Contains(ops, op => op.Operation == MoveZero && op.Destination == 4 && op.Immediate == 2);
        Assert.Contains(ops, op => op.Operation == MoveZero && op.Immediate == 3);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AParallelAssignmentMayNeedTheOldDestination(bool swap)
    {
        var code = new Assembler();
        code.Add(false, 8, 0, 3);
        code.Subtract(false, 1, swap ? 0 : 1, 3);
        code.Move(false, 0, 8);
        code.Return(pair: true);
        Arm64Instruction[] ops = Decode(code);
        Assert.Equal(swap ? 8 : 0, ops[0].Destination);
        Assert.Equal(swap ? 4 : 3, ops.Length);
        Assert.Equal(swap ? 0 : 1, ops[1].Left);
    }

    [Fact]
    public void ConstantOnTheFallthroughPathCannotOverrideTheTakenEdge()
    {
        var code = new Assembler();
        code.Constant(false, 3, 1);
        code.Compare(false, 0, 1);
        code.Branch(1, Condition.Equal);
        code.Add(false, 0, 1, 3);
        code.Constant(false, 3, 2);
        code.Label(1);
        code.Add(false, 0, 0, 3);
        code.Return();
        Arm64Instruction[] ops = Decode(code);
        Assert.Contains(ops, op => op.Operation == AddImmediate && op.SmallImmediate == 1);
        Assert.Equal(Add, ops[^2].Operation);
        Assert.Equal(3, ops[^2].Right);
    }
}
