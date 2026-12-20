#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."

p=examples/AgentCommands
source_file="$p/Policy/Protocol.zcs"
lock="$p/contracts.lock.json"
mkdir -p artifacts
out="$(mktemp -d artifacts/agent-commands.XXXXXXXX)"
echo "Proposals and evidence are in $out"

reject() {
    local file="$1" expected="$2" status=0
    shift 2
    ./zephyr verify "$out/$file.zcs" --all --checked --il --format agent "$@" > "$out/$file.json" || status=$?
    cat "$out/$file.json"
    if [[ $status -ne 1 ]] || ! grep -Fq "$expected" "$out/$file.json"; then
        echo "Expected $expected from $file" >&2
        exit 1
    fi
}

# The implementation now admits read.more. Keep the public promise.
sed 's/if (name.SequenceEqual("read"u8))/if (name.StartsWith("read"u8))/' \
    "$source_file" > "$out/Prefix.zcs"
reject Prefix ZPH2001 --lock "$lock"
grep -Fq 'Protocol.Classify' "$out/Prefix.json"

# Change the classifier's contract too. Its caller still expects exact names.
sed 's/name\.SequenceEqual("read"u8)/name.StartsWith("read"u8)/g' \
    "$source_file" > "$out/Caller.zcs"
reject Caller ZPH2001
grep -Fq 'Protocol.Parse' "$out/Caller.json"

# After changing the caller, the proposal passes in isolation. The
# reviewed lock must still reject the wider interface.
sed 's/\.SequenceEqual("read"u8)/.StartsWith("read"u8)/g' \
    "$source_file" > "$out/Weakened.zcs"
./zephyr verify "$out/Weakened.zcs" --all --il --checked
reject Weakened ZPH3001 --lock "$lock"

# Keep the prefix primitive, but check the entire length first.
sed 's/if (name.SequenceEqual("read"u8))/if (name.Length == 4 \&\& name.StartsWith("read"u8))/' \
    "$source_file" > "$out/Repair.zcs"
./zephyr compare "$p/Policy" "$out/Repair.zcs" --all --checked --lock "$lock" --report "$out/comparison.json"
args=("$out/Repair.zcs" --all --checked --target linux-x64 --lock "$lock"
      --bindings "$out/Protocol.g.cs" --evidence "$out/review.json" --certificate "$out/proof.json")
./zephyr native "${args[@]}" -o "$out/commands.o"
./zephyr replay "${args[@]}" --binary "$out/commands.o"
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll "$out/review.json" "$out/proof.json" \
    --binary "$out/commands.o" --bindings "$out/Protocol.g.cs" --lock "$lock"
