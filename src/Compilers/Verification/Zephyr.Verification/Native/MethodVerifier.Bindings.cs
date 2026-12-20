using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    // The wrapper was bound from the completed output in another compilation.
    // Its parameters denote the very same logical inputs as the original
    // kernel, but only the kernel starts inside the required domain.
    internal void VerifyBinding(IMethodSymbol wrapper, ImmutableArray<IOperation> rejections)
    {
        PrepareInputs();
        State caller = _entry.Fork();
        AssumeRequirements();
        foreach (IParameterSymbol parameter in wrapper.Parameters)
        {
            caller.Bindings[parameter] = _entry.Bindings[_method.Symbol.Parameters[parameter.Ordinal]];
        }

        foreach (IOperation rejection in rejections)
        {
            BoolExpr rejected = Eval(rejection, caller, new Frame(caller)).Condition;
            _prover.Prove(caller.Fork(rejected), Z.MkNot(_entry.Path), "ZPH5008",
                "The generated binding can reject a valid input.", _method.Location, DiagnosticHelp.Explain("ZPH5008"));
            Assume(caller, Z.MkNot(rejected));
        }

        _prover.Prove(caller, _entry.Path, "ZPH5008",
            "The generated binding can invoke native code outside its required domain.", _method.Location,
            DiagnosticHelp.Explain("ZPH5008"));
    }
}
