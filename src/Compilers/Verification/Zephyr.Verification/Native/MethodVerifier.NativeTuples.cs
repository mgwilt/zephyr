using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    // Derive offsets from the source element widths independently of the
    // lowering. Both supported ABIs return this class of naturally aligned
    // integer aggregates in the first one or two integer result registers.
    private Value ReadNativeTuple(Machine machine, NativeLayout layout)
    {
        var tuple = (INamedTypeSymbol)_method.Symbol.ReturnType;
        ProductShape product = ProductShape.Get(tuple)!;
        var fields = ImmutableArray.CreateBuilder<Value>(product.Fields.Length);
        uint next = 0;
        foreach (ProductShape.Component field in product.Fields)
        {
            Word? word = Word.From(field.Type);
            uint width = word?.Width ?? 8;
            uint start = (next + width - 1) / width * width;
            next = start + width;
            if (next > 128)
            {
                throw NativeFailure("A tuple result would require an indirect return.");
            }

            int register = start < 64 ? 0 : layout.SecondResult;
            BitVecExpr bits = Z.MkExtract(start % 64 + width - 1, start % 64, machine.Registers[register]);
            if (word != null)
            {
                fields.Add(Value.Number(bits, word.Value));
            }
            else
            {
                _prover.Prove(machine.State, Z.MkBVULE(bits, Z.MkBV(1, 8)), "ZPH5002",
                    $"The result field '{field.Name}' can contain a noncanonical Boolean.", _method.Location);
                fields.Add(Value.Boolean(Z.MkEq(bits, Z.MkBV(1, 8))));
            }
        }

        return new Value(Tuple: new TupleValue(fields.MoveToImmutable(), tuple));
    }
}
