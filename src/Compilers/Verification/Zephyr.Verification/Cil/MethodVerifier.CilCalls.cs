using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Metadata;
using Microsoft.CodeAnalysis;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private readonly Dictionary<(string Method, int Output), FuncDecl> _functions = [];

    // For translation validation, identical deterministic calls in both programs
    // have identical outputs. Include view metadata, aliasing and the complete
    // input store. Distinct calls gain no constraints beyond the callee contract.
    private Expr CallOutput(MethodContract method, Value[] arguments, State initial, int output, Sort sort)
    {
        var inputs = new List<Expr>();
        foreach (Value argument in arguments)
        {
            if (argument.Buffer is { } buffer)
            {
                inputs.Add(buffer.Present);
                inputs.Add(buffer.Address);
                inputs.Add(buffer.LiteralBase ?? buffer.Address);
                inputs.Add(buffer.Length);
                inputs.Add(buffer.EmptyIdentity ?? buffer.Address);
                // A null or empty view exposes no cells. Its identity can still
                // matter for array equality, independently of the backing store.
                BitVecExpr zero = Z.MkBV(0, 32);
                inputs.Add(Z.MkITE(Z.MkEq(buffer.Length, zero), zero,
                    _prover.StoreIdentity(buffer.Snapshot ?? initial.Memory[buffer.Element])));
            }
            else if (argument.Tuple is { } tuple)
            {
                inputs.AddRange(tuple.Items.Select(item => item.Scalar!));
            }
            else if (argument.Scalar != null)
            {
                inputs.Add(argument.Scalar);
            }
            else
            {
                throw CilImage.Unsupported(_method, "A call has an unmodeled argument.");
            }
        }

        var key = (method.Name, output);
        if (!_functions.TryGetValue(key, out FuncDecl? function))
        {
            function = Z.MkFuncDecl(FreshName(method.Symbol.Name), inputs.Select(a => a.Sort).ToArray(), sort);
            _functions.Add(key, function);
        }

        return function.Apply(inputs.ToArray());
    }

    private Value? CallResult(MethodContract method, Value[] arguments, State initial, Location location)
    {
        if (method.Symbol.ReturnsVoid)
        {
            return null;
        }

        if (IsSpan(method.Symbol.ReturnType))
        {
            return Value.View(BorrowedView(method, initial)!);
        }

        Value fresh = FreshValue(method.Symbol.ReturnType, method.Symbol.Name, location);
        // A proved result dependency lets callers use a function of the
        // observation alone. Never assume the property being proved on a
        // recursive edge. A recursive call still has its unary contract.
        if (method.DependsOn is { } dependency && !ReferenceEquals(method, _method))
        {
            arguments = [Observe(method, dependency, initial)];
        }
        else if (!_options.CheckIntermediateLanguage)
        {
            return fresh;
        }

        // Memory outputs use nonnegative indices. A deterministic method can
        // return several independent fields, even when their sorts coincide.
        Value Output(Value field, int index) =>
            new(CallOutput(method, arguments, initial, -1 - index, field.Scalar!.Sort), field.Type);

        return fresh.Tuple is { } tuple
            ? new Value(Tuple: tuple with { Items = [.. tuple.Items.Select(Output)] })
            : Output(fresh, 0);
    }

    private void ExecuteCilCall(int index, CilImage image, FrameState frame,
        Func<CilSlot> pop, Func<CilType, Value> popValue)
    {
        State state = frame.State;
        List<CilSlot> stack = frame.Stack;
        Location location = _method.Location;
        if (frame.Guard && image.ResolveDisjoint(index, _method) is { } argument)
        {
            BufferView second = RequireReference(pop(), argument, state).View!;
            BufferView first = RequireReference(pop(), argument, state).View!;
            stack.Add(PushValue(Value.Boolean(Disjoint(first, second))));
            return;
        }

        if (image.ResolveSpanComparison(index) is { } comparison)
        {
            Value pattern = popValue(comparison.Pattern);
            BufferView input = RequireReference(pop(), comparison.Input, state).View!;
            stack.Add(PushValue(CompareSpan(comparison.Name, input, pattern, state, location, specification: false)));
            return;
        }

        if (image.ResolveSpanSearch(index) is { } search)
        {
            var items = new Value[search.Count];
            for (int i = items.Length - 1; i >= 0; i--)
            {
                items[i] = popValue(new CilType(search.Input.Element));
            }

            BufferView input = RequireReference(pop(), search.Input, state).View!;
            stack.Add(PushValue(SearchSpan(search, input, items, state, location, specification: false)));
            return;
        }

        if (image.ResolveArraySpan(index) is { } arraySpan)
        {
            ExecuteArraySpan(arraySpan, frame, pop, popValue);
            return;
        }

        if (image.IsArrayMaxLength(index))
        {
            stack.Add(Z.MkBV(Array.MaxLength, 32));
            return;
        }

        if (image.ResolveEmptyArray(index) is { } empty)
        {
            stack.Add(TypedSlot(EmptyArray(state, empty), empty));
            return;
        }

        if (!frame.Guard && image.IsInitializeArray(index))
        {
            InitializeArray(frame, pop);
            return;
        }

        if (!frame.Guard && image.ResolveEnumerableToArray(index) is { } copiedArray)
        {
            BufferView source = RequireReference(pop(), copiedArray, state).View!;
            stack.Add(TypedSlot(ToArray(state, source, location), copiedArray));
            return;
        }

        if (!frame.Guard && image.ResolveArrayRange(index) is { } arrayType)
        {
            ExecuteArrayRange(arrayType, frame, pop);
            return;
        }

        if (image.ResolveCreateSpan(index) is { } dataType)
        {
            if (frame.Guard || pop() is not { Type.Kind: CilKind.DataHandle, StaticData: { } data })
            {
                throw CilImage.Unsupported(_method, "Expected a compiler data field handle");
            }

            uint stride = CilWord(dataType.Element).Width / 8;
            if (data.Address % stride != 0 || data.Bytes.Length % stride != 0)
            {
                throw CilImage.Unsupported(_method, "An initializer field must contain aligned whole elements");
            }

            stack.Add(frame.PendingBlock == null
                ? LiteralSpan(state, dataType, data, Z.MkBV(data.Bytes.Length / stride, 32))
                : new CilSlot(null, dataType, StaticData: data));
            return;
        }

        if (!frame.Guard && image.ResolveInlineArray(index) is { } inline)
        {
            ExecuteInlineCall(inline, frame, popValue(BoundMember.Int32), pop());
            return;
        }

        if (image.ResolveSpan(index) is { } span)
        {
            ExecuteSpanCall(span, frame, pop);
            return;
        }

        if (image.ResolveBinaryPrimitive(index) is { } primitive)
        {
            ExecuteCilBinaryPrimitive(primitive, frame, pop, popValue);
            return;
        }

        if (image.DirectCall(index) is { } target)
        {
            var actual = new Value[target.Symbol.Parameters.Length];
            for (int i = actual.Length - 1; i >= 0; i--)
            {
                CilType type = CilImage.ParameterType(target.Symbol.Parameters[i].Type)!.Value;
                actual[i] = popValue(type);
            }

            Value value = ApplyContract(target, actual, state, location, standalone: target.Symbol.ReturnsVoid);
            if (!target.Symbol.ReturnsVoid)
            {
                stack.Add(TypedSlot(value, CilImage.ParameterType(target.Symbol.ReturnType)!.Value));
            }

            return;
        }

        (string name, CilSignature signature) = image.ResolveMath(index, _method);
        var arguments = new Value[signature.Parameters.Length];
        for (int i = arguments.Length - 1; i >= 0; i--)
        {
            arguments[i] = popValue(new CilType(signature.Parameters[i]));
        }

        Value returned = MathIntrinsic(name, arguments, state, location);
        if (signature.Result != SignatureTypeCode.Void)
        {
            stack.Add(PushValue(returned));
        }
    }

    private void ExecuteCilBinaryPrimitive(BinaryPrimitive primitive, FrameState frame,
        Func<CilSlot> pop, Func<CilType, Value> popValue)
    {
        int destination = -1;
        if (primitive.Operation == BinaryOperation.TryRead)
        {
            CilSlot address = pop();
            if (address.LocalAddress is not int local || address.Type != new CilType(primitive.Type, CilKind.OutAddress))
            {
                throw CilImage.Unsupported(_method, "TryRead requires a matching integer out local.");
            }

            destination = local;
        }

        Value second = primitive.Writes ? popValue(new CilType(primitive.Type)) : default;
        Value first = primitive.Operation == BinaryOperation.Reverse
            ? popValue(new CilType(primitive.Type))
            : popValue(new CilType(SignatureTypeCode.Byte, primitive.Writes ? CilKind.Span : CilKind.ReadOnlySpan));
        Value result = ExecuteBinaryPrimitive(primitive, frame.State, _method.Location, first, second, out Value output);
        if (destination >= 0)
        {
            frame.Locals[destination] = PushScalar(output);
        }

        if (primitive.Operation != BinaryOperation.Write)
        {
            frame.Stack.Add(PushValue(result));
        }
    }
}
