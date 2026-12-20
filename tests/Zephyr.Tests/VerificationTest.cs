using System;
using System.Linq;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public abstract class VerificationTest
{
    protected static VerificationResult Check(string methods, bool dialect = false, VerificationOptions? options = null)
    {
        string text = """
            using System;
            using Zephyr;
            using static Zephyr.Contract;
            public static partial class Subject
            {
            """ + "\n" + methods + "\n}";
        SourceDocument source = SourceDocument.Parse(dialect ? "test.zcs" : "test.cs", text);
        var compilation = ZephyrCompilation.Create([source]);
        return new ZephyrVerifier().Verify(compilation, options);
    }

    protected static VerificationResult Pass(string methods, bool dialect = false, VerificationOptions? options = null)
    {
        VerificationResult result = Check(methods, dialect, options);
        Assert.True(result.Success, Describe(result));
        Assert.All(result.Methods, method => Assert.True(method.Verified));
        return result;
    }

    protected static VerificationDiagnostic Fail(string code, string methods, bool dialect = false)
    {
        VerificationResult result = Check(methods, dialect);
        Assert.False(result.Success);
        Assert.True(result.Diagnostics.Any(error => error.Code == code), Describe(result));
        return result.Diagnostics.First(error => error.Code == code);
    }

    private static string Describe(VerificationResult result) =>
        string.Join(Environment.NewLine, result.Diagnostics.Select(error => $"{error.Code} at {error.Location}: {error.Message}"));
}
