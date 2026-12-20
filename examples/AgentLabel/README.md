# Gate an agent's artifact label

An agent proposes a label for a review artifact. The team's accepted language is one to 32 lowercase ASCII letters, digits or underscores. [Label.zcs](Label.zcs) defines the character set once in `Allowed`. Its postcondition is an equivalence. Accepting every label, rejecting every label or checking only the first few bytes all violate it. The loop invariant describes the bytes already examined.

From the repository root on x64 Linux, build and check a standalone command.

```sh
p=examples/AgentLabel
out=artifacts/label
./zephyr native "$p" --target linux-x64 --exe --lock "$p/contracts.lock.json" \
  -o "$out.elf" --evidence "$out.proof.json"
./zephyr replay "$p" --target linux-x64 --exe --lock "$p/contracts.lock.json" \
  --binary "$out.elf" --evidence "$out.proof.json"
bash "$p/check.sh" "$out.elf"
```

For Arm64 Linux use `linux-arm64` in both commands. Compilation and replay work on the other supported development hosts. Only the target Linux machine runs the resulting file. On a copy made by a tool that drops executable permissions, restore owner execution with `chmod u+x artifacts/label.elf`.

A shell can pass a proposal as a single argument. The command only returns a status.

```sh
proposal='run_042'
if artifacts/label.elf "$proposal"; then
    printf 'Accepted label %s\n' "$proposal"
else
    status=$?
    printf 'Label check failed with status %d\n' "$status" >&2
    exit "$status"
fi
```

| Exit status | Meaning |
| --- | --- |
| 0 | The label belongs to the permitted set |
| 1 | The label violates the specification |
| 64 | Invocation error, including missing or extra arguments |

## Review exercise

Try accepting a dash inside the implementation while leaving the model unchanged. Verification must reject that edit. If the agent also changes `Allowed`, the [contract lock](contracts.lock.json) rejects the model change and its effect on `Main`. Treat this checked-in lock as an example and obtain a reviewed copy from a protected revision for real work.

Label syntax alone establishes no authority to publish an artifact. Leave ownership, destination selection, overwrite policy and publishing to the host. See [the native verification boundary](../../docs/native.md#standalone-linux-commands) for assumptions about argument storage and Linux process startup.
