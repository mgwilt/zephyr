# Share a tool budget across projects

An agent is changing [Reservations](Runner/Reservations.zcs). The owner of [ToolBudget](Policy/ToolBudget.zcs) requires human approval, a positive request of at most 250,000 tokens, and sufficient remaining balance. The reservation must leave a refused request untouched. The [reviewed lock](Runner/contracts.lock.json) covers the caller, the debit operation, both admission models and the `Balance` [refinement](../../docs/language.md#named-refinements). A single declaration in the producer gives `Reserve` its input and output bounds across the assembly boundary.

```sh
dotnet build examples/AgentLibraries/Runner -c Release
dotnet run --project examples/AgentLibraries/Runner -c Release --no-build
```

The policy uses `ZephyrExport`. The runner sets `ZephyrVerified="true"` on its ordinary `ProjectReference`. Each build rechecks the producer and consumer including their emitted CIL. Inspect `artifacts/reports/agent-libraries-Release.json` for dependency names, locations and proof obligations. The console program exercises six representative calls. Its Boolean approval input comes from the host. Authenticating approvals and persisting the budget are host responsibilities.

## Review a proposed edit

The same graph can be checked without invoking MSBuild on a submitted project. The following commands use only the two source files and the CLI's own references. Keep `*.dll.zephyr.json` private because [export includes the source](../../docs/build.md#verified-project-references).

```sh
p=examples/AgentLibraries
out=artifacts/agent-libraries
./zephyr build "$p/Policy/ToolBudget.zcs" --export -o "$out/AgentPolicy.dll"
./zephyr verify "$p/Runner/Reservations.zcs" --library "$out/AgentPolicy.dll" \
  --lock "$p/Runner/contracts.lock.json" --evidence "$out/review.json" -v
./zephyr replay "$p/Runner/Reservations.zcs" --library "$out/AgentPolicy.dll" \
  --lock "$p/Runner/contracts.lock.json" --evidence "$out/review.json"
```

Suppose the agent replaces the admission rule with a balance check. Generate the candidate under `artifacts` so the projects stay unchanged. The final command should fail with `ZPH2002`. The diagnostic points to the call, reports a witness and identifies the policy's missing requirement.

```sh
sed 's/if (!ToolBudget.CanRun(approved, remaining, requested))/if (requested > remaining)/' \
  "$p/Runner/Reservations.zcs" > "$out/SkippedApproval.zcs"
./zephyr verify "$out/SkippedApproval.zcs" --library "$out/AgentPolicy.dll" \
  --lock "$p/Runner/contracts.lock.json" --json
```

Restoring the guard proves the conditions required by `Debit`. Removing the relevant clause from the policy also changes the reviewed lock. Keep the lock and verifier under independent review.
