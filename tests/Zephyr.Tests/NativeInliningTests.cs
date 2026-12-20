using System.Linq;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class NativeInliningTests : VerificationTest
{
    private static readonly NativeTarget[] s_targets = [NativeTarget.LinuxArm64, NativeTarget.LinuxX64];

    [Fact]
    public void CallerMustProveItsContractBeforeExpansion()
    {
        const string Methods = """
            [Total, Pure, NoAlloc]
            static verified int Choose(bool flag)
                ensures result == 0 || result == 1;
                => 1;
            [Total, Pure, NoAlloc]
            static verified int Proxy(bool flag)
                ensures result == 1;
                => Choose(flag);
            """;
        foreach (NativeTarget target in s_targets)
        {
            VerificationResult result = Check(Methods, dialect: true, new() { NativeTarget = target });
            Assert.Equal("ZPH2001", Assert.Single(result.Diagnostics).Code);
            Assert.Null(result.NativeObject);
            const string Weaker = "ensures result >= 0;";
            var expanded = Pass(Methods.Replace("ensures result == 1;", Weaker), dialect: true, new() { NativeTarget = target });
            MethodVerification proxy = expanded.Methods[1];
            Assert.Contains(proxy.Obligations, o => o.Layer == "expanded-source" && o.Kind == "ZPH5002");
            Assert.Contains(proxy.Obligations, o => o.Layer == "source" && o.Kind == "ZPH2001");
            Assert.Contains(proxy.Obligations, o => o.Layer == "cil" && o.Kind == "ZPH4002");
        }
    }

    [Fact]
    public void NestedCallsLeaveEarlierOperandsLiveAndPreserveSignedResults()
    {
        const string Code = """
            [Total, Pure, NoAlloc]
            static verified sbyte Select(sbyte a, sbyte b)
            {
                if (a > b) return b;
                return a;
            }
            [Total, Pure, NoAlloc]
            static verified long Diff(long x, sbyte a, sbyte b)
                => x - Select(a, b);
            [Total, Pure, NoAlloc]
            static verified long Sum(long x, sbyte a, sbyte b)
                => 2L + Diff(x, a, b) + Diff(x, b, a);
            """;
        foreach (NativeTarget target in s_targets)
        {
            VerificationResult result = Pass(Code, dialect: true, new() { NativeTarget = target });
            Assert.Equal(3, result.NativeObject!.Symbols.Length);
            Assert.Equal(2, result.Methods.Last().Obligations.Count(o => o.Layer == "expanded-source" &&
                o.Description.Contains("expanded return") && o.Description.Contains(".Diff(")));
        }
    }

    [Fact]
    public void ModelsAndHelpersCanIndexSlicesPassedInDifferentPositions()
    {
        const string Code = """
            static model int First(ReadOnlySpan<int> values)
                requires values.Length > 0;
                => values[0];
            [Total, Pure, NoAlloc]
            static verified int At(int offset, ReadOnlySpan<int> data)
                requires offset >= 0 && offset < data.Length;
                ensures result == data[offset];
                => First(data[offset..]);
            [Total, Pure, NoAlloc]
            static verified int Outer(Span<int> data, int offset)
                requires offset > 0 && offset < data.Length;
                ensures result == data[offset] + data[0];
                => At(offset - 1, data[1..]) + First(data);
            """;
        foreach (NativeTarget target in s_targets)
        {
            Pass(Code, dialect: true, new() { NativeTarget = target });
        }
    }

    [Fact]
    public void ExpandsWritesAcrossMultipleReturns()
    {
        const string Code = """
            [Total, NoAlloc]
            static verified void Tag(Span<byte> data, bool approved)
                requires data.Length > 0;
                modifies data[..1];
                ensures data[0] == (approved ? 1 : 0);
            {
                if (!approved)
                {
                    data[0] = 0;
                    return;
                }
                data[0] = 1;
            }

            [Total, NoAlloc]
            static verified byte Update(Span<byte> data, bool approved)
                requires data.Length >= 2;
                modifies data[1..2];
                ensures result == (approved ? 1 : 0);
                ensures data[0] == old(data[0]);
            {
                Tag(data[1..], approved);
                return data[1];
            }
            """;
        foreach (NativeTarget target in s_targets)
        {
            Pass(Code, dialect: true, new() { NativeTarget = target });
        }
    }

    [Fact]
    public void ChecksAnExpandedCallInsideAnInductiveLoop()
    {
        const string Code = """
            [Total, Pure, NoAlloc]
            static verified int Unit(int x)
                ensures result == (x < 0 ? 0 : 1);
                => x >= 0 ? 1 : 0;
            [Total, Pure, NoAlloc]
            static verified int Count(ReadOnlySpan<int> data)
                ensures result >= 0 && result <= data.Length;
            {
                int count = 0;
                foreach (int value in data)
                {
                    invariant count >= 0 && count <= iteration();
                    count = checked(count + Unit(value));
                }
                return count;
            }
            """;
        foreach (NativeTarget target in s_targets)
        {
            Pass(Code, dialect: true, new() { NativeTarget = target });
        }
    }

    [Fact]
    public void GeneratesAStandaloneCommandWithAPrivateCheckedHelper()
    {
        const string Code = """
            [Total, Pure, NoAlloc]
            private static verified byte ReadTag(ReadOnlySpan<byte> input)
                requires input.Length > 0;
                ensures result == input[0];
                => input[0];
            [Total, Pure, NoAlloc]
            public static verified byte Main(ReadOnlySpan<byte> input)
                ensures result == (input.Length < 2 ? 0 : input[1]);
                => input.Length < 2 ? (byte)0 : ReadTag(input[1..]);
            """;
        foreach (NativeTarget target in s_targets)
        {
            VerificationResult result = Pass(Code, dialect: true, new() { NativeTarget = target, NativeExecutable = true });
            Assert.Single(result.NativeObject!.Symbols);
            Assert.Null(result.Methods[0].Arm64Sha256);
            Assert.Null(result.Methods[0].X64Sha256);
            Assert.NotNull(result.Methods[0].CilSha256);
            Assert.Contains(result.Methods[1].Obligations, o => o.Layer == "expanded-source");
        }
    }

    [Fact]
    public void RejectsCallsToLoopsInsteadOfAssumingThem()
    {
        const string Code = """
            [Total, Pure, NoAlloc]
            static verified int Identity(int count)
                requires count >= 0;
                ensures result == count;
            {
                int cursor = 0;
                while (cursor < count)
                {
                    invariant cursor >= 0 && cursor <= count;
                    decreases count - cursor;
                    cursor++;
                }
                return cursor;
            }
            static verified int Forward(int n)
                requires n >= 0;
                => Identity(n);
            """;
        foreach (NativeTarget target in s_targets)
        {
            VerificationResult result = Check(Code, dialect: true, new() { NativeTarget = target });
            Assert.Contains(result.Diagnostics, d => d.Code == "ZPH5001");
            Assert.Null(result.NativeObject);
        }
    }
}
