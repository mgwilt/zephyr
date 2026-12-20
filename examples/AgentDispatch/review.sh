#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."

p=examples/AgentDispatch
mkdir -p artifacts
out="$(mktemp -d artifacts/agent-dispatch.XXXXXXXX)"
echo "Candidate, counterexample and review evidence are in $out"

# Keep the reviewed file and contract lock unchanged.
cp "$p/Policy/Dispatch.zcs" "$out/"
git apply --directory="$out" "$p/table.patch"
candidate="$out/Dispatch.zcs"
lock="$p/contracts.lock.json"

# Accidentally treating the last grant as immediate approval must fail.
sed 's/Verdict.Allow, Verdict.Review]/Verdict.Allow, Verdict.Allow]/' "$candidate" > "$out/Unchecked.zcs"
status=0
./zephyr verify "$out/Unchecked.zcs" --il --all --lock "$lock" --format agent > "$out/rejected.json" || status=$?
if [[ $status -ne 1 ]] || ! grep -Fq 'ZPH2001' "$out/rejected.json"; then
    cat "$out/rejected.json" >&2
    echo 'Expected the automatic publication to violate the postcondition.' >&2
    exit 1
fi
cat "$out/rejected.json"

# Compare the candidate CIL with the reviewed source even for outputs that
# a contract might leave open. Then certify the candidate DLL separately.
./zephyr compare "$p/Policy" "$candidate" --all --lock "$lock" --report "$out/comparison.json"
./zephyr build "$candidate" --all --il --lock "$lock" -o "$out/Policy.dll" \
    --evidence "$out/policy.json" --certificate "$out/policy.rup.json"
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll \
    "$out/policy.json" "$out/policy.rup.json" --binary "$out/Policy.dll" --lock "$lock"
