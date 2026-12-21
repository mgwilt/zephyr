using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection.Metadata;
using Microsoft.CodeAnalysis;
using Zephyr.Native;
using Zephyr.Native.Arm64;
using static System.Reflection.Metadata.ILOpCode;

namespace Zephyr.Verification;

/// <summary>
/// Maps arguments, locals and CIL evaluation slots to virtual registers.
/// The encoder allocates temporary values after computing liveness.
/// </summary>
internal sealed partial class Arm64Lowerer
{
    private const int Scratch = Assembler.VirtualScratch;
    private const int Zero = Assembler.VirtualZero;
    private readonly Emission _emission;
    private readonly Assembler _code;
    private readonly Dictionary<int, int> _labels = [];
    private readonly int _firstRegister;
    private readonly int? _continuation;
    private readonly int _depth;
    private readonly MethodContract _method;
    private readonly CilImage _image;
    private readonly CilType[] _parameters;
    private readonly CilType _result;
    private readonly int[] _registers;
    private readonly int[] _descriptors;
    private readonly LiteralTable?[] _tables;
    private readonly int _parameterSlots;
    private readonly ImmutableArray<CilType> _locals;
    private readonly int[] _localRegisters;
    private readonly int _firstBuffer;
    private readonly HashSet<int> _spanDescriptors;
    private readonly Dictionary<int, StackSlot[]> _incoming = [];
    private readonly List<StackSlot> _stack = [];
    private int FirstSlot { get; }
    private int NextSlot => FirstSlot + _stack.Sum(slot => slot.Width);

    private readonly record struct StackSlot(bool Wide, int Parameter = -1, bool Element = false,
        CilKind Kind = CilKind.Scalar, bool Descriptor = false, int LocalAddress = -1,
        CilTupleShape Tuple = default, int TupleAddress = -1, int Field = -1,
        LiteralTable? Table = null, int DataToken = 0, int LiteralLength = -1,
        RegisterBuffer? Buffer = null)
    {
        public int Width => Kind switch
        {
            CilKind.Tuple => Tuple.Count,
            CilKind.TupleAddress or CilKind.TupleFieldAddress or CilKind.OutAddress => 0,
            CilKind.DataAddress or CilKind.DataHandle or CilKind.ReadOnlySpanAddress => 0,
            CilKind.ReadOnlySpan when Table != null && !Element && !Descriptor => 0,
            CilKind.Span or CilKind.ReadOnlySpan when Buffer != null && !Element && !Descriptor => 0,
            _ => Descriptor ? 2 : 1
        };
    }

    private readonly record struct ArgumentSlot(int Register, int Descriptor = -1, LiteralTable? Table = null,
        RegisterBuffer? Buffer = null);

    private Arm64Lowerer(MethodContract method, CilImage image, CilBody body, Emission emission,
        Dictionary<int, CilInstruction> instructions, int firstRegister = 0, int? continuation = null, int depth = 0,
        ArgumentSlot[]? arguments = null, int? firstLocal = null)
    {
        _method = method;
        _image = image;
        _emission = emission;
        _code = emission.Code;
        _firstRegister = firstRegister;
        _parameterSlots = firstLocal ?? firstRegister;
        _continuation = continuation;
        _depth = depth;
        _spanDescriptors = image.NativeDescriptors(body, instructions, arguments?.Any(a => a.Descriptor >= 0) == true);
        _parameters = method.Symbol.Parameters.Select(p => CilImage.ParameterType(p.Type)!.Value).ToArray();
        _result = CilImage.ParameterType(method.Symbol.ReturnType)!.Value;
        if (!_result.IsScalar && !_result.IsTuple ||
            _parameters.Any(type => !type.IsScalar && !type.IsSpan && !type.IsTuple) ||
            body.Locals.Any(type => !type.IsScalar && !type.IsSpan && !type.IsSpanAddress && !type.IsTuple &&
                type.Kind != CilKind.TupleFieldAddress) ||
            _parameters.Where(type => type.IsSpan).Select(type => type.Element).Distinct().Count() > 1)
        {
            throw Unsupported("Expected scalars, flat tuples or records and spans of one element type.");
        }

        _registers = new int[_parameters.Length];
        _descriptors = new int[_parameters.Length];
        _tables = new LiteralTable?[_parameters.Length];
        _buffers = new RegisterBuffer?[_parameters.Length];
        for (int i = 0; i < _parameters.Length; i++)
        {
            _descriptors[i] = arguments?[i].Descriptor ?? -1;
            if (arguments != null)
            {
                _registers[i] = arguments[i].Register;
                _tables[i] = arguments[i].Table;
                _buffers[i] = arguments[i].Buffer;
            }
            else
            {
                _registers[i] = _parameterSlots;
                _parameterSlots += NativeTupleLayout.ArgumentSlots(_parameters[i]);
            }
        }

        _locals = body.Locals;
        _localRegisters = new int[_locals.Length];
        int next = _parameterSlots;
        for (int i = 0; i < _locals.Length; i++)
        {
            _localRegisters[i] = next;
            next += _locals[i].IsScalar ? 1 : _locals[i].IsTuple ? _locals[i].Fields.Count :
                _spanDescriptors.Contains(i) ? 2 : 0;
        }

        _firstBuffer = next;
        FirstSlot = AllocateBuffers(instructions.Values, next);
    }

    public static Arm64Function Compile(MethodContract method, CilImage image, int maxExpansions,
        IReadOnlyDictionary<int, ImmutableArray<int>> observedLocals)
    {
        CilBody body = image.Read(method);
        Dictionary<int, CilInstruction> instructions = CilInstruction.Decode(body, method, allowLoop: true);
        return new Arm64Lowerer(method, image, body, new Emission(maxExpansions), instructions)
            .Emit(instructions, observedLocals);
    }

    internal static string ExportName(MethodContract method) =>
        "zephyr_" + method.Symbol.ContainingType.ToDisplayString().Replace('.', '_') + "_" + method.Symbol.Name;

    private Arm64Function Emit(Dictionary<int, CilInstruction> instructions,
        IReadOnlyDictionary<int, ImmutableArray<int>> observedLocals)
    {
        if (_parameterSlots > 8)
        {
            throw Unsupported("Expected at most eight native argument slots.");
        }

        string symbol = ExportName(_method);
        if (symbol.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch != '_'))
        {
            throw Unsupported("C exports require ASCII names.");
        }

        string arguments = _parameters.Length == 0 ? "void" :
            string.Join(", ", _parameters.Select(Parameter));
        string resultType = _result.IsTuple ? TupleResultType(symbol) : CType(_result.Element);
        string prototype = HeaderComment() + $"{resultType} {symbol}({arguments});";
        EmitBody(instructions, observedLocals);
        try
        {
            ImmutableArray<uint> words = _code.Finish();
            if (_localBuffers.Count == 0)
            {
                words = OptimizeReduction(OptimizeBlocks(words));
            }

            return new Arm64Function(symbol, prototype, words);
        }
        catch (InvalidOperationException error)
        {
            throw Unsupported(error.Message);
        }
    }

    private void EmitBody(Dictionary<int, CilInstruction> instructions,
        IReadOnlyDictionary<int, ImmutableArray<int>>? observedLocals = null)
    {
        if (FirstSlot > Scratch)
        {
            throw Unsupported("There are too few free registers for the method's locals.");
        }

        for (int i = 0; i < _parameters.Length; i++)
        {
            if (_parameters[i].IsScalar)
            {
                Narrow(_registers[i], _parameters[i].Element);
            }
            else if (_parameters[i].IsTuple)
            {
                CilTupleShape shape = _parameters[i].Fields;
                for (int field = 0; field < shape.Count; field++)
                {
                    Narrow(_registers[i] + field, shape[field]);
                }
            }
        }

        for (int i = 0; i < _locals.Length; i++)
        {
            if (_locals[i].IsScalar)
            {
                _code.Constant(IsWide(_locals[i].Element), _localRegisters[i], 0);
            }
            else if (_locals[i].IsTuple)
            {
                ClearTuple(_locals[i].Fields, _localRegisters[i]);
            }
        }

        _incoming[0] = [];
        var guards = new Dictionary<int, int>();
        CilInstruction[]? layout = null;
        foreach (CilInstruction branch in instructions.Values)
        {
            if (branch.Targets?.Any(target => target < branch.Next) == true)
            {
                if (observedLocals is null or { Count: 0 })
                {
                    layout = CilInstruction.GetAcyclicOrder(instructions) ??
                        throw Unsupported("A nested native call must have a loop-free implementation.");
                    break;
                }

                if (branch.Targets is not [int body])
                {
                    throw Unsupported("A loop must have a single backward target.");
                }

                if (FirstSlot > Assembler.FixedRegisters)
                {
                    throw Unsupported("A loop can carry at most 17 argument and local slots.");
                }

                // CIL validation has already checked the guard shape. The body
                // must also be entered with an empty stack for this allocation.
                _incoming[body] = [];
                int guard = CilInstruction.FindGuard(instructions.Values, body, branch.Offset, _method);
                int mask = (1 << FirstSlot) - 1;
                if (observedLocals.TryGetValue(guard, out var locals))
                {
                    mask = (1 << _parameterSlots) - 1 | (1 << FirstSlot) - (1 << _firstBuffer);
                    foreach (int slot in locals)
                    {
                        int end = slot + 1 < _locals.Length ? _localRegisters[slot + 1] : _firstBuffer;
                        mask |= (1 << end) - (1 << _localRegisters[slot]);
                    }
                }

                guards.Add(guard, mask);
            }
        }

        layout ??= [.. instructions.Values.OrderBy(i => i.Offset)];
        for (int i = 0; i < layout.Length; i++)
        {
            CilInstruction instruction = layout[i];
            if (!_incoming.TryGetValue(instruction.Offset, out StackSlot[]? entry))
            {
                continue;
            }

            _code.Label(Label(instruction.Offset), guards.GetValueOrDefault(instruction.Offset));
            _stack.Clear();
            _stack.AddRange(entry);
            if (EmitInstruction(instruction, i == layout.Length - 1))
            {
                // A new layout must preserve the original fallthrough edge.
                if (i + 1 < layout.Length && layout[i + 1].Offset == instruction.Next)
                {
                    Flow(instruction.Next);
                }
                else
                {
                    Jump(instruction.Next, null);
                }
            }
        }
    }

    private void Flow(int offset)
    {
        if (!_incoming.TryGetValue(offset, out StackSlot[]? existing))
        {
            _incoming.Add(offset, _stack.ToArray());
        }
        else if (!_stack.SequenceEqual(existing))
        {
            throw Unsupported("Incompatible stack widths at a branch join.");
        }
    }

    private int Push(bool wide) => Push(new StackSlot(wide));

    private int Push(StackSlot value)
    {
        int slot = NextSlot;
        if (slot + value.Width > Scratch)
        {
            throw Unsupported($"The evaluation stack requires more than {Scratch} virtual registers.");
        }

        _stack.Add(value);
        return slot;
    }

    private StackSlot Take()
    {
        if (_stack.Count == 0)
        {
            throw Unsupported("Expected a CIL stack value.");
        }

        StackSlot value = _stack[^1];
        _stack.RemoveAt(_stack.Count - 1);
        return value;
    }

    private int PopSlot(out bool wide)
    {
        StackSlot value = Take();
        if (value.Parameter >= 0 || value.Kind != CilKind.Scalar)
        {
            throw Unsupported("Expected a scalar value.");
        }

        wide = value.Wide;
        return NextSlot;
    }

    private bool EmitInstruction(CilInstruction instruction, bool last)
    {
        ILOpCode op = instruction.Code;
        int index = (int)instruction.Operand;
        switch (op)
        {
            case Nop:
                break;
            case Ldarga or Ldarga_s:
                if (_parameters[index].IsTuple)
                {
                    TupleVariable(_parameters[index], _registers[index], store: false, address: true);
                    break;
                }

                if (!_parameters[index].IsSpan)
                {
                    throw Unsupported("Expected the address of a span parameter.");
                }

                PushSpanParameter(index);
                break;
            case >= Ldarg_0 and <= Ldarg_3:
            case Ldarg or Ldarg_s or Starg or Starg_s:
                index = op is >= Ldarg_0 and <= Ldarg_3 ? op - Ldarg_0 : index;
                if (_parameters[index].IsTuple)
                {
                    TupleVariable(_parameters[index], _registers[index], op is Starg or Starg_s, address: false);
                    break;
                }

                if (_parameters[index].IsSpan && op is not (Starg or Starg_s))
                {
                    PushSpanParameter(index);
                    break;
                }

                Access(_registers[index], _parameters[index].Element, op is Starg or Starg_s);
                break;
            case >= Ldloc_0 and <= Stloc_3:
            case Ldloc or Ldloc_s or Ldloca or Ldloca_s or Stloc or Stloc_s:
                index = instruction.LocalSlot;
                bool store = op is >= Stloc_0 and <= Stloc_3 or Stloc or Stloc_s;
                if (_locals[index].IsTuple)
                {
                    TupleVariable(_locals[index], _localRegisters[index], store, op is Ldloca or Ldloca_s);
                }
                else if (_locals[index].IsSpan)
                {
                    SpanLocal(index, store, op is Ldloca or Ldloca_s);
                }
                else if (_locals[index].IsSpanAddress)
                {
                    SpanAddress(index, store);
                }
                else if (_locals[index].Kind == CilKind.TupleFieldAddress)
                {
                    TupleFieldLocal(index, store);
                }
                else if (op is Ldloca or Ldloca_s && _locals[index].IsScalar)
                {
                    Push(new StackSlot(false, Kind: CilKind.OutAddress, LocalAddress: index));
                }
                else
                {
                    Access(_localRegisters[index], _locals[index].Element, store);
                }

                break;
            case >= Ldc_i4_m1 and <= Ldc_i4_8:
                PushInt32((int)op - (int)Ldc_i4_0);
                break;
            case Ldc_i4 or Ldc_i4_s:
                PushInt32(index);
                break;
            case Ldc_i8:
                _code.Constant(true, Push(true), unchecked((ulong)instruction.Operand));
                break;
            case Dup:
                StackSlot duplicate = _stack[^1];
                int top = Push(duplicate);
                if (duplicate.Kind == CilKind.Tuple)
                {
                    CopyTuple(duplicate.Tuple, top, top - duplicate.Width);
                }
                else if (duplicate.Descriptor)
                {
                    _code.Move(false, top, top - 2);
                    _code.Move(false, top + 1, top - 1);
                }
                else if (duplicate.Width != 0 && (duplicate.Parameter < 0 || duplicate.Element))
                {
                    _code.Move(duplicate.Wide, top, top - 1);
                }

                break;
            case ILOpCode.Pop:
                Take();
                break;
            case Not or Neg:
                int operand = PopSlot(out bool wide);
                if (op == Not)
                {
                    _code.Not(wide, Push(wide), operand);
                }
                else
                {
                    _code.Subtract(wide, Push(wide), Zero, operand);
                }

                break;
            case Br:
                Jump(index, null);
                return false;
            case Brtrue or Brfalse:
                int test = PopSlot(out bool test64);
                _code.Compare(test64, test, Zero);
                Jump(index, op == Brtrue ? Condition.NotEqual : Condition.Equal);
                break;
            case Switch:
                int selector = PopSlot(out _);
                for (int i = 0; i < instruction.Targets!.Length; i++)
                {
                    _code.Constant(false, Scratch, (uint)i);
                    _code.Compare(false, selector, Scratch);
                    Jump(instruction.Targets[i], Condition.Equal);
                }

                break;
            case Conv_u or Conv_i when _localBuffers.Count != 0:
                // CIL verification restricts these conversions to bounded block sizes and offsets.
                break;
            case Localloc:
                StartBuffer(instruction.Offset);
                break;
            case Add when _stack[^2].Kind == CilKind.LocalPointer:
                int delta = PopSlot(out _);
                _code.Add(false, NextSlot - 1, NextSlot - 1, delta);
                break;
            case Cpblk or Initblk:
                InitializeBuffer(op);
                break;
            case Newobj when _image.ResolveSpan(index) is { Name: ".ctor", Count: 2, Owner.Kind: CilKind.Span } buffer:
                CreateBufferSpan(buffer.Owner);
                break;
            case >= Beq and <= Blt_un:
            case >= Ceq and <= Clt_un:
            case >= Add and <= Shr_un:
            case >= Add_ovf and <= Sub_ovf_un:
                Binary(op, index);
                break;
            case >= Conv_i1 and <= Conv_i8 or Conv_u4 or Conv_u8 or Conv_u2 or Conv_u1:
            case >= Conv_ovf_i1_un and <= Conv_ovf_u8_un:
            case >= Conv_ovf_i1 and <= Conv_ovf_u8:
                Convert(op);
                break;
            case Initobj when _image.TupleType(index) is { } initial:
                ClearTuple(initial.Fields, PopTupleAddress(initial.Fields));
                break;
            case Newobj or Call when _image.ResolveTupleConstructor(index) is { } tuple:
                CreateTuple(tuple.Fields, op == Newobj);
                break;
            case Ldfld or Ldflda or Stfld:
                TupleField(op, index);
                break;
            case Call when _image.ResolveRecordMember(index) is { } record:
                RecordCall(record);
                break;
            case Ldsflda or Ldtoken:
                Push(new StackSlot(false, Kind: op == Ldsflda ? CilKind.DataAddress : CilKind.DataHandle, DataToken: index));
                break;
            case Call when _image.ResolveCreateSpan(index) is { } table:
                CreateTable(table, pointer: false, assign: false);
                break;
            case Newobj or Call when _image.ResolveSpan(index) is
            { Name: ".ctor", Count: 2, Owner.Kind: CilKind.ReadOnlySpan } literal:
                CreateTable(literal.Owner, pointer: true, assign: op == Call);
                break;
            case Call:
                if (_image.ResolveSpan(index) is { } member)
                {
                    SpanCall(member);
                }
                else if (_image.ResolveBinaryPrimitive(index) is { } primitive)
                {
                    BinaryPrimitiveCall(primitive);
                }
                else if (_image.ResolveSpanComparison(index) is { } comparison)
                {
                    SpanComparisonCall(comparison);
                }
                else if (_image.ResolveSpanSearch(index) is { } search)
                {
                    SpanSearchCall(search);
                }
                else if (_image.DirectCall(index) is { } callee)
                {
                    InlineCall(callee);
                }
                else
                {
                    Intrinsic(index);
                }

                break;
            case >= Ldind_i1 and <= Ldind_i8 or >= Stind_i1 and <= Stind_i8:
                if (op is >= Stind_i1 and <= Stind_i8 && _stack[^2].Kind == CilKind.LocalPointer)
                {
                    StoreBufferInitializer(op);
                }
                else if (_stack[op is >= Stind_i1 and <= Stind_i8 ? ^2 : ^1].Kind == CilKind.TupleFieldAddress)
                {
                    IndirectTupleField(op);
                }
                else
                {
                    SpanAccess(op);
                }

                break;
            case Ret:
                bool secondResult = false;
                if (_result.IsTuple)
                {
                    secondResult = ReturnTuple(_result.Fields);
                }
                else if (!_method.Symbol.ReturnsVoid)
                {
                    int value = PopSlot(out bool result64);
                    _code.Move(result64, _firstRegister, value);
                    Narrow(_firstRegister, CilImage.TypeCode(_method.Symbol.ReturnType));
                }

                if (_continuation is int continuation)
                {
                    if (!last)
                    {
                        _code.Branch(continuation);
                    }
                }
                else
                {
                    _code.Return(secondResult);
                }

                return false;
            default:
                throw Unsupported($"Unsupported operation {op} at IL_{instruction.Offset:x4}.");
        }

        return true;
    }

    private void Access(int register, SignatureTypeCode type, bool store)
    {
        bool wide = IsWide(type);
        if (store)
        {
            _code.Move(wide, register, PopSlot(out _));
            Narrow(register, type);
        }
        else
        {
            _code.Move(wide, Push(wide), register);
        }
    }

    private void Jump(int target, Condition? condition)
    {
        Flow(target);
        _code.Branch(Label(target), condition);
    }

    private static bool IsWide(SignatureTypeCode type) => type is SignatureTypeCode.Int64 or SignatureTypeCode.UInt64;

    private string HeaderComment()
    {
        // Keep all source-derived content inside a single-line comment. Drop
        // trivia, block delimiters, trigraphs, line splices and non-ASCII text.
        static string Escape(string text) => string.Concat(text.Select(c =>
            c is >= ' ' and <= '~' and not ('?' or '\\') ? c.ToString() : $"U+{(int)c:X4}"))
            .Replace("/*", "/ *", StringComparison.Ordinal).Replace("*/", "* /", StringComparison.Ordinal);

        var lines = new List<string>();
        if (_parameters.Length > 0)
        {
            lines.Add(string.Join(", ", _method.Symbol.Parameters.SelectMany(ParameterNames)));
        }

        if (ProductShape.Get(_method.Symbol.ReturnType) is { } result)
        {
            lines.Add(string.Join(", ", result.Fields.Select((field, i) => $"result.item{i + 1} = {field.Name}")));
        }

        lines.AddRange(_method.PublicContract.Where(c => c.StartsWith("enum ", StringComparison.Ordinal) ||
            c.StartsWith("readonly record struct ", StringComparison.Ordinal)));
        lines.AddRange(_method.ExclusiveParameters.Select(p => "exclusive " + p.Name));
        foreach (Clause clause in _method.Clauses.Where(c => c.Kind is "Requires" or "Modifies"))
        {
            SyntaxNode syntax = clause.Expression.Syntax;
            string expression = syntax.ReplaceTokens(syntax.DescendantTokens(), static (_, token) => token.WithoutTrivia())
                .NormalizeWhitespace(indentation: "", eol: " ").ToString();
            lines.Add(clause.Kind.ToLowerInvariant() + " " + expression);
        }

        return string.Concat(lines.Select(line => "/* " + Escape(line) + " */\n"));

        static IEnumerable<string> ParameterNames(IParameterSymbol parameter) =>
            ProductShape.Get(parameter.Type) is { } type
                ? type.Fields.Select((field, i) => $"arg{parameter.Ordinal}_item{i + 1} = {parameter.Name}.{field.Name}")
                : [$"arg{parameter.Ordinal} = {parameter.Name}"];
    }

    private string Parameter(CilType type, int ordinal)
    {
        if (type.IsTuple)
        {
            return string.Join(", ", Enumerable.Range(0, type.Fields.Count)
                .Select(i => $"{CType(type.Fields[i])} arg{ordinal}_item{i + 1}"));
        }

        string name = CType(type.Element);
        string modifier = type.Kind == CilKind.ReadOnlySpan ? "const " : "";
        return type.IsSpan
            ? $"{modifier}{name} *arg{ordinal}, int32_t arg{ordinal}_length"
            : $"{name} arg{ordinal}";
    }

    private string CType(SignatureTypeCode type) => type switch
    {
        SignatureTypeCode.Boolean => "bool",
        SignatureTypeCode.SByte => "int8_t",
        SignatureTypeCode.Byte => "uint8_t",
        SignatureTypeCode.Int16 => "int16_t",
        SignatureTypeCode.UInt16 or SignatureTypeCode.Char => "uint16_t",
        SignatureTypeCode.Int32 => "int32_t",
        SignatureTypeCode.UInt32 => "uint32_t",
        SignatureTypeCode.Int64 => "int64_t",
        SignatureTypeCode.UInt64 => "uint64_t",
        SignatureTypeCode.Void => "void",
        _ => throw Unsupported($"Unsupported ABI type {type}.")
    };

    private void Narrow(int register, SignatureTypeCode type)
    {
        if (type is SignatureTypeCode.SByte or SignatureTypeCode.Byte or SignatureTypeCode.Boolean)
        {
            _code.Extend(false, register, register, 8, type == SignatureTypeCode.SByte);
        }
        else if (type is SignatureTypeCode.Int16 or SignatureTypeCode.UInt16 or SignatureTypeCode.Char)
        {
            _code.Extend(false, register, register, 16, type == SignatureTypeCode.Int16);
        }
    }

    private VerificationFailure Unsupported(string message) =>
        new("ZPH5001", message, _method.Location, "Use a supported leaf method and modeled Math intrinsics.");
}
