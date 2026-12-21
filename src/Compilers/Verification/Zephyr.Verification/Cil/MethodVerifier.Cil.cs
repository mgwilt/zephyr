using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection.Metadata;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using Microsoft.Z3;
using static System.Reflection.Metadata.ILOpCode;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private sealed class FrameState(State state, CilSlot[] arguments, CilSlot[] locals, bool guard = false)
    {
        public State State { get; } = state;
        public bool Guard { get; } = guard;
        public CilSlot[] Arguments { get; } = arguments;
        public CilSlot[] Locals { get; } = locals;
        public List<CilSlot> Stack { get; } = [];
        public LocalBlock? PendingBlock { get; set; }
        public int Offset { get; set; }

        public FrameState Branch(int target, BoolExpr condition)
        {
            var result = new FrameState(State.Fork(condition), [.. Arguments], [.. Locals], Guard)
            {
                Offset = target,
                PendingBlock = PendingBlock
            };
            result.Stack.AddRange(Stack);
            return result;
        }
    }

    private FrameState InitialFrame(State state, CilBody body, bool guard = false)
    {
        // CilImage requires .locals init. A Debug build may materialize a
        // short-circuit test in a Boolean temporary before branching to the
        // use of a pattern variable. The assignment can be skipped on the
        // other path, where the initial value is null or an empty span.
        State entry = state.Fork();
        CilSlot[] locals = body.Locals.Select(type =>
            type.IsScalar ? (CilSlot)Z.MkBV(0, StackWidth(type.Element)) :
            type.IsTuple ? InitialTuple(type) :
            type.IsBound ? TypedSlot(DefaultBound(type), type) :
            type.IsSpan || type.Kind == CilKind.Array ? DefaultBuffer(entry, type) : default).ToArray();
        return new FrameState(entry, CilArguments(state), locals, guard);
    }

    private CilSlot DefaultBuffer(State state, CilType type)
    {
        Word element = CilWord(type.Element);
        if (type.Kind == CilKind.Array)
        {
            return TypedSlot(NullArray(element, state), type);
        }

        EnsureMemory(state, element);
        return new CilSlot(null, type, new BufferView(element, Z.MkBV(0, 64), Z.MkBV(0, 32), Z.MkTrue(), false));
    }

    public string VerifyCil(CilImage image)
    {
        CilBody body = image.Read(_method);
        Dictionary<int, CilInstruction> instructions = CilInstruction.Decode(body, _method, allowLoop: _sourceLoops.Count != 0);
        StartLayer("cil");
        FrameState initial = InitialFrame(_entry, body);
        Dictionary<int, LoopMapping[]> loops = MatchCilLoops(body, instructions,
            _options.NativeTarget != null ? image.NativeDescriptors(body, instructions) : []);
        CheckInlineStorage(body, instructions);
        ExploreCil(initial, body, instructions, image, loops);
        foreach (LoopMapping loop in loops.Values.SelectMany(group => group))
        {
            ExploreCil(ArbitraryIteration(loop, body), body, instructions, image, loops);
        }

        return Convert.ToHexStringLower(SHA256.HashData(body.Bytes.AsSpan()));
    }

    private void ExploreCil(FrameState initial, CilBody body, Dictionary<int, CilInstruction> instructions,
        CilImage image, Dictionary<int, LoopMapping[]> loops)
    {
        var pending = new Stack<FrameState>();
        pending.Push(initial);
        bool first = true;
        while (pending.TryPop(out FrameState? frame))
        {
            while (true)
            {
                _cancellation.ThrowIfCancellationRequested();
                if (!first && loops.TryGetValue(frame.Offset, out LoopMapping[]? choices))
                {
                    MatchLoopState(frame, choices);
                    break;
                }

                first = false;
                if (!instructions.TryGetValue(frame.Offset, out CilInstruction instruction))
                {
                    throw CilImage.Unsupported(_method, "Control escaped the method body.");
                }

                frame.Offset = instruction.Next;
                if (instruction.Code is Ldstr or Ldnull or Newobj &&
                    TryExecuteThrow(instruction, frame, body.MaxStack, instructions, image))
                {
                    break;
                }

                if (frame.Guard && CheckGuardInstruction(instruction, frame, body, instructions, image))
                {
                    break;
                }

                if (ExecuteCil(instruction, frame, body.Locals, pending, image))
                {
                    break;
                }

                if (frame.Stack.Count > body.MaxStack)
                {
                    throw CilImage.Unsupported(_method, "The evaluation stack exceeds maxstack.");
                }
            }
        }
    }

    // Returns true when this path has terminated.
    private bool ExecuteCil(CilInstruction instruction, FrameState frame, ImmutableArray<CilType> localTypes,
        Stack<FrameState> pending, CilImage image)
    {
        ILOpCode op = instruction.Code;
        int index = (int)instruction.Operand;
        List<CilSlot> stack = frame.Stack;
        State state = frame.State;
        Location location = _method.Location;
        VerificationFailure Invalid(string detail) =>
            CilImage.Unsupported(_method, $"{detail} at IL_{instruction.Offset:x4} ({op}).");

        CilSlot PopSlot()
        {
            if (stack.Count == 0)
            {
                throw Invalid("Empty evaluation stack");
            }

            CilSlot value = stack[^1];
            stack.RemoveAt(stack.Count - 1);
            return value;
        }

        BitVecExpr Pop() => PopSlot().Bits ?? throw Invalid("Expected a scalar");

        Value PopTyped(SignatureTypeCode type)
        {
            CilSlot operand = PopSlot();
            BitVecExpr bits = operand.Bits ?? throw Invalid("Expected a scalar");
            Value value = FromStack(bits, type);
            if (type == SignatureTypeCode.Boolean)
            {
                _prover.Prove(state, Z.MkBVULE(bits, Z.MkBV(1, 32)), "ZPH4002",
                    $"CIL at IL_{instruction.Offset:x4} can produce a noncanonical Boolean.", location);
            }

            return value.Type is { } word && word.Width == bits.SortSize && word.Signed == operand.ExactSigned
                ? value with { Exact = operand.Exact } : value;
        }

        void Branch(int target, BoolExpr condition)
        {
            CountPath(location);
            pending.Push(frame.Branch(target, condition));
            Assume(state, Z.MkNot(condition));
        }

        Value PopValue(CilType type) => type.IsScalar ? PopTyped(type.Element) :
            type.IsTuple ? new Value(Tuple: RequireTuple(PopSlot(), type)) :
            type.IsBound ? new Value(Bounds: RequireBound(PopSlot(), type)) :
            Value.View(RequireReference(PopSlot(), type, state).View!);

        switch (op)
        {
            case Nop:
                break;
            case Ldnull:
                stack.Add(new CilSlot(null, new CilType(default, CilKind.Null)));
                break;
            case Newarr:
                if (frame.Guard || image.ArrayType(index) is not { } arrayType ||
                    Pop() is not { SortSize: 32 } elements)
                {
                    throw Invalid("Expected a one-dimensional integer array and a 32-bit element count");
                }

                CheckAllocation(location);
                stack.Add(TypedSlot(ZeroArray(state, CilWord(arrayType.Element), elements, location), arrayType));
                break;
            case Ldlen:
                CilSlot array = PopSlot();
                if (array is not { Type.Kind: CilKind.Array, View: { } buffer })
                {
                    throw Invalid("Expected an array");
                }

                RequirePresent(state, buffer, location);
                stack.Add(buffer.Length);
                break;
            case >= Ldelem_i1 and <= Ldelem_i8 or >= Stelem_i1 and <= Stelem_i8:
            case >= Ldind_i1 and <= Ldind_i8 or >= Stind_i1 and <= Stind_i8:
                ExecuteElement(op, frame, PopSlot);
                break;
            case >= Ldarg_0 and <= Ldarg_3:
            case Ldarg or Ldarg_s or Ldarga or Ldarga_s or Starg or Starg_s:
                index = op is >= Ldarg_0 and <= Ldarg_3 ? op - Ldarg_0 : index;
                if ((uint)index >= frame.Arguments.Length)
                {
                    throw Invalid("Invalid argument slot");
                }

                if (op is Starg or Starg_s)
                {
                    if (frame.Arguments[index].View != null)
                    {
                        throw Invalid("Cannot rebind buffer arguments");
                    }

                    CilType argumentType = CilImage.ParameterType(_method.Symbol.Parameters[index].Type)!.Value;
                    frame.Arguments[index] = TypedSlot(PopValue(argumentType), argumentType);
                }
                else if (op is Ldarga or Ldarga_s)
                {
                    CilSlot parameter = frame.Arguments[index];
                    if (parameter.Type.IsTuple)
                    {
                        stack.Add(new CilSlot(null, parameter.Type.Address, TupleAddress: new TupleAddress(true, index)));
                        break;
                    }

                    if (!parameter.Type.IsSpan)
                    {
                        throw Invalid("Expected the address of a span");
                    }

                    stack.Add(parameter with { Type = parameter.Type.Address });
                }
                else
                {
                    stack.Add(frame.Arguments[index]);
                }

                break;
            case >= Ldloc_0 and <= Stloc_3:
            case Ldloc or Ldloc_s or Ldloca or Ldloca_s or Stloc or Stloc_s:
                index = instruction.LocalSlot;
                if ((uint)index >= frame.Locals.Length)
                {
                    throw Invalid("Invalid local slot");
                }

                if (localTypes[index].Kind == CilKind.InlineArray)
                {
                    if (frame.Guard || op is not (Ldloca or Ldloca_s))
                    {
                        throw Invalid("Expected the address of local inline storage");
                    }

                    stack.Add(new CilSlot(null, localTypes[index].Address, LocalAddress: index));
                }
                else if (op is >= Stloc_0 and <= Stloc_3 or Stloc or Stloc_s)
                {
                    CilType type = localTypes[index];
                    if (type.Kind == CilKind.ReadOnlySpan && stack.Count != 0 &&
                        stack[^1] is { StaticData: not null } constant && constant.Type == type)
                    {
                        frame.Locals[index] = PopSlot();
                        break;
                    }

                    frame.Locals[index] = type.IsScalar || type.IsTuple || type.IsBound
                        ? TypedSlot(PopValue(type), type) : RequireReference(PopSlot(), type, state);
                }
                else if (op is Ldloca or Ldloca_s)
                {
                    if (localTypes[index].IsScalar)
                    {
                        // Record deconstruction and BinaryPrimitives.TryRead
                        // consume addresses of matching scalar out locals.
                        stack.Add(new CilSlot(null, localTypes[index] with { Kind = CilKind.OutAddress }, LocalAddress: index));
                        break;
                    }

                    if (localTypes[index].IsTuple)
                    {
                        stack.Add(new CilSlot(null, localTypes[index].Address, TupleAddress: new TupleAddress(false, index)));
                        break;
                    }

                    if (!localTypes[index].IsSpan && !localTypes[index].IsBound)
                    {
                        throw Invalid("Unsupported local address");
                    }

                    stack.Add(new CilSlot(null, localTypes[index].Address, LocalAddress: index));
                }
                else
                {
                    CilSlot local = frame.Locals[index];
                    stack.Add(localTypes[index].IsScalar || localTypes[index].IsTuple || localTypes[index].IsBound
                        ? local : RequireReference(local, localTypes[index], state));
                }

                break;
            case >= Ldc_i4_m1 and <= Ldc_i4_8:
                stack.Add(_numbers.Constant((int)op - (int)Ldc_i4_0, Word.Int32).Bits);
                break;
            case Ldc_i4 or Ldc_i4_s or Ldc_i8:
                stack.Add(_numbers.Constant(instruction.Operand, op == Ldc_i8 ? Word.UInt64 : Word.Int32).Bits);
                break;
            case Dup:
                CilSlot top = PopSlot();
                stack.Add(top);
                stack.Add(top);
                break;
            case ILOpCode.Pop:
                PopSlot();
                break;
            case Initobj:
                if (image.BoundType(index) is { } bound)
                {
                    BoundTarget(frame, PopSlot(), bound) = TypedSlot(DefaultBound(bound), bound);
                    break;
                }

                if (image.TupleType(index) is { } tuple)
                {
                    TupleTarget(frame, PopSlot(), tuple) = InitialTuple(tuple);
                    break;
                }

                if (image.LocalBufferType(index) is not { } empty ||
                    PopSlot() is not { LocalAddress: int slot } address || address.Type != empty.Address)
                {
                    throw Invalid("Expected a local span or inline array");
                }

                if (empty.Kind == CilKind.InlineArray)
                {
                    InitializeInlineArray(frame, slot, empty);
                }
                else
                {
                    frame.Locals[slot] = DefaultBuffer(state, empty);
                }

                break;
            case Ldsflda or Ldtoken:
                // Guards may take the address of checked, read-only UTF-8
                // data. An initializer handle must stay in the kernel.
                if (frame.Guard && op == Ldtoken)
                {
                    throw Invalid("An entry guard cannot initialize an array");
                }

                CilKind dataKind = op == Ldtoken ? CilKind.DataHandle : CilKind.DataAddress;
                stack.Add(new CilSlot(null, new CilType(default, dataKind), StaticData: image.ReadData(index, _method)));
                break;
            case Initblk or Cpblk:
                InitializeBlock(frame, op, index, PopSlot);
                break;
            case Conv_i:
                if (frame.PendingBlock == null || Pop() is not { SortSize: 32 } offset)
                {
                    throw Invalid("Expected a local initializer offset");
                }

                _prover.Prove(state, Z.MkBVSGE(offset, Z.MkBV(0, 32)), "ZPH2005",
                    "A stack offset may be negative.", location);
                stack.Add(new CilSlot(null, new CilType(default, CilKind.LocalOffset), Index: offset));
                break;
            case Conv_u:
                if (Pop() is not { SortSize: 32 } length)
                {
                    throw Invalid("Expected a 32-bit allocation size");
                }

                stack.Add(new CilSlot(null, new CilType(default, CilKind.AllocationSize), Index: length));
                break;
            case Localloc:
                if (stack.Count != 1 || frame.PendingBlock != null ||
                    PopSlot() is not { Type.Kind: CilKind.AllocationSize, Index: { } size })
                {
                    throw Invalid("Expected a single stack allocation size");
                }

                frame.PendingBlock = new LocalBlock(size, []);
                stack.Add(new CilSlot(null, new CilType(default, CilKind.LocalPointer), Index: Z.MkBV(0, 32)));
                break;
            case Ldfld or Ldflda or Stfld:
                (CilType owner, int field) = image.ResolveTupleField(index, _method);
                ExecuteTupleField(op, owner, field, frame, PopSlot, PopTyped);
                break;
            case Newobj or Call when image.ResolveBoundMember(index) is { } boundMember:
                ExecuteBoundMember(boundMember, op, frame, PopSlot, PopValue);
                break;
            case Newobj or Call when image.ResolveTupleConstructor(index) is { } tupleType:
                CilSlot created = ConstructTuple(tupleType, PopTyped);
                if (op == Newobj)
                {
                    stack.Add(created);
                }
                else
                {
                    TupleTarget(frame, PopSlot(), tupleType) = created;
                }

                break;
            case Call when image.ResolveRecordMember(index) is { } member:
                ExecuteRecordMember(member, frame, PopSlot, PopTyped);
                break;
            case Newobj when image.ResolveSpan(index) is { Name: ".ctor", ByReference: true } singleton:
                CreateSingletonSpan(frame, singleton.Owner, PopSlot(), instruction.Offset);
                break;
            case Newobj or Call when image.ResolveSpan(index) is
            { Name: ".ctor", Count: 1 or 3, ByReference: false } arrayConstructor:
                ExecuteArraySpan(new ArraySpan(arrayConstructor.Owner,
                    arrayConstructor.Count == 3 ? BoundMember.Int32 : null, arrayConstructor.Count == 3),
                    frame, PopSlot, PopValue, assign: op == Call);
                break;
            case Newobj or Call when image.ResolveSpan(index) is
            { Name: ".ctor", Count: 2, Owner.Kind: CilKind.ReadOnlySpan } literal:
                if (CilWord(literal.Owner.Element).Width != 8 ||
                    PopSlot().Bits is not { SortSize: 32 } count ||
                    PopSlot() is not { Type.Kind: CilKind.DataAddress, StaticData: { } data })
                {
                    throw Invalid("Expected a read-only byte literal and exact element count");
                }

                if (count is BitVecNum byteCount)
                {
                    data = data.LiteralBytes(literal.Owner, byteCount.UInt);
                }

                StoreSpan(frame, LiteralSpan(state, literal.Owner, data, count), PopSlot, assign: op == Call);
                break;
            case Newobj when image.ResolveSpan(index) is { Name: ".ctor", Count: 2, Owner.Kind: CilKind.Span } constructor:
                CreateStackSpan(frame, constructor.Owner, PopSlot);
                break;
            case Neg:
                stack.Add(Z.MkBVNeg(Pop()));
                break;
            case Not:
                stack.Add(Z.MkBVNot(Pop()));
                break;
            case Br:
                frame.Offset = index;
                break;
            case Brtrue or Brfalse:
                CilSlot test = PopSlot();
                BoolExpr zero = test switch
                {
                    { Bits: { } bits } => Z.MkEq(bits, Z.MkBV(0, bits.SortSize)),
                    { Type.Kind: CilKind.Array, View: { } view } => Z.MkNot(view.Present),
                    { Type.Kind: CilKind.Null } => Z.MkTrue(),
                    _ => throw Invalid("Expected a scalar or array in a conditional branch")
                };
                Branch(index, op == Brfalse ? zero : Z.MkNot(zero));
                break;
            case Switch:
                BitVecExpr selector = Pop();
                if (selector.SortSize != 32)
                {
                    throw Invalid("Non-i4 switch index");
                }

                for (int i = 0; i < instruction.Targets!.Length; i++)
                {
                    Branch(instruction.Targets[i], Z.MkEq(selector, Z.MkBV(i, 32)));
                }

                break;
            case >= Beq and <= Blt_un:
            case >= Ceq and <= Clt_un:
            case >= Add and <= Shr_un:
            case >= Add_ovf and <= Sub_ovf_un:
                CilSlot right = PopSlot();
                CilSlot left = PopSlot();
                if (left.Type.Kind is CilKind.AllocationSize or CilKind.LocalPointer or CilKind.LocalOffset)
                {
                    stack.Add(LocalOffset(frame, op, left, right));
                    break;
                }

                Value binary = left.Bits != null && right.Bits != null
                    ? CilBinary(op, state, left, right, location)
                    : CompareReferences(op, left, right);
                if (op.IsBranch())
                {
                    Branch(index, binary.Condition);
                }
                else
                {
                    stack.Add(PushScalar(binary));
                }

                break;
            case >= Conv_i1 and <= Conv_i8 or Conv_u4 or Conv_u8 or Conv_u2 or Conv_u1:
            case >= Conv_ovf_i1_un and <= Conv_ovf_u8_un:
            case >= Conv_ovf_i1 and <= Conv_ovf_u8:
                stack.Add(ConvertCil(state, Pop(), op, location));
                break;
            case Call:
                ExecuteCilCall(index, image, frame, PopSlot, PopValue);
                break;
            case Ret:
                CilType returnType = CilImage.ParameterType(_method.Symbol.ReturnType)!.Value;
                Value? result = _method.Symbol.ReturnsVoid ? null : PopValue(returnType);
                if (stack.Count != 0 || frame.PendingBlock != null)
                {
                    throw Invalid("Nonempty stack or incomplete local buffer at return");
                }

                CheckExit(state, result, location, fromCil: true);
                if (_eliminatedLoops)
                {
                    CompareLoopExits(state, result, instruction.Offset);
                    return true;
                }

                CompareReturn(state, result, "ZPH4002",
                    $"CIL at IL_{instruction.Offset:x4} can differ from the source result or memory.",
                    "Ensure the assembly and source are from the same compilation.");
                return true;
            default:
                throw Invalid("Unsupported opcode");
        }

        return false;
    }
}
