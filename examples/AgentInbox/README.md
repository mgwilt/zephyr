# Audit a stream of agent requests

A worker receives chunks of bytes from a tool transport. One read might contain half a request. Another might contain three. The audit sink should learn only which kind of request arrived. A proposed parser change must preserve both the record boundaries and the exact name of the tool.

From the repository root, after `./build.sh` or `build.cmd`, try the [streaming host](Inbox.cs).

```sh
printf 'read project notes\napply_patch\tproposal 7\nread.more hidden\nread incomplete' |
  dotnet run --project examples/AgentInbox -c Release --no-build -- --stdin
```

```text
Read
Review
Reject
Reject
```

The host prints one fixed category per complete line. It rejects a remaining partial line at end of input. It never invokes a tool. `Review` means a patch request needs review. Authentication, argument validation, authorization and execution belong to the application.

## What Zephyr checks

Five methods in [Records.zcs](Policy/Records.zcs) own the byte-level decisions. The [reviewed lock](contracts.lock.json) covers their signatures, contracts, effects and the values of `AuditEvent`.

| Method | Guarantee |
| --- | --- |
| `ReadyBytes` | The returned prefix ends at the **last** LF. The suffix has no complete record. With no LF it returns zero. |
| `NextBytes` | Under the precondition that the input contains LF, consume through the **first** LF. The result is positive and in bounds. `NextBytesChecked` rejects a missing terminator. |
| `Separator` | Return the first space or tab, or −1. An argument may contain additional separators. |
| `SingleLine` | Accept exactly nonempty byte sequences without NUL, CR or LF. |
| `Classify` | Return `Read` for `read` and `Review` for `apply_patch`, each followed by a space or tab and at least one argument byte. Reject every other line. The postconditions identify the exact separator offsets independently of the implementation's search. |

The transport separates records with LF. A CR before LF therefore causes rejection. Comparison is bytewise and case-sensitive. Payloads are opaque, so a space can itself be an argument byte. UTF-8 validation and normalization are outside the policy.

The ordinary C# host limits a line to 4,096 bytes before LF. On overflow it discards through the terminator to avoid accepting the suffix as a new command. It clears its working buffer between records and forwards only an enum. Zephyr checks the five methods above. The host, its input stream, its logging behavior and its chunk assembly are tested separately.

## Review an agent's patch

```sh
./examples/AgentInbox/review.sh
```

The script writes proposals and reports into a new directory under `artifacts/`. Each rejected proposal keeps the original contract. Read the compact `zephyr.agent/v1` response and turn its witness into a regression test.

| Report | Proposed change | What breaks |
| --- | --- | --- |
| `Short.json` | Release through the first LF | On two consecutive LFs, the suffix still contains a complete request. |
| `Merge.json` | Consume through the last LF | The same two bytes produce a result of 2. The first terminator at index 0 was skipped. |
| `Split.json` | Choose the last separator | A tab followed by a space can move the split past the first delimiter. `ZPH1008` also blocks the dependent classifier. |
| `Prefix.json` | Replace equality with a prefix test | A request such as `read.more x` would be recorded as a read. |

The repair checks the exact token length before testing each prefix. `compare` checks the five methods against the original behavior. The script then compiles the repair to a Linux x64 object, replays the evidence and runs `zephyr-check` with the object, generated bindings and reviewed lock. A reviewer can inspect `Repair.zcs`, `comparison.json` and `review.json` in the output directory. See [independent checks](../../docs/certificates.md) for what the certificate covers.

## Run the checks separately

```sh
p=examples/AgentInbox
./zephyr verify "$p/Policy" --all --checked --il --lock "$p/contracts.lock.json" --format agent
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll \
    artifacts/reports/inbox-Release.proof.json artifacts/reports/inbox-Release.rup.json \
    --binary artifacts/bin/AgentInbox/release/AgentInbox.dll --lock "$p/contracts.lock.json"
dotnet run --project examples/AgentInbox -c Release --no-build
```

The [test harness](Program.cs) checks every sequence of up to six bytes over a six-symbol alphabet and every single-byte substitution in two valid requests. It tries every pair of chunk boundaries in a stream with a multibyte character, empty and malformed lines and a split final request. It also covers the maximum length, recovery after overflow and repeated end-of-input notifications.

The [managed native client](../NativeClient/Program.cs) exercises the generated guard. The [C client](../Native/check.c) places the beginning and end of buffers against inaccessible pages and supplies the precondition itself. See [native searches](../../docs/native.md#span-searches).
