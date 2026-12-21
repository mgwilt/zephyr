#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."

p=examples/AgentBatch
lock="$p/contracts.lock.json"
mkdir -p artifacts
out="$(mktemp -d artifacts/agent-batch.XXXXXXXX)"
echo "Proposals and evidence are in $out"

reject() {
    local name="$1" code="$2" status=0
    ./zephyr verify "$out/$name.zcs" --all --checked --il --lock "$lock" --format agent \
        > "$out/$name.json" || status=$?
    cat "$out/$name.json"
    if [[ $status != 1 ]] || ! grep -Fq "$code" "$out/$name.json"; then
        echo "Expected $code for $name" >&2
        exit 1
    fi
}

source="$p/Policy/Dispatch.zcs"
sed '/Span<byte> staged = stackalloc/,/staged.CopyTo(output);/c\
        output[0] = approved[first];\
        output[1] = approved[second];\
        output[2] = approved[third];\
        output[3] = approved[fourth];
' "$source" > "$out/Direct.zcs"
reject Direct ZPH2001
sed 's/ | (third == fourth)//' "$source" > "$out/Duplicate.zcs"
reject Duplicate ZPH2001
sed 's/return false;/output[0] = 0; return false;/' "$source" > "$out/Partial.zcs"
reject Partial ZPH2001
sed 's/approved\[third\], approved\[fourth\]/approved[third], approved[first]/' "$source" > "$out/Repeat.zcs"
reject Repeat ZPH2001

target="${1:-linux-x64}"
args=("$source" --all --checked --lock "$lock" --target "$target"
    --bindings "$out/batch.g.cs" --evidence "$out/batch.json" --certificate "$out/batch.rup.json")
./zephyr native "${args[@]}" -o "$out/batch.o"
./zephyr replay "${args[@]}" --binary "$out/batch.o"
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll \
    "$out/batch.json" "$out/batch.rup.json" --binary "$out/batch.o" --bindings "$out/batch.g.cs" --lock "$lock"
