using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class NativeRecordTests : VerificationTest
{
    private const string Types = """
        public enum Outcome : sbyte { Skip = -1, Run = 1 }
        public readonly record struct Receipt(bool Approved, Outcome Result, char Channel, uint Version, long Worker);
        """;

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.MacOSArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void RecordLayoutAndDeconstructionRetainSignedFieldsAndBooleans(NativeTarget target)
    {
        var result = Pass(Types + """
            static verified Receipt Issue(Receipt oldTicket, uint version, long worker, bool approved)
                ensures result.Channel == oldTicket.Channel && result.Worker == worker;
                ensures result.Approved == approved && result.Version == version;
                ensures result.Result == (approved ? Outcome.Run : Outcome.Skip);
                => oldTicket with { Approved = approved, Worker = worker, Version = version,
                    Result = approved ? Outcome.Run : Outcome.Skip };
            static verified bool Start(Receipt r)
                ensures result == (r.Approved && r.Result == Outcome.Run && r.Worker != 0);
            {
                var (accepted, code, _, _, owner) = r;
                return accepted && code == Outcome.Run && owner != 0;
            }
            static verified bool Matches(Receipt r)
                ensures result == (r.Approved && r.Result == Outcome.Run);
                => r is (true, Outcome.Run, _, _, _);
            static verified Receipt Reset() ensures result == default; => new();
            """, dialect: true, new() { NativeTarget = target, NativeLibraryName = "receipts" });
        Assert.Contains("int8_t arg0_item2, uint16_t arg0_item3", result.NativeObject!.Header);
        Assert.Contains("bool item1; int8_t item2; uint16_t item3; uint32_t item4; int64_t item5;", result.NativeObject.Header);
        Assert.Contains("readonly record struct @Subject_Receipt", result.NativeObject.ManagedBindings);
        Assert.Contains("(char)result.Item3", result.NativeObject.ManagedBindings);
        Assert.Contains("(sbyte)arg0.@Result", result.NativeObject.ManagedBindings);
    }

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void EqualityDependsOnEveryFieldAndIgnoresPadding(NativeTarget target)
    {
        const string Source = """
            public readonly record struct Dispatch(bool Auto, int Limit, long Run);
            static verified bool Same(Dispatch a, Dispatch b) ensures result == a.Equals(b); => a == b;
            static verified bool Changed(Dispatch a, Dispatch b) ensures result == (a != b); => !a.Equals(b);
            static verified bool Guard(Dispatch a, Dispatch b)
                requires a.Auto && a.Limit >= 1 && a != default;
                requires b == new Dispatch(false, a.Limit, 42);
                requires (a with { Auto = false, Run = 42 }) == b;
                requires a.Equals(new() { Auto = true, Limit = b.Limit, Run = a.Run });
                ensures result;
                => a != b;
            """;
        VerificationResult result = Pass(Source, dialect: true, new() { NativeTarget = target, NativeLibraryName = "dispatch" });
        string wrapper = result.NativeObject!.ManagedBindings!;
        Assert.Contains("(arg0).@Auto", wrapper);
        Assert.Contains("with { @Auto = false", wrapper);
        Assert.Contains("default(global::Zephyr.Generated.NativeRecords.@Subject_Dispatch)", wrapper);
        Assert.Contains(result.Methods[2].Obligations, o => o.Layer == "binding" && o.Kind == "ZPH5008");
    }

    [Fact]
    public void DetectsCollidingManagedRecordNames()
    {
        const string Source = """
            namespace A { public readonly record struct B(int X); }
            public readonly record struct A_B(int X);
            static class Policy { static verified A.B F(A.B x, A_B y) => x; }
            """;
        var compilation = ZephyrCompilation.Create([SourceDocument.Parse("R.zcs", Source)]);
        var options = new VerificationOptions { NativeTarget = NativeTarget.LinuxX64 };
        var verifier = new ZephyrVerifier();
        Assert.True(verifier.Verify(compilation, options).Success);
        var result = verifier.Verify(compilation, options with { NativeLibraryName = "records" });
        Assert.Equal("ZPH5004", Assert.Single(result.Diagnostics).Code);
        Assert.Null(result.NativeObject);
    }
}
