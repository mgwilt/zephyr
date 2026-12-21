#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."

p=examples/AgentPlan
policy="$p/Policy/ApprovalBatch.zcs"
lock="$p/contracts.lock.json"
mkdir -p artifacts
out="$(mktemp -d artifacts/agent-plan.XXXXXXXX)"
echo "Proposals and evidence are in $out"

reject() {
    local edit="$1" code="$2" status=0
    ./zephyr verify "$out/$edit.zcs" --all --checked --il --lock "$lock" --format agent \
        > "$out/$edit.json" || status=$?
    cat "$out/$edit.json"
    if [[ $status != 1 ]] || ! grep -Fq "$code" "$out/$edit.json"; then
        echo "Expected $code for $edit" >&2
        exit 1
    fi
}

# Avoid a full scan. A valid position alone says nothing about the bytes.
sed 's/ || !Valid(decisions)//' "$policy" > "$out/Skip.zcs"
reject Skip ZPH2002

# Replace two comparisons with one. The wire format reserves zero.
sed 's/decision != 1 && decision != 2/decision > 2/' "$policy" > "$out/Zero.zcs"
reject Zero ZPH2009

# Keep validation and reject both ends of the invalid range.
sed 's/decision != 1 && decision != 2/decision is < 1 or > 2/' "$policy" > "$out/Repair.zcs"
args=("$out/Repair.zcs" --all --checked --lock "$lock" --evidence "$out/plan.json" --certificate "$out/plan.rup.json")
./zephyr build "${args[@]}" -o "$out/plan.dll"
./zephyr replay "${args[@]}" --il --binary "$out/plan.dll"
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll \
    "$out/plan.json" "$out/plan.rup.json" --binary "$out/plan.dll" --lock "$lock"

# Replace the loop with one search. A wider interval admits an unknown
# decision. Reversed endpoints cannot describe a portable search.
search="$p/Search/ApprovalBatch.zcs"
sed 's/ExceptInRange((byte)1, (byte)2)/ExceptInRange((byte)0, (byte)2)/' "$search" > "$out/Wider.zcs"
reject Wider ZPH2001
sed 's/ExceptInRange((byte)1, (byte)2)/ExceptInRange((byte)2, (byte)1)/' "$search" > "$out/Reversed.zcs"
reject Reversed ZPH2022
sed 's/ContainsAnyExceptInRange/ContainsAnyExcept/' "$search" > "$out/Set.zcs"
./zephyr compare "$policy" "$out/Set.zcs" --all --checked --lock "$lock" --report "$out/set.json"
args=("$policy" "$search" --all --checked --lock "$lock"
      --evidence "$out/range.proof.json" --certificate "$out/range.rup.json")
./zephyr compare "${args[@]}" -o "$out/search.dll" --report "$out/range.json" --format agent
./zephyr replay --compare "${args[@]}" --binary "$out/search.dll"
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll \
    "$out/range.proof.json" "$out/range.rup.json" --binary "$out/search.dll" --lock "$lock"

# An agent rolling the search back to a loop must justify the new cycle.
# Check the loop's own CIL and compare its exits with the reviewed search.
args=("$search" "$policy" --all --checked --lock "$lock"
      --evidence "$out/restore.proof.json" --certificate "$out/restore.rup.json")
./zephyr compare "${args[@]}" -o "$out/restore.dll"
./zephyr replay --compare "${args[@]}" --binary "$out/restore.dll"
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll \
    "$out/restore.proof.json" "$out/restore.rup.json" --binary "$out/restore.dll" --lock "$lock"

# Validate the optimized object together with its managed caller. The
# generated Approved guard must enforce the original quantified requirement.
args=("$search" --all --checked --target linux-x64 --lock "$lock" --bindings "$out/plan.g.cs"
      --evidence "$out/native.json" --certificate "$out/native.rup.json")
./zephyr native "${args[@]}" -o "$out/plan.o"
./zephyr replay "${args[@]}" --binary "$out/plan.o"
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll \
    "$out/native.json" "$out/native.rup.json" --binary "$out/plan.o" --bindings "$out/plan.g.cs" --lock "$lock"
