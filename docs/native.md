# Arm64 and x64 leaf libraries

Zephyr checks the final instruction bytes it emits for kernels using integers, Booleans, enums, tuples, records and spans. It produces a relocatable object and matching C header. There is no dependency on the CLR in the resulting code. Zephyr still needs .NET, Roslyn and Z3 to compile and verify it.

```sh
./zephyr native examples/Native --target osx-arm64 --all \
  -o artifacts/admission.o --evidence artifacts/admission.proof.json
./zephyr replay examples/Native --target osx-arm64 --all \
  --binary artifacts/admission.o --evidence artifacts/admission.proof.json
```

Use `linux-arm64` or `linux-x64` for little-endian ELF64 and `osx-arm64` for Mach-O. The CLI defaults to `osx-arm64` on macOS, `linux-x64` on x64 Linux and `linux-arm64` elsewhere. Specify the target explicitly for reproducibility. The command also writes `artifacts/admission.h`. `verify --target …` performs the same checks without emitting files. Supply `--binary FILE.o` to demand byte equality with a fresh object.

During development, `./zephyr watch examples/AgentPolicies --target linux-x64 --all -o artifacts/policies.o --json` rebuilds the object as you save. An edit to [Available](../examples/AgentPolicies/ContextBudget.zcs) rechecks that method and `Admit`, which embeds it. A managed build can reuse the proof of `Admit` if the contract remains stable. See [proof reuse](verification.md#incremental-checks-and-evidence).

## Standalone Linux commands

Use `native --exe` to build a status-only command with no libc, dynamic interpreter, managed runtime or external linker. [AgentLabel](../examples/AgentLabel/README.md) checks the full language of artifact labels a coding agent may propose. The same binary can run in a small Linux container.

```sh
./zephyr native examples/AgentLabel --target linux-x64 --exe \
  --lock examples/AgentLabel/contracts.lock.json -o artifacts/label.elf \
  --evidence artifacts/label.proof.json
./zephyr replay examples/AgentLabel --target linux-x64 --exe \
  --lock examples/AgentLabel/contracts.lock.json --binary artifacts/label.elf \
  --evidence artifacts/label.proof.json
```

Choose `linux-x64` or `linux-arm64`. A command needs one `[Total] static verified byte Main(ReadOnlySpan<byte> argument)` without preconditions. It may use verified models and private `[Total, NoAlloc]` helpers. All ordinary methods must opt into verification. The compiler binds C# as a library, verifies its CIL and expands calls into the entry function. The only executable user code is this verified function. Binding generation is reserved for library objects.

The [ELF writer](../src/Compilers/Native/Zephyr.Native/NativeObjectFile.Executable.cs) produces a position-independent image with one read/execute segment and a non-executable stack request. An [independent reader](../src/Compilers/Verification/Zephyr.Verification/Native/LinuxImage.cs) checks the headers, segment properties, exact startup instruction forms, branch destinations, argument slot, usage error, exit syscall and placement of the validated function. The [scan proof](../src/Compilers/Verification/Zephyr.Verification/Native/MethodVerifier.Linux.cs) proves the initial index is valid, every fetch stays within the NUL-terminated string, continuing steps make progress, and the resulting span excludes the terminator and satisfies the verified function's domain. A length that overflows a nonnegative signed 32-bit count takes the usage error path. JSON reports include `nativeEntryPoint` with the startup range and SHA-256, `nativeExecutableSha256` for the complete image and `linux-entry` obligations. Replay checks these against the requested file.

The adapter accepts exactly one argument after the executable name. It returns status 64 on a usage error. An empty argument is a valid zero-length span. There is no text decoding. The function's byte result is the process status. This relies on Linux [process startup](https://github.com/torvalds/linux/blob/master/fs/binfmt_elf.c), [argument storage](https://man7.org/linux/man-pages/man2/execve.2.html), [ELF loading](https://gabi.xinuos.com/elf/07-pheader.html) and [exit semantics](https://man7.org/linux/man-pages/man2/_exit.2.html). The initial thread must have a valid ABI stack and a stable, untagged argument string below address 2⁶³, disjoint from call scratch space. Startup recognition and its connection to the scan model remain trusted. The Linux kernel and hardware are outside the check.

## Calling a kernel from .NET

The [managed client](../examples/NativeClient) sends a proposed edit through the same approval policy used by the verified library. It catches stale approvals before a write, scans a transcript, copies the first record to stack storage and flattens control characters in place. It checks aliasing, alignment, empty buffers, signed statuses, UTF-16 code units and the unsigned sequence boundary. Run `dotnet run -c Release --project examples/NativeClient`. A local build on a supported target needs `cc` to link the shared library. On other hosts the example checks that the generated client rejects the unsupported platform before loading a library.

The [SDK native mode](build.md#native-projects) handles compilation, binding generation, linking and publishing. For direct use, include `--bindings` on both generation and replay.

```sh
./zephyr native examples/NativeBuffers --target linux-arm64 --all \
  -o artifacts/records.o --bindings artifacts/Records.g.cs \
  --evidence artifacts/records.proof.json
./zephyr replay examples/NativeBuffers --target linux-arm64 --all \
  --binary artifacts/records.o --bindings artifacts/Records.g.cs \
  --evidence artifacts/records.proof.json
```

On Linux with the matching architecture, link with `cc -shared artifacts/records.o -o librecords.so`. For macOS, use `osx-arm64` in both commands and `cc -dynamiclib artifacts/records.o -o librecords.dylib`. Put the library next to the managed application and compile the generated C# file there with `AllowUnsafeBlocks` enabled. The object stem becomes the import name. Use a simple ASCII stem with letters, numbers, underscores, periods or hyphens.

The public methods on `Zephyr.Generated.NativeMethods` take ordinary C# arguments including named tuples, positional records and scoped spans. The [generated implementation](../src/Compilers/Verification/Zephyr.Verification/Native/ManagedBindings.cs) checks the platform, pins the spans with [fixed](https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/statements/fixed), checks storage shape and evaluates the declared preconditions and exclusivity requirements. A failed argument check throws `ArgumentException` before entering the kernel. A private [LibraryImport](https://learn.microsoft.com/en-us/dotnet/standard/native-interop/pinvoke-source-generation) method uses the C ABI. The generator accepts executable scalar, tuple, record and span guards, including calls to verified models. The [quantified guard rules](language.md#quantified-guards) cover `AllEqual` and selected single-element predicates. An unsupported precondition, such as an index-dependent `ForAll`, fails generation with `ZPH5004`.

Replay compares the requested bindings byte for byte with a fresh generation and checks their digest in the archive. An edited file yields `ZPH5005`. This detects drift. Zephyr checks the generated source before writing it. The .NET interop implementation, application, linker and deployed shared library remain trusted. Keep the deployment directory under the application's control. Callers must provide valid live spans with no concurrent mutation. Checking length and alignment cannot establish the lifetime of arbitrary storage created by unsafe code.

## Calling convention

Each verified method becomes a C export named `zephyr_Namespace_Type_Method`. The header gives the exact integer widths, argument order and return type. C# access modifiers do not hide native exports. Names must be representable as ASCII C identifiers. Duplicate exports such as overloads are rejected.

**The C caller must establish the source preconditions.** A managed `CheckedEntryPoint` wrapper is not exported to native code. For example, `zephyr_Native_Admission_Reserve(capacity, spent, requested)` requires nonnegative integers with `spent <= capacity`. The result cannot exceed either the request or the available capacity.

The header comments map `arg0`, `arg1` and subsequent arguments to their C# names. They show the declared preconditions, exclusive spans and allowed writes. A span consumes two argument slots, a pointer followed by a signed 32-bit element count. The pointer for `ReadOnlySpan<T>` is `const T *`. For example, to [find the first newline](../examples/NativeBuffers/Scanner.zcs) in a byte buffer, compile `./zephyr native examples/NativeBuffers -o artifacts/records.o` and use the accompanying header.

```c
#include "records.h"

int32_t first_line_break(void)
{
    const uint8_t data[] = { 'a', '\n', 'b', '\n' };
    return zephyr_NativeBuffers_Scanner_FirstMarker(data, 4, '\n'); /* 1 */
}
```

Supply a nonnegative count, aligned untagged pointers, contiguous live storage of the indicated element type and write access for modified regions. An empty span may have a null pointer. The one-past-end address must fit a 64-bit pointer, with abstract element positions below 2⁶³. Honor separation and `exclusive` requirements, and prevent concurrent mutation. The verifier models these obligations as assumptions about the caller. It cannot discover a dangling pointer or a false length in external code.

[Named refinements](language.md#named-refinements) use the ABI of the underlying value. For [AgentAllowance](../examples/AgentAllowance), `Within<budget>` contributes one `int32_t` argument. The generated managed caller checks the predicate, including the live bound. A direct C caller must establish it before entering the kernel.

### Enum mapping

The C header documents each enum and uses the corresponding fixed-width integer in the ABI. This avoids depending on a C compiler's enum width. For example, [AgentDispatch](../examples/AgentDispatch) passes a 16-bit signed tool number, an 8-bit unsigned grant and an 8-bit signed verdict. Unnamed values retain their original bits. Argument validation follows the declared predicates.

[Managed bindings](../src/Compilers/Verification/Zephyr.Verification/Native/ManagedBindings.Enums.cs) generate a separate `Zephyr.Generated.NativeEnums` type containing public enums. Names join the namespace, enclosing types and declared name with underscores. The generated type preserves named constants, aliases, underlying width and `[Flags]`. Use `using Verdict = Zephyr.Generated.NativeEnums.AgentDispatch_Verdict;` in a client. The wrapper casts to the precise storage type at the private import and pins a span of enum values directly. Colliding generated names produce `ZPH5004`. The managed types are distinct from the original project's types.

### Tuple layout

Each argument tuple becomes a sequence of scalar parameters in declaration order. For example, `(int Tokens, int Slots) pool` contributes `int32_t arg0_item1, int32_t arg0_item2`. A tuple of two fields followed by a span uses four of the eight slots. The header maps these positions to the original field names. Inside a function, copies have value semantics. Local field references used by deconstruction refer to a specific slot and never become machine pointers.

Each result is a naturally aligned C struct named after its export with a `_result` suffix. Use the generated header without changing packing. The [scheduler](../examples/AgentDecisions) accepts a pool of 100 tokens, three slots, host approval and an estimate of 25.

```c
#include "plan.h"
#include <assert.h>

void check_reservation(void)
{
    struct zephyr_AgentDecisions_Planner_Reserve_result step =
        zephyr_AgentDecisions_Planner_Reserve(100, 3, true, 25);
    assert(step.item1 && step.item2 == 25);      /* Run, Charge */
    assert(step.item3 == 75 && step.item4 == 2); /* Tokens, Slots */
}
```

For [a receipt](../examples/NativeTuples/Receipt.zcs), the offsets in bytes of `bool`, `sbyte`, `char`, `uint` and `long` are 0, 1, 2, 4 and 8. The result occupies 16 bytes. The integer registers are `x0` then `x1` on Arm64 and `rax` then `rdx` on x64. Padding has no value semantics. Boolean fields must be 0 or 1. A result requiring more than 16 bytes with padding needs an indirect return and fails with `ZPH5001`.

The public C# binding accepts and returns named tuples. A private [sequential struct](https://learn.microsoft.com/en-us/dotnet/standard/native-interop/customize-struct-marshalling) carries the ABI result, with `byte` for a Boolean and `ushort` for a UTF-16 code unit. No assumption about the CLR's in-memory `ValueTuple` layout crosses this boundary.

### Record layout

For [positional records](language.md#positional-records) the C ABI uses the same field order and scalar widths as for [tuples](#tuple-layout). Each declared property contributes one argument slot. The header names each property in a comment. The generated managed client exposes a corresponding type under `Zephyr.Generated.NativeRecords`. Its name includes the declaring namespace and enclosing types, with underscores as separators. The wrapper reads individual properties on input and reconstructs a record from the result fields. A native client can use the generated type without compiling the kernel sources.

The [lease policy](../examples/AgentLeases) returns a 16-byte record. The worker ID starts at byte 0, the generation at 8, attempts at 12, state at 14 and the Boolean charge flag at 15. `Restart` uses eight input slots, including the new approval. The C client checks the layout using `sizeof` and `offsetof`. See [binding tests](../tests/Zephyr.Tests/NativeRecordTests.cs) for mixed-width fields, generated guards and name collisions.

### Binding validation

Zephyr [binds the completed C# file](../src/Compilers/Verification/Zephyr.Verification/Native/BindingValidator.cs) in isolation against framework references. It permits missing partial implementations (`CS8795`) only for expected private imports. It uses Roslyn's [argument bindings](https://learn.microsoft.com/en-us/dotnet/api/microsoft.codeanalysis.operations.iargumentoperation) and [declared symbols](https://learn.microsoft.com/en-us/dotnet/api/microsoft.codeanalysis.csharp.csharpextensions.getdeclaredsymbol) to check the result.

* [Signature checks](../src/Compilers/Verification/Zephyr.Verification/Native/BindingValidator.Signatures.cs) compare the library and entry point, search policy, public API, enum members, field order, widths, pointer types and layout.
* [Body checks](../src/Compilers/Verification/Zephyr.Verification/Native/BindingValidator.Body.cs) recognize the platform and storage tests, fixed blocks and literal exceptions. The [call checker](../src/Compilers/Verification/Zephyr.Verification/Native/BindingValidator.Calls.cs) follows each argument, pointer, length and result field through its conversion.
* On supported platforms with valid pinned storage, [symbolic verification](../src/Compilers/Verification/Zephyr.Verification/Native/MethodVerifier.Bindings.cs) proves the bound preconditions reject exactly the inputs outside the source domain. The `binding` layer includes these obligations (`ZPH5008`) and any safety checks on the predicates themselves. [Tests](../tests/Zephyr.Tests/BindingValidationTests.cs) substitute unsafe guards, swapped fields, different calls and equivalent predicates.

This covers the generated source before the consumer runs `LibraryImportGenerator`. The SDK's generated interop code, CIL, JIT, linker, deployed library identity and actual platform behavior at this boundary still need trusted tooling and testing. [Managed checked entry points](verification.md#checked-managed-entry-points) have a separate CIL validation path.

### Supported kernels

* Static methods can accept integers, Booleans, enums, flat tuples, positional records and spans of one common integer storage type. A method can return a scalar, a tuple, a record or `void`. A span supports indexing, length, emptiness, read-only conversion and slices. A span local must keep the same backing parameter, [fixed local buffer](#fixed-local-buffers) or [constant table](#constant-tables). Specifications may describe logical snapshots.
* The backend accepts branches, sequential loops and [nested loops](../examples/AgentPermissions) with scalar, tuple, record and span locals, including `foreach` over a [borrowed slice](../examples/AgentHandoff/Envelope.zcs). It expands selected integral `Math` operations, [models](../examples/AgentRules/Review.zcs) and loop-free `[Total, NoAlloc]` static helpers inline. Helpers can take scalar, tuple, record or span arguments, modify permitted buffers and return a scalar, a tuple, a record or `void`. Each inline body has private branch labels and shares the register budget with its caller. Executable array operations, stack frames, recursion, calls requiring a machine stack and arbitrary pointers are outside this backend.

The caller first has to prove its contract using only the declared guarantees of each ordinary helper. The [additional source pass](../src/Compilers/Verification/Zephyr.Verification/Native/MethodVerifier.Inlining.cs) then expands the bound bodies, checks return coverage and combines the possible results and memory effects. Reports label these obligations `expanded-source`. Native validation compares decoded instructions with this concrete behavior. For example, [Prepare](../examples/AgentHandoff/Envelope.zcs) uses `WriteHeader` through a borrowed view. Both the helper and the expanded caller have to preserve the payload.

In a method with slices, two 32-bit slots describe a span local's element offset and length. Full views created directly over fixed local storage can omit the descriptor. Slices compose offsets relative to the original argument, local allocation or table. The decoder checks every effective address in bytes, including the element-width scale. Loop obligations cover descriptor values at entry and on each back edge. Direct aliases without slicing reuse the argument registers.

Each exported function has up to eight argument slots. The lowerer can name 126 slots for parameters, locals and temporary values, plus a scratch register. A [preliminary allocation](../src/Compilers/Native/Zephyr.Native/Arm64/Assembler.VirtualRegisters.cs) compacts a large frame into 30 instruction slots using [liveness](../src/Compilers/Native/Zephyr.Native/Arm64/Assembler.Liveness.cs) across branches and loop edges. The same pass feeds the x64 backend. Loops can carry at most 17 argument and local slots. The [allocator](../src/Compilers/Native/Zephyr.Native/Arm64/Assembler.Registers.cs) reuses registers for temporaries that are never live together. If it cannot fit the program into 18 volatile registers, the native build fails.

### Fixed local buffers

Use `Span<T> batch = stackalloc T[count];` with a positive constant count, or initialize every element in the declaration. In [TrySchedule](../examples/AgentBatch) four input bytes are captured before publishing a permutation to a possibly overlapping output. In [Preview](../examples/Native/WorkQueue.zcs) a loop copies eight signed job IDs into four words. The method returns the job that would occupy a given position after exchanging the first and selected jobs. It leaves caller storage untouched.

The [lowerer](../src/Compilers/Verification/Zephyr.Verification/Arm64/Arm64Lowerer.Buffers.cs) packs integral elements into 64-bit slots. An allocation starts on a word boundary. The total limit is 17 words, at most 136 bytes. Arguments, locals and temporary values compete for available registers, so a smaller program can still exceed the budget. Dynamic sizes and unsupported layouts fail with `ZPH5001`. The backend emits no pointer to the local storage. A local span can be sliced, passed to a supported inline helper, copied, filled, cleared, searched or compared. Byte views also support binary fields. Copies between overlapping windows preserve the original input.

The [source and CIL checks](verification.md#mutable-stack-storage) require initialization before a read, even if a machine register happens to contain zero. At a native loop guard the [validator](../src/Compilers/Verification/Zephyr.Verification/Native/MethodVerifier.NativeLoops.cs) reconstructs each live element from the decoded registers or spill slots. Every field and caller write must match the same source transition. The [mutation tests](../tests/Zephyr.Tests/NativeStackBufferTests.cs) change a word selection on each architecture and a loop store whose result would be invisible at return. Loops carrying this storage use scalar instructions.

### Constant tables

Use a small `ReadOnlySpan<T>` collection expression for a fixed policy. For example, [RetryDelayMs](../examples/Native/Admission.zcs) indexes eleven `ushort` delays. Its contract states the exponential rule and cap independently of the numbers in the table.

```csharp
[Total, NoAlloc, Pure]
public static verified ushort RetryDelayMs(byte attempt)
    ensures result == (attempt >= 10 ? 60000 : 100 << attempt);
{
    ReadOnlySpan<ushort> delay = [100, 200, 400, 800, 1600, 3200, 6400, 12800, 25600, 51200, 60000];
    return delay[Math.Min((int)attempt, delay.Length - 1)];
}
```

The [CIL check](verification.md#fixed-span-storage) first validates the embedded bytes. Then the [lowerer](../src/Compilers/Verification/Zephyr.Verification/Arm64/Arm64Lowerer.Tables.cs) places up to eight bytes at a time into instruction immediates. A lookup selects a word, shifts the element into place and applies its signed or unsigned interpretation. The [encoder](../src/Compilers/Verification/Zephyr.Verification/Verified/TableEncoding.zcs) has its own proof. The native validator decodes the emitted instructions and compares their behavior with the source. [Tests](../tests/Zephyr.Tests/NativeTableTests.cs) flip a bit in an immediate on each architecture, even for a method with no postcondition.

Tables support indexing, slicing, [searches](#span-searches), `foreach`, `CopyTo`, `TryCopyTo` and inlined helpers. Byte tables also support binary field reads. These rules apply to [UTF-8 literals](language.md#utf-8-literals), including concatenations. Code size grows with table length at each lookup. Use a span argument for large data sets. Mutable span literals and tables with runtime elements still need the managed path.

### Span comparisons

The [lowerer](../src/Compilers/Verification/Zephyr.Verification/Arm64/Arm64Lowerer.SpanComparisons.cs) checks the lengths before the first load. A short fixed byte pattern uses complete loads of eight, four, two or one byte. The [verified load planner](../src/Compilers/Verification/Zephyr.Verification/Verified/TableEncoding.zcs) has to stay inside the remaining interval. For example, the seven bytes in `REVIEW\n` need loads of four, two and one. Wider elements use their own width. A short slice of a table can also stop at its runtime length.

For two variable-length views, the loop visits the selected windows from the end. A match decrements the count. A mismatch sets it to -1. Zero means every element matched. The [loop validator](../src/Compilers/Verification/Zephyr.Verification/Native/MethodVerifier.NativeBulk.cs) checks one arbitrary positive remaining count, arbitrary register contents for temporary values and arbitrary memory. It proves the corresponding element offsets, the transition and the exact back edge. The loop must issue no stores. For a table operand the validator derives the comparison from the decoded immediates and proves independence from scratch values. At exit the resulting predicate must agree with the C# method.

The [mutation tests](../tests/Zephyr.Tests/NativeSpanComparisonTests.cs) reverse the mismatch condition, change the loop exit and replace an equality test with a length bound. The [C client](../examples/Native/check.c) checks the last accessible byte of a page. Runtime depends on the data. This comparison offers no timing guarantee.

### Span searches

The [lowerer](../src/Compilers/Verification/Zephyr.Verification/Arm64/Arm64Lowerer.SpanSearches.cs) emits a scalar loop for the [supported framework searches](language.md#span-searches) on both architectures. An empty view skips the loop. With `r` elements remaining in a view of length `n`, a forward scan inspects `n - r` and a reverse scan inspects `r - 1`. Keys are compared at the element width. Range comparisons sign-extend narrow signed keys and elements. Unsigned elements and `char` use unsigned ordering. An exclusion search continues while the item belongs to the set or interval. A miss leaves `r - 1` and a hit leaves `-r`. Only a positive count repeats. At exit a negative value identifies the matching position. Zero represents exhaustion.

The [validator](../src/Compilers/Verification/Zephyr.Verification/Native/MethodVerifier.NativeBulk.cs) derives the read position, stop test and counter transition from the decoded operations. For an arbitrary positive remaining count it checks the load, rules out writes, checks the branch condition and proves the transition independent of temporary registers. It reconstructs the first stop in traversal order on the unchanged entry memory. For packed tables, the decoded lookup can use only registers. A method mixing comparisons with searches can also contain a comparison that exits with a fixed negative marker. The validator preserves its exact value.

The [position proof](../src/Compilers/Verification/Zephyr.Verification/Symbolic/Prover.Search.cs) can replace the final register arithmetic with a search index only after checking equality for every possible result, including −1. A second search can then use that index to compute a slice. The final result and memory must still match the C# implementation. [Mutation tests](../tests/Zephyr.Tests/NativeSpanSearchTests.cs) reverse the traversal or a conditional instruction without changing the source. The [C tests](../examples/Native/check.c) place [inbox records](../examples/AgentInbox) and [approval batches](../examples/AgentPlan) against guard pages. They also compare a signed reverse range search with an independent forward loop.

### Overlapping span operations

The [outbox](../examples/AgentOutbox) shifts pending jobs right within one buffer. Its [countdown loops](../examples/AgentOutbox/Policy/Pending.zcs) go through the usual loop mapping at the CIL and machine levels. The [bulk implementation](../examples/AgentOutbox/Bulk/Pending.zcs) instead uses a span operation with its own decoded loop. Both must preserve every unread job. The [C client](../examples/Native/check.c) compares the result to `memmove` at both ends of a guarded page.

The [tool output example](../examples/AgentStream) uses `Clear`, `Fill`, `CopyTo` and `TryCopyTo`. The [lowerer](../src/Compilers/Verification/Zephyr.Verification/Arm64/Arm64Lowerer.Bulk.cs) expands these into scalar loops without calls to a runtime library. An empty operation skips memory access. `TryCopyTo` returns false before writing when the destination is short. `CopyTo` requires a proof that the destination fits. When copying between caller buffers, the code compares the effective start addresses, including slice offsets and element width. It visits the last element first when the destination starts above the source.

These cycles have no corresponding CIL loop. The [validator](../src/Compilers/Verification/Zephyr.Verification/Native/MethodVerifier.NativeBulk.cs) identifies a straight-line body with a single conditional back edge and no jumps into its interior. It checks the decoded instructions with arbitrary memory, scratch registers and a remaining count between 1 and the initial count. Each step must decrease the counter by one and repeat exactly while work remains. Each step writes one element. The entire destination must have write permission.

* With a load, the store must preserve all the loaded bits. Both accesses must use the same relative index in their respective windows.
* Without a load, the stored bits must depend only on the position and the entry state. This covers a constant fill and a copy from a packed table. The validator substitutes an arbitrary cell's position for the counter and proves the inferred expression at the current store. For a fixed copy of up to 32 constant elements, each side independently computes a lookup by position. The machine proof still checks that the decoded store yields the selected element for every iteration, including the last. At exit it checks the resulting memory against the C# operation. A [test](../tests/Zephyr.Tests/NativeTableTests.cs) corrupts a table entry used by a loop without a postcondition.

The copy rule relies on aligned, nonwrapping spans of the same element type. For an ascending copy, the destination must start at or below the source. All earlier writes are then below the current read. The reverse ordering gives the symmetric guarantee for a descending copy. For an arbitrary earlier iteration, the validator also proves the effective destination element differs from the current source element. This permits a single update from the pre-copy memory. The validator compares the resulting memory and return value with the source. The [instruction tests](../tests/Zephyr.Tests/NativeBulkTests.cs) reverse the overlap test, change a stored value and corrupt loop branches. The [C client](../examples/Native/check.c) compares complete byte windows and [64-bit owner tables](../examples/NativeBuffers/Records.zcs) with `memmove`.

### Binary fields

The [binary field lowerer](../src/Compilers/Verification/Zephyr.Verification/Arm64/Arm64Lowerer.BinaryPrimitives.cs) uses unscaled byte indices for multi-byte [`BinaryPrimitives` operations](language.md#binary-fields). A failed `TryRead` or `TryWrite` skips the memory instruction. For a constant byte table, the emitter materializes the field directly. A dynamic slice can start between packed words, so it selects among complete byte windows. A short `TryRead` sets the output to zero. The [validator](../src/Compilers/Verification/Zephyr.Verification/Native/MethodVerifier.NativeBuffers.cs) widens the index before adding the size, checks the full transfer against the backing byte span and interprets the stored bytes in machine order.

All three targets are little-endian. For big-endian fields Arm64 uses [`REV`](https://www.scs.stanford.edu/~zyedidia/arm64/rev.html) or `REV16`. Linux x64 uses [`BSWAP`](https://www.felixcloutier.com/x86/bswap) or exchanges `AL` and `AH` for a halfword. The [instruction tests](../tests/Zephyr.Tests/NativeBinaryPrimitiveTests.cs) change the width, scale, byte order, permissions and short-buffer branch. The [runtime checks](../examples/Native/check.c) include fields at odd addresses and buffers that end immediately before inaccessible pages. These operations assume ordinary process memory that permits unaligned scalar access. Device memory and concurrent updates are outside the model.

### Machine state

Arm64 uses the first eight integer argument registers and volatile registers `x0` through `x17`. Linux x64 uses the six System V integer argument registers and up to two additional eight-byte slots above the return address. Scratch spills can use the leaf red zone below the stack pointer. The model assumes a standard ABI entry with valid stack and return address, and that the caller's supplied buffers cannot alias the return address, argument slots or red zone. No emitted instruction moves the stack pointer, modifies a callee-saved register or calls an external function.

The x64 checker treats unused argument bits, scratch registers and initial spill values as arbitrary. Reading a missing stack argument or writing to any caller slot fails decoding or validation. It models zero-extension on 32-bit register writes, partial-byte writes by `setcc` and full-width scaled indexes. A conditional instruction must use a live comparison. Each division needs a correctly extended double-width dividend, a nonzero divisor and a representable quotient. [Agent accounting](../examples/AgentAccounting/Charges.zcs) exercises eight counters, signed refunds and arithmetic shifts.

### Vectorized loops

The source stays scalar. [Instruction selection](../src/Compilers/Verification/Zephyr.Verification/Arm64/Arm64Lowerer.Blocks.cs) looks for a compatible loop after inlining, copy propagation and register allocation. There are no method-name checks or user assertions to enable an optimization. A different loop shape may keep its scalar code. A selected optimization must pass validation before the object can be written.

| Kernel | Machine operation | Required correspondence |
| --- | --- | --- |
| [Prefix copy](../examples/Buffers/Copy.zcs), [mask](../examples/AgentBufferReview/Reference.zcs), [clear](../examples/Buffers/Redaction.zcs) | Four 16-byte transfers, then individual vectors and scalar bytes | Consecutive addresses, enough space, exact fill value or matching reads, disjoint copy spans and untouched suffix |
| [Total charges and signed adjustments](../examples/AgentAccounting/Ledger.zcs) | Widen 16 words and add in 64-bit lanes | Match the input signedness, include every word once and advance the total and cursor together |
| [Line count](../examples/AgentEvents/Framing.zcs) | Compare 64 bytes with a literal and sum the match masks | The byte negation recovers the exact number of matches even for a batch of 64 newlines |
| [First delimiter](../examples/NativeBuffers/Scanner.zcs) | Compare 64 bytes with the argument and scan a packed mask | Select the first matching index or prove the entire skipped block has no match |

These operations use Arm Advanced SIMD or x64 SSE2. They require ordinary memory suitable for unaligned vector loads and stores. Input and output pointers still need the alignment of their declared element type. The entire input span must be readable. A delimiter at the first byte can lead to a read of the next 63 bytes within that span. Memory-mapped device registers and data with concurrent writers are outside the model.

The [copy and fill checker](../src/Compilers/Verification/Zephyr.Verification/Native/MethodVerifier.NativeBlocks.cs) records each transfer from the decoded address operands. The [Arm64](../src/Compilers/Verification/Zephyr.Verification/Arm64/Arm64Instruction.Reductions.cs) and [x64](../src/Compilers/Verification/Zephyr.Verification/X64/X64Instruction.Reductions.cs) decoders recognize complete straight-line groups for the other kernels. Branches cannot enter a group. The trusted semantics of each group specify its loads, registers, flags and lane operations. The [reduction checker](../src/Compilers/Verification/Zephyr.Verification/Native/MethodVerifier.NativeReductions.cs) checks widening or mask arithmetic and the resulting accumulator. The [search checker](../src/Compilers/Verification/Zephyr.Verification/Native/MethodVerifier.NativeSearch.cs) checks mask packing and both source transitions. Arm64 uses [LD4](https://www.scs.stanford.edu/~zyedidia/arm64/ld4_advsimd_mult.html) to de-interleave the bytes, then reverses the mask bits and counts leading zeros. x64 collects four [byte masks](https://www.felixcloutier.com/x86/pmovmskb). The decoder requires an explicit replacement for the undefined [BSF](https://www.felixcloutier.com/x86/bsf) result on zero.

All full-block paths prove the complete extent fits, including the final byte. They also check one iteration at an arbitrary scalar position, with just the scalar bounds. The scalar invariant supplies induction through the block. Registers carrying other live values must remain consistent. A short tail uses ordinary scalar validation. The exact instruction summaries, the induction rule and the connection between decoded bytes and formulas are part of Zephyr's trusted implementation. The [standalone certificate checker](certificates.md) can independently check the generated formulas.

## Validation pipeline

1. Roslyn binds the C# operations and emits a managed library in memory. Source and CIL verification establish safety and behavior for the input domain.
2. The [lowerer](../src/Compilers/Verification/Zephyr.Verification/Arm64/Arm64Lowerer.cs) maps CIL stack values, parameters and locals to registers, compiles branches and checks the shape of each join.
3. The [Arm64 encoder](../src/Compilers/Native/Zephyr.Native/Arm64/Assembler.cs) propagates copies, [folds small immediates and redundant extensions](../src/Compilers/Native/Zephyr.Native/Arm64/Assembler.Simplification.cs), removes dead writes using liveness across loop edges, folds returns and resolves branch offsets. The [branch pass](../src/Compilers/Native/Zephyr.Native/Arm64/Assembler.Branches.cs) threads tests of inlined Boolean results when each predecessor already determines the outcome or has equivalent live condition flags. At each loop guard the allocator preserves all parameters and the union of source-visible locals across CIL mappings. Ordinary liveness also keeps any compiler temporary read after the guard.
   For Linux x64, [instruction selection](../src/Compilers/Verification/Zephyr.Verification/X64/X64Lowerer.cs) uses that optimized register program as input and an [x64 encoder](../src/Compilers/Native/Zephyr.Native/X64/Assembler.cs) emits the body.
4. Separate [A64](../src/Compilers/Verification/Zephyr.Verification/Arm64/Arm64Instruction.cs) and [x64](../src/Compilers/Verification/Zephyr.Verification/X64/X64Instruction.cs) decoders accept explicit opcode patterns and validate branch destinations. Only the final target bytes enter [symbolic execution](../src/Compilers/Verification/Zephyr.Verification/Native/MethodVerifier.Native.cs). It starts with arbitrary unused register bits and no known condition flags. The [memory checker](../src/Compilers/Verification/Zephyr.Verification/Native/MethodVerifier.NativeBuffers.cs) checks each load and store for access width, scaled byte address, bounds and write permissions.
5. The [loop checker](../src/Compilers/Verification/Zephyr.Verification/Native/MethodVerifier.NativeLoops.cs) proves register and store agreement on entry to each guard and after an arbitrary iteration. Each reachable return must satisfy the ABI extension rules, agree with the source result and memory, and fulfill the original postconditions.
6. The object writer packages the bytes without relocations. It checks the code ranges against the validated instruction sequences and exposes the file offset, size and SHA-256 digest for every function in the JSON report.

This models the integer subset of the [Arm procedure call standard](https://github.com/ARM-software/abi-aa/blob/main/aapcs64/aapcs64.rst) and the relevant [A64 instructions](https://developer.arm.com/documentation/ddi0602/latest/). For x64 the references are the [System V AMD64 ABI](https://gitlab.com/x86-psABIs/x86-64-ABI/-/blob/master/x86-64-ABI/low-level-sys-info.tex), the [Intel instruction set reference](https://www.intel.com/content/www/us/en/developer/articles/technical/intel-sdm.html) and the [ELF machine assignments](https://gabi.xinuos.com/elf/a-emachine.html). The decoders, instruction semantics, ABI model, object metadata, Z3 and compiler infrastructure remain trusted. The proof ends at the validated function bytes. External linking, loading, calling code, environmental faults, timing and microarchitectural behavior are outside it.

## Reproduce the native tests

Run `./eng/test-native.sh`. It compiles [batch scheduling](../examples/AgentBatch), [queue preview](../examples/Native/WorkQueue.zcs), [admission](../examples/Native/Admission.zcs), [tool policy](../examples/AgentPolicies/ToolPolicy.zcs), [patch review](../examples/AgentPolicies/PatchReview.cs), [range arithmetic](../examples/ServiceKernels/Ranges.cs), [named bounds](../examples/AgentAllowance), [table-driven permission checks](../examples/AgentDispatch/README.md#replace-branches-with-a-lookup-table), [lease records](../examples/AgentLeases), [tuple scheduling](../examples/AgentDecisions), [mixed-width receipts](../examples/NativeTuples/Receipt.zcs) and span kernels for each target, then replays the archives against the objects and bindings. On Arm64 macOS it uses Xcode's Clang. On Arm64 or x64 Linux it uses `cc` or `CC`. Other hosts cross-check all three objects and skip the runtime step.

For lengths 0 through 273, the native client puts the final element against an [inaccessible page](https://man7.org/linux/man-pages/man2/mprotect.2.html). This catches an out-of-range read even if it leaves the right answer. Separate cases exercise every source and destination alignment modulo 16 for byte copies, repeated delimiters and extreme accounting values. The [block](../tests/Zephyr.Tests/NativeBlockTests.cs), [Arm64 reduction](../tests/Zephyr.Tests/NativeReductionTests.cs) and [x64 reduction](../tests/Zephyr.Tests/X64ReductionTests.cs) tests also change the actual code, including individual mask bits, strides, incomplete groups and branch targets. Run `./eng/benchmark-native.sh` for the [throughput comparison](performance.md#native-kernels).

The [C client](../examples/Native/check.c) checks the size and offsets of mixed-width result fields and compares the three scheduling operations with independent calculations. It compares the table-driven dispatcher against independent branches for all 16,777,216 tool and permission pairs. It also checks all 256 retry delays, 1,000 edge combinations and 100,000 generated inputs. It compares [first match](../examples/NativeBuffers/Scanner.zcs) with `memchr` and [prefix copy](../examples/Buffers/Copy.zcs) with `memcpy`. It checks nested permission scans against a byte membership table and compares a bounded retry count against an independent scalar calculation. It also checks [event framing](../examples/AgentEvents/Framing.zcs) including the exact line count. It checks complete buffers, untouched suffixes and guard bytes after masking, clearing and [flattening](../examples/NativeBuffers/Transcript.zcs). The [Arm64](../tests/Zephyr.Tests/Arm64Tests.cs) and [x64](../tests/Zephyr.Tests/X64Tests.cs) verifier tests also change individual instructions, including loop branches, element widths, index registers, stored values and write destinations.
