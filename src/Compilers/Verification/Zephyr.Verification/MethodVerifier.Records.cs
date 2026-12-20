using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    internal static int RecordIndex(IPropertyReferenceOperation property)
    {
        if (property.Instance is { Type: { } type } && ProductShape.Get(type) is { IsRecord: true } record &&
            SymbolEqualityComparer.Default.Equals(type, property.Property.ContainingType))
        {
            for (int i = 0; i < record.Fields.Length; i++)
            {
                if (record.Fields[i].Name == property.Property.Name)
                {
                    return i;
                }
            }
        }

        throw VerificationFailure.Unsupported(property, "Expected a positional record property.");
    }

    private static bool IsRecordDeconstructor(ISymbol member, ITypeSymbol? type) =>
        member is IMethodSymbol { Name: "Deconstruct", IsStatic: false } method &&
        ProductShape.Get(type) is { IsRecord: true } shape &&
        SymbolEqualityComparer.Default.Equals(method.ContainingType, type) &&
        method.Parameters.Length == shape.Fields.Length;

    // Both object initializers and with expressions mutate a fresh copy.
    // Each RHS reads the original bindings and runs in the written order.
    private Value InitializeRecord(Value source, IObjectOrCollectionInitializerOperation initializer,
        State state, Frame? frame)
    {
        if (source.Tuple is not { } tuple || ProductShape.Get(initializer.Type) is not { IsRecord: true })
        {
            throw VerificationFailure.Unsupported(initializer);
        }

        var fields = tuple.Items.ToBuilder();
        foreach (IOperation update in initializer.Initializers)
        {
            if (update is not ISimpleAssignmentOperation
                {
                    Target: IPropertyReferenceOperation
                    {
                        Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ImplicitReceiver }
                    } target,
                    IsRef: false
                } assignment)
            {
                throw VerificationFailure.Unsupported(update, "Initialize a positional record property.");
            }

            fields[RecordIndex(target)] = Eval(assignment.Value, state, frame);
        }

        return new Value(Tuple: tuple with { Items = fields.MoveToImmutable() });
    }
}
