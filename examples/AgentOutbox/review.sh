#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."

p=examples/AgentOutbox
lock="$p/contracts.lock.json"
mkdir -p artifacts
out="$(mktemp -d artifacts/agent-outbox.XXXXXXXX)"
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

# Keep the lock and both reviewed sources intact. Each proposal mutates
# one implementation choice and has to fail for the expected reason.
loop="$p/Policy/Pending.zcs"
bulk="$p/Bulk/Pending.zcs"
sed 's/int i = used - 1; i >= 0; --i/int i = 0; i < used; ++i/' "$loop" > "$out/Forward.zcs"
reject Forward ZPH2009
sed 's/i >= 0; --i/i > 0; --i/' "$loop" > "$out/SkipFirst.zcs"
reject SkipFirst ZPH2001
sed 's/queue\[0\] = worker;/queue[0] = 0;/' "$loop" > "$out/WrongWorker.zcs"
reject WrongWorker ZPH2001
sed 's/LastIndexOf/IndexOf/' "$bulk" > "$out/First.zcs"
reject First ZPH2001
sed 's/queue\[used\.\.\]\.Clear()/queue.Clear()/' "$bulk" > "$out/Erase.zcs"
reject Erase ZPH2011

review() {
    local before="$1" after="$2" name="$3"
    local args=("$before" "$after" --all --checked --lock "$lock"
        --evidence "$out/$name.json" --certificate "$out/$name.rup.json")
    ./zephyr compare "${args[@]}" -o "$out/$name.dll"
    ./zephyr replay --compare "${args[@]}" --binary "$out/$name.dll"
    dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll \
        "$out/$name.json" "$out/$name.rup.json" --binary "$out/$name.dll" --lock "$lock"
}

review "$loop" "$bulk" bulk
review "$bulk" "$loop" loops
