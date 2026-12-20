using System;
using System.Linq;
using Zephyr.Native;
using Zephyr.Native.Arm64;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class VirtualRegisterTests : VerificationTest
{
    [Theory]
    [InlineData(30)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(94)]
    [InlineData(123)]
    public void HighRegistersDoNotAliasScratchOrZero(int first)
    {
        // The live ranges and instruction operands are identical, including
        // one long constant, an address and two branch edges.
        static uint[] Emit(int slot)
        {
            var code = new Assembler(extendedRegisters: true);
            code.Constant(true, slot, 0x0000_FFFF_ABCD_0001);
            code.Add(true, slot + 1, 0, slot);
            code.Extend(false, slot + 2, 1, 8, false);
            code.Compare(false, slot + 2, Assembler.VirtualZero);
            code.Branch(1, Condition.Equal);
            code.Subtract(true, Assembler.VirtualScratch, slot + 1, 2);
            code.Access(true, 64, false, Assembler.VirtualScratch, 3, slot + 2);
            code.Label(1);
            code.Move(true, 0, slot + 1);
            code.Return();
            return code.Finish().ToArray();
        }

        Assert.Equal(Emit(30), Emit(first));
    }

    [Fact]
    public void WideLivenessIncludesLoopBackEdgesAndPreservedSlots()
    {
        var code = new Assembler(extendedRegisters: true);
        code.Constant(false, 4, 7);
        code.Constant(false, 100, 0);
        code.Constant(false, 112, 1);
        code.Label(1, preservedMask: 1 << 4);
        code.Add(false, 100, 100, 112);
        code.Compare(false, 100, 0);
        code.Branch(1, Condition.Below);
        code.Move(false, 0, 100);
        code.Return();
        var ops = Arm64Instruction.DecodeBody(code.Finish().AsSpan(), allowLoop: true);
        Assert.Contains(ops, op => op is { Operation: Arm64Operation.MoveZero, Destination: 4, Immediate: 7 });
        var loop = Assert.Single(ops, op => op.Operation == Arm64Operation.BranchConditional);
        Assert.True(loop.Displacement < 0);
        var add = Assert.Single(ops, op => op.Operation == Arm64Operation.Add);
        Assert.NotEqual(add.Left, add.Right);
        Assert.Equal(add.Left, add.Destination);
    }

    [Theory]
    [InlineData(NativeTarget.LinuxX64)]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.MacOSArm64)]
    public void NestedEightArgumentCallsCanUseMoreThanSixtyFourSlots(NativeTarget target)
    {
        string source = Chain(9);
        var verified = Pass(source, dialect: true, new() { NativeTarget = target });
        Assert.Equal(10, verified.NativeObject!.Symbols.Length);
        Assert.Contains(verified.Methods[^1].Obligations, o => o.Layer == "expanded-source");
    }

    [Fact]
    public void ExcessiveLogicalDepthIsAnExplicitDiagnostic()
    {
        var result = Check(Chain(16), dialect: true, new() { NativeTarget = NativeTarget.LinuxArm64 });
        Assert.Contains(result.Diagnostics, d => d.Code == "ZPH5001" && d.Message.Contains("virtual registers", StringComparison.Ordinal));
        Assert.Null(result.NativeObject);
    }

    [Fact]
    public void RejectsMoreThanThirtySimultaneouslyLiveValues()
    {
        var code = new Assembler(extendedRegisters: true);
        for (int i = 0; i < 31; i++)
        {
            code.Constant(false, 32 + i, (uint)i);
        }

        for (int i = 1; i < 31; i++)
        {
            code.Add(false, 32, 32, 32 + i);
        }

        code.Move(false, 0, 32);
        code.Return();
        Assert.Throws<InvalidOperationException>(() => code.Finish());
    }

    private static string Chain(int levels) =>
        string.Join(Environment.NewLine, Enumerable.Range(0, levels + 1).Select(i =>
            "[Total, Pure, NoAlloc] static verified int Step" + i +
            "(int a, int b, int c, int d, int e, int f, int g, int h) => " +
            (i == 0 ? "a + b + c + d + e + f + g + h;" : $"Step{i - 1}(h, g, f, e, d, c, b, a);")));
}
