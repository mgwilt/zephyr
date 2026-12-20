#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."

p=examples/AgentTelemetry
source_file="$p/Policy/Dashboard.zcs"
mkdir -p artifacts
out="$(mktemp -d artifacts/agent-telemetry.XXXXXXXX)"
echo "Proposals, counterexamples and proofs are in $out"
review=(--all --checked --lock "$p/contracts.lock.json")

reject() {
    local name="$1" code="$2" status=0
    shift 2
    ./zephyr "$@" "${review[@]}" --format agent > "$out/$name.json" || status=$?
    cat "$out/$name.json"
    if [[ $status != 1 ]] || ! grep -Fq "\"code\":\"$code\"" "$out/$name.json"; then
        echo "Expected $code for $name" >&2
        exit 1
    fi
}

# The palette still satisfies the range and denial guarantees. A private
# request number now decides between two otherwise acceptable colors.
sed 's/return 2;/return item.RequestId == 42 ? (byte)7 : (byte)2;/' "$source_file" > "$out/Leak.zcs"
reject Leak ZPH2021 verify "$out/Leak.zcs" --il
grep -Fq '"$other.item.RequestId"' "$out/Leak.json"
grep -Fq '"code":"ZPH1008"' "$out/Leak.json"

# An agent can make that implementation verify by declaring the ID public.
# Check this locally, then try both forms of review against the original.
sed -e 's/depends on Category(item);/depends on (Category(item), item.RequestId);/' \
    -e 's/Ok: item.Allowed \&\& item.Succeeded);/Ok: item.Allowed \&\& item.Succeeded, item.RequestId);/' \
    "$out/Leak.zcs" > "$out/Wide.zcs"
./zephyr verify "$out/Wide.zcs" --all --checked --il
reject Lock ZPH3001 verify "$out/Wide.zcs" --il
reject Widen ZPH3009 refine "$p/Policy" "$out/Wide.zcs" --il

# A uniform new color for all read requests preserves the approved
# dependency. Only a task requiring exact behavior forbids this change.
sed 's/return 2;/return 7;/' "$source_file" > "$out/Palette.zcs"
./zephyr refine "$p/Policy" "$out/Palette.zcs" "${review[@]}" --il
reject Behavior ZPH4002 compare "$p/Policy" "$out/Palette.zcs"

args=("$out/Palette.zcs" "${review[@]}" --target linux-x64 --bindings "$out/Dashboard.g.cs"
      --evidence "$out/sample.json" --certificate "$out/sample.rup.json")
./zephyr native "${args[@]}" -o "$out/sample.o"
./zephyr replay "${args[@]}" --binary "$out/sample.o"
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll "$out/sample.json" "$out/sample.rup.json" \
    --binary "$out/sample.o" --bindings "$out/Dashboard.g.cs" --lock "$p/contracts.lock.json"
