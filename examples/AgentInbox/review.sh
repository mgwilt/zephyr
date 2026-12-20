#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."

p=examples/AgentInbox
source_file="$p/Policy/Records.zcs"
lock="$p/contracts.lock.json"
mkdir -p artifacts
out="$(mktemp -d artifacts/agent-inbox.XXXXXXXX)"
echo "Proposals, counterexamples and proofs are in $out"

reject() {
    local file="$1" method="$2" status=0
    ./zephyr verify "$out/$file.zcs" --all --checked --il --lock "$lock" --format agent \
        > "$out/$file.json" || status=$?
    cat "$out/$file.json"
    if [[ $status -ne 1 ]] || ! grep -Fq '"code":"ZPH2001"' "$out/$file.json" ||
        ! grep -Fq "\"method\":\"AgentInbox.Records.$method(" "$out/$file.json"; then
        echo "Expected a failed postcondition in $method" >&2
        exit 1
    fi
}

# Find two independent ways to lose framing in a batch with multiple records.
sed 's/=> batch.LastIndexOf(/=> batch.IndexOf(/' "$source_file" > "$out/Short.zcs"
reject Short ReadyBytes
sed 's/=> batch.IndexOf(/=> batch.LastIndexOf(/' "$source_file" > "$out/Merge.zcs"
reject Merge NextBytes

# A name cannot include any part of the arguments. Even the next
# classifier becomes unverified when its dependency breaks.
sed 's/=> line.IndexOfAny(/=> line.LastIndexOfAny(/' "$source_file" > "$out/Split.zcs"
reject Split Separator
grep -Fq '"code":"ZPH1008"' "$out/Split.json"

# Avoid creating a slice in the classifier. The first attempt treats
# read.more as read. Require the exact token width before testing a prefix.
sed 's/line\[\.\.split\]\.SequenceEqual("read"u8)/line.StartsWith("read"u8)/' \
    "$source_file" > "$out/Prefix.zcs"
reject Prefix Classify
sed -e 's/if (line.StartsWith("read"u8))/if (split == 4 \&\& line.StartsWith("read"u8))/' \
    -e 's/if (line\[\.\.split\]\.SequenceEqual("apply_patch"u8))/if (split == 11 \&\& line.StartsWith("apply_patch"u8))/' \
    "$out/Prefix.zcs" > "$out/Repair.zcs"

./zephyr compare "$p/Policy" "$out/Repair.zcs" --all --checked --lock "$lock" --report "$out/comparison.json"
args=("$out/Repair.zcs" --all --checked --target linux-x64 --lock "$lock"
      --bindings "$out/Records.g.cs" --evidence "$out/review.json" --certificate "$out/proof.json")
./zephyr native "${args[@]}" -o "$out/inbox.o"
./zephyr replay "${args[@]}" --binary "$out/inbox.o"
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll "$out/review.json" "$out/proof.json" \
    --binary "$out/inbox.o" --bindings "$out/Records.g.cs" --lock "$lock"
