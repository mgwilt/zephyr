# Localize an invalid retry charge

A host classifies pending calls. The byte `1` means that a retry is approved. Every other tag means skip. Each approved retry uses one slot. [RunBudget](RunBudget.zcs) computes how many slots to issue, up to the budget. The [reviewed contract](contracts.lock.json) requires the **exact** smaller of the number of approvals and the budget. Always returning zero would violate it.

Give a coding agent the [broken revision](../Counterexamples/RefinedBudget.zcs). Ask it to fix the first invalid transition while retaining the method signature and reviewed contract.

```sh
p=examples/AgentQuotas
./zephyr verify examples/Counterexamples/RefinedBudget.zcs --lock "$p/contracts.lock.json" --json
```

Exit code 1 is expected. Inspect the `ZPH2019` diagnostic. Its primary location is `spent++`. The related location is the predicate on `spent`. The witness contains `$local.spent` after the increment and `$local.budget`. A concrete reproduction is one approved call with zero slots available. The wrong guard admits the call when the two values are equal.

An agent can use a `refined` declaration to keep an intermediate constraint explicit while changing the loop. The verifier checks the initializer and all updates and carries the predicate across iterations. Here the loop invariant tracks the exact number granted so far. Changing `<=` to `<` in the dispatch guard repairs the policy. The predicate and invariant are erased during compilation.

```sh
./zephyr verify "$p" --all --target linux-x64 --lock "$p/contracts.lock.json" \
  --evidence artifacts/quotas.proof.json --certificate artifacts/quotas.cert.json
./zephyr replay "$p" --all --target linux-x64 --lock "$p/contracts.lock.json" \
  --evidence artifacts/quotas.proof.json --certificate artifacts/quotas.cert.json
```

A lock protects the public specification. The local refinement is editable, so keep critical guarantees in `ensures`. The host is responsible for classifying calls, enforcing unique dispatch and updating a shared budget atomically.
