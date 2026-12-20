using System;
using System.Linq;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class NativeSessionTests
{
    // Keep the specification deliberately weak. A change to Flag is
    // invisible to modular managed callers but changes three native bodies.
    private const string Policy = """
        using Zephyr;
        static class Decisions
        {
            [Total, NoAlloc]
            public static verified int Invoke(int code) ensures result >= 0; => Select(code);
            [Total, NoAlloc]
            public static verified int Select(int code) ensures result >= 0; => Flag(code);
            [Total, NoAlloc]
            public static verified int Flag(int code) ensures result >= 0; => code == 0 ? 0 : 1;
            [Total, NoAlloc]
            public static verified bool MayWrite(int code) ensures result == (code > 2); => code > 2;
        }
        """;

    private static ZephyrCompilation Compile(string body) =>
        ZephyrCompilation.Create([SourceDocument.Parse("decisions.zcs", body)]);

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void ChangingTableDataInvalidatesInlinedCallers(NativeTarget target)
    {
        const string Tables = """
            using System;
            using Zephyr;
            static class Policy
            {
                [Total, Pure, NoAlloc]
                static verified byte Invoke(byte command) => Lookup(command & 3);
                [Total, Pure, NoAlloc]
                static verified byte Lookup(int index) requires index >= 0 && index < 4;
                {
                    ReadOnlySpan<byte> policy = [0, 1, 2, 0];
                    return policy[index];
                }
                [Total, Pure, NoAlloc]
                static verified bool Enabled(int mode) => mode >= 0;
            }
            """;
        var options = new VerificationOptions { NativeTarget = target };
        var session = new VerificationSession();
        var first = session.Verify(Compile(Tables), options);
        Assert.True(first.Success, string.Join("\n", first.Diagnostics));
        ZephyrCompilation updated = Compile(Tables.Replace("[0, 1, 2, 0]", "[0, 1, 1, 0]"));
        VerificationResult next = session.Verify(updated, options, ContractLock.Create(first));
        Assert.True(next.Success, string.Join("\n", next.Diagnostics));
        Assert.Equal([false, false, true], next.Methods.Select(method => method.Reused));
        Assert.NotEqual(first.NativeObject!.Sha256, next.NativeObject!.Sha256);
        Assert.NotEqual(first.Methods[0].Arm64Sha256 ?? first.Methods[0].X64Sha256,
            next.Methods[0].Arm64Sha256 ?? next.Methods[0].X64Sha256);
        Assert.Equal(new ZephyrVerifier().Verify(updated, options).NativeObject!.Sha256, next.NativeObject.Sha256);
    }

    [Theory]
    [InlineData(NativeTarget.LinuxX64)]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.MacOSArm64)]
    public void ReassemblesTheObjectAndInvalidatesTransitiveExpansions(NativeTarget target)
    {
        var options = new VerificationOptions { NativeTarget = target, NativeLibraryName = "decisions" };
        var session = new VerificationSession();
        var first = session.Verify(Compile(Policy), options);
        Assert.True(first.Success, string.Join("\n", first.Diagnostics));
        var review = ContractLock.Create(first);
        var updated = Compile(Policy.Replace("0 : 1", "0 : 2"));
        VerificationResult next = session.Verify(updated, options, review);
        Assert.True(next.Success, string.Join("\n", next.Diagnostics));
        Assert.NotEqual(first.NativeObject!.Sha256, next.NativeObject!.Sha256);
        Assert.True(next.Methods[3].Reused);
        for (int i = 0; i < 3; i++)
        {
            Assert.False(next.Methods[i].Reused);
            Assert.Equal(first.Methods[i].ContractHash, next.Methods[i].ContractHash);
            Assert.NotEqual(Hash(first.Methods[i]), Hash(next.Methods[i]));
        }

        VerificationResult fresh = new ZephyrVerifier().Verify(updated, options);
        Assert.True(fresh.Success);
        Assert.True(fresh.NativeObject!.Image.SequenceEqual(next.NativeObject.Image));
        Assert.Equal(fresh.NativeObject.Header, next.NativeObject.Header);
        Assert.NotNull(fresh.NativeObject.ManagedBindings);
        Assert.Equal(fresh.NativeObject.ManagedBindings, next.NativeObject.ManagedBindings);
        Assert.Equal(fresh.Methods.SelectMany(m => m.Obligations), next.Methods.SelectMany(m => m.Obligations));
        Assert.True(fresh.VerifiedImage.SequenceEqual(next.VerifiedImage));

        VerificationResult identical = session.Verify(Compile(Policy.Replace("0 : 1", "0 : 2")), options);
        Assert.True(identical.Success);
        Assert.All(identical.Methods, method => Assert.True(method.Reused));
        Assert.All(identical.Methods, method => Assert.Single(method.Obligations, o => o.Layer == "binding"));
        Assert.Equal(next.NativeObject.Sha256, identical.NativeObject!.Sha256);

        VerificationResult replay = session.Verify(updated, options with { IncludeQueries = true });
        Assert.DoesNotContain(replay.Methods, method => method.Reused);
        Assert.Contains(replay.Methods[0].Obligations, o => o.Layer == "expanded-source" && o.Query != null);
        Assert.Equal(next.NativeObject.Sha256, replay.NativeObject!.Sha256);

        static string? Hash(MethodVerification method) => method.X64Sha256 ?? method.Arm64Sha256;
    }

    [Fact]
    public void RejectsBrokenHelpersAndRechecksTheCurrentPlatform()
    {
        var options = new VerificationOptions { NativeTarget = NativeTarget.LinuxX64 };
        var session = new VerificationSession();
        var input = Compile(Policy);
        VerificationResult original = session.Verify(input, options);
        Assert.True(original.Success);
        VerificationResult invalid = session.Verify(Compile(Policy.Replace("0 : 1", "0 : -1")), options);
        Assert.False(invalid.Success);
        Assert.Null(invalid.NativeObject);
        Assert.Empty(invalid.VerifiedImage);
        Assert.True(invalid.Methods[^1].Reused);
        Assert.All(invalid.Methods.Take(3), m => Assert.False(m.Reused));
        Assert.All(session.Verify(input, options).Methods, m => Assert.True(m.Reused));
        var arm = session.Verify(input, options with { NativeTarget = NativeTarget.LinuxArm64 });
        Assert.True(arm.Success);
        Assert.DoesNotContain(arm.Methods, m => m.Reused);
        Assert.Equal(NativeTarget.LinuxArm64, arm.NativeObject!.Target);
        Assert.NotEqual(original.NativeObject!.Sha256, arm.NativeObject.Sha256);
    }

    [Fact]
    public void UnchangedManagedCallersDependOnlyOnTheSameContract()
    {
        var options = new VerificationOptions { CheckIntermediateLanguage = true };
        var session = new VerificationSession();
        Assert.True(session.Verify(Compile(Policy), options).Success);
        var updated = session.Verify(Compile(Policy.Replace("0 : 1", "0 : 2")), options);
        Assert.True(updated.Success);
        Assert.Equal([true, true, false, true], updated.Methods.Select(m => m.Reused));
    }
}
