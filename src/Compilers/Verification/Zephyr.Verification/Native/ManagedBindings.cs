using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Zephyr.Native;

namespace Zephyr.Verification;

/// <summary>Produces checked C# entry points for a linked Zephyr object.</summary>
internal sealed partial class ManagedBindings
{
    private readonly string _library;
    private readonly NativeTarget _target;
    private readonly SortedDictionary<string, string> _methods = new(StringComparer.Ordinal);

    public ManagedBindings(string library, NativeTarget target)
    {
        if (string.IsNullOrWhiteSpace(library) || library[0] == '.' ||
            library.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')))
        {
            throw new ArgumentException("Use a simple ASCII object name for managed bindings.");
        }

        _library = library;
        _target = target;
    }

    public void Add(MethodContract method, NativeFunction function,
        IReadOnlyDictionary<IMethodSymbol, MethodContract> contracts)
    {
        var text = new StringBuilder();
        var managed = new List<string>();
        var native = new List<string>();
        var arguments = new List<string>();
        var pins = new List<(string Declaration, string Check)>();
        foreach (IParameterSymbol parameter in method.Symbol.Parameters)
        {
            string name = $"arg{parameter.Ordinal}";
            string type = Display(parameter.Type);
            if (ProductShape.Get(parameter.Type) is { } product)
            {
                managed.Add($"{type} {name}");
                for (int i = 0; i < product.Fields.Length; i++)
                {
                    ITypeSymbol field = product.Fields[i].Type;
                    native.Add($"{AbiType(field)} {name}Item{i + 1}");
                    string member = product.IsRecord ? "@" + product.Fields[i].Name : $"Item{i + 1}";
                    arguments.Add(ToAbi(field, $"{name}.{member}"));
                }
            }
            else if (parameter.Type is INamedTypeSymbol { Arity: 1 } span)
            {
                ITypeSymbol element = span.TypeArguments[0];
                string abi = AbiType(element);
                managed.Add($"scoped {type} {name}");
                native.Add($"{abi}* {name}, int {name}Length");
                arguments.Add($"({abi}*)pointer{parameter.Ordinal}, {name}.Length");
                string pointer = $"pointer{parameter.Ordinal}";
                int width = (int)(Word.From(element)!.Value.Width / 8);
                string alignment = width > 1 ? $" || (ulong){pointer} % {width} != 0" : "";
                // Restrict nonempty spans to untagged low addresses. The maximum
                // span extent (Int32.MaxValue * 8) then cannot wrap the address.
                pins.Add(($"fixed ({Display(element)}* {pointer} = {name})",
                    $"{name}.Length != 0 && ({pointer} == null || (ulong){pointer} >> 56 != 0{alignment})"));
            }
            else
            {
                managed.Add($"{type} {name}");
                native.Add($"{AbiType(parameter.Type)} {name}");
                arguments.Add(ToAbi(parameter.Type, name));
            }
        }

        ITypeSymbol result = method.Symbol.ReturnType;
        string import = "__" + function.Symbol;
        string abiResult = AbiType(result);
        if (ProductShape.Get(result) is { } composite)
        {
            // Do not expose the CLR layout of tuples or records to native callers.
            // Each field of the intermediate struct has a fixed ABI width.
            abiResult = "__Result_" + function.Symbol;
            text.AppendLine("    [StructLayout(LayoutKind.Sequential)]");
            text.AppendLine($"    private struct {abiResult}");
            text.AppendLine("    {");
            for (int i = 0; i < composite.Fields.Length; i++)
            {
                text.AppendLine($"        public {AbiType(composite.Fields[i].Type)} Item{i + 1};");
            }

            text.AppendLine("    }");
            text.AppendLine();
        }

        text.AppendLine($"    [LibraryImport(\"{_library}\", EntryPoint = \"{function.Symbol}\")]");
        text.AppendLine("    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]");
        text.AppendLine($"    private static partial {abiResult} {import}({string.Join(", ", native)});");
        text.AppendLine();
        text.AppendLine($"    public static {Display(result)} @{MethodName(method)}({string.Join(", ", managed)})");
        text.AppendLine("    {");
        string platform = _target == NativeTarget.MacOSArm64 ? "IsMacOS" : "IsLinux";
        string architecture = _target == NativeTarget.LinuxX64 ? "X64" : "Arm64";
        text.AppendLine($"        if (!global::System.OperatingSystem.{platform}() || RuntimeInformation.ProcessArchitecture != Architecture.{architecture})");
        text.AppendLine("        {");
        text.AppendLine($"            throw new global::System.PlatformNotSupportedException(\"Expected {_target}.\");");
        text.AppendLine("        }");

        foreach (IParameterSymbol parameter in method.Symbol.Parameters.Where(p => p.Type is INamedTypeSymbol { Arity: 1 }))
        {
            text.AppendLine();
            text.AppendLine($"        if (arg{parameter.Ordinal}.Length < 0)");
            text.AppendLine("        {");
            text.AppendLine($"            throw new global::System.ArgumentException(\"Invalid span length for arg{parameter.Ordinal}.\");");
            text.AppendLine("        }");
        }

        text.AppendLine();
        string indent = "        ";
        foreach ((string declaration, string check) in pins)
        {
            text.AppendLine(indent + declaration);
            text.AppendLine(indent + "{");
            indent += "    ";
            text.AppendLine($"{indent}if ({check})");
            text.AppendLine(indent + "{");
            text.AppendLine(indent + "    throw new global::System.ArgumentException(\"Expected aligned, untagged span storage.\");");
            text.AppendLine(indent + "}");
            text.AppendLine();
        }

        // A precondition can itself index a span. Check pointer shape first
        // and keep the storage pinned through the call.
        int number = 0;
        foreach (string condition in Preconditions(method, contracts))
        {
            text.AppendLine($"{indent}if (!({condition}))");
            text.AppendLine(indent + "{");
            text.AppendLine($"{indent}    throw new global::System.ArgumentException(\"Precondition {++number} of {function.Symbol} failed.\");");
            text.AppendLine(indent + "}");
            text.AppendLine();
        }

        string call = $"{import}({string.Join(", ", arguments)})";
        if (ProductShape.Get(result) is { } shape)
        {
            text.AppendLine($"{indent}var result = {call};");
            var items = shape.Fields.Select((field, i) => FromAbi(field.Type, $"result.Item{i + 1}"));
            string construct = shape.IsRecord ? "new" : "";
            text.AppendLine($"{indent}return {construct}({string.Join(", ", items)});");
        }
        else
        {
            string statement = method.Symbol.ReturnsVoid ? call : "return " + FromAbi(result, call);
            text.AppendLine(indent + statement + ";");
        }

        foreach (var _ in pins)
        {
            indent = indent[..^4];
            text.AppendLine(indent + "}");
        }

        text.AppendLine("    }");
        _methods.TryAdd(function.Symbol, text.ToString().ReplaceLineEndings("\n"));
    }

    private static string MethodName(MethodContract method) => Arm64Lowerer.ExportName(method)["zephyr_".Length..];

    private string ToAbi(ITypeSymbol type, string name) => type.SpecialType switch
    {
        _ when type.TypeKind == TypeKind.Enum => $"({AbiType(type)}){name}",
        SpecialType.System_Boolean => $"(byte)({name} ? 1 : 0)",
        SpecialType.System_Char => $"(ushort){name}",
        _ => name
    };

    private string FromAbi(ITypeSymbol type, string expression) => type.SpecialType switch
    {
        _ when type.TypeKind == TypeKind.Enum => $"({Display(type)}){expression}",
        SpecialType.System_Boolean => expression + " != 0",
        SpecialType.System_Char => "(char)" + expression,
        _ => expression
    };

    private string AbiType(ITypeSymbol type) => type.SpecialType switch
    {
        _ when type is INamedTypeSymbol { EnumUnderlyingType: { } storage } => Display(storage),
        SpecialType.System_Boolean => "byte",
        SpecialType.System_Char => "ushort",
        _ => Display(type)
    };

    public string Finish() => """
        // <auto-generated/>
        // Zephyr managed bindings. Regenerate from the reviewed native sources.
        #nullable enable
        using System.Runtime.InteropServices;

        namespace Zephyr.Generated;

        public static unsafe partial class NativeMethods
        {
        """.ReplaceLineEndings("\n") + "\n" + string.Join("\n", _methods.Values) + "}\n" + EnumDeclarations() + RecordDeclarations();
}
