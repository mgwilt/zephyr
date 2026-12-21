#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."

output=artifacts/native
# Link the reviewed table implementation into the C client. The packaged
# managed client independently uses the original branches.
dispatch="$output/dispatch"
mkdir -p "$dispatch"
cp examples/AgentDispatch/Policy/Dispatch.zcs "$dispatch/"
git apply --directory="$dispatch" examples/AgentDispatch/table.patch

inputs=(examples/Native examples/AgentPolicies/ToolPolicy.zcs examples/AgentPolicies/PatchReview.cs
        examples/ServiceKernels/Ranges.cs examples/ServiceKernels/Inventory.zcs examples/ControlFlow/Ramp.zcs
        examples/Buffers/Copy.zcs examples/Buffers/Redaction.zcs examples/AgentBufferReview/Reference.zcs
        examples/NativeBuffers examples/AgentRules examples/AgentAccounting examples/AgentCommands/Policy
        examples/AgentBatch/Policy examples/AgentEnvelope/Policy
        examples/AgentEvents examples/AgentFrames/Policy examples/AgentHandoff examples/AgentInbox/Policy
        examples/AgentOutbox/Policy examples/AgentPlan/Search examples/AgentReplay examples/AgentStream examples/AgentTelemetry/Policy
        examples/AgentProofs examples/AgentPermissions examples/AgentQuotas examples/AgentLeases/Policy
        examples/AgentAllowance/Policy examples/AgentDecisions/Policy "$dispatch/Dispatch.zcs" examples/NativeTuples)
for target in linux-arm64 osx-arm64 linux-x64; do
    folder="$output/$target"
    arguments=("${inputs[@]}" --all --target "$target" --bindings "$folder/policy.g.cs" --evidence "$folder/policy.json")
    if [[ -n "${ZephyrTimeout:-}" ]]; then
        arguments+=(--timeout "$ZephyrTimeout")
    fi
    ./zephyr native "${arguments[@]}" -o "$folder/policy.o"
    ./zephyr replay "${arguments[@]}" --binary "$folder/policy.o"
    # Keep the independent C client in sync with every generated export.
    grep -Eo 'zephyr_[[:alnum:]_]+\(' "$folder/policy.h" | LC_ALL=C sort -u > "$folder/exports.txt"
    grep -Eo 'zephyr_[[:alnum:]_]+\(' examples/Native/check.c | LC_ALL=C sort -u > "$folder/checked.txt"
    diff -u "$folder/exports.txt" "$folder/checked.txt"
    echo "C client covers $(awk 'END { print NR }' "$folder/checked.txt") exports for $target."
    if [[ $target == linux-* ]]; then
        label=(examples/AgentLabel --target "$target" --exe --lock examples/AgentLabel/contracts.lock.json
               --evidence "$folder/label.json")
        ./zephyr native "${label[@]}" -o "$folder/label.elf"
        ./zephyr replay "${label[@]}" --binary "$folder/label.elf"
    fi
done

case "$(uname -s)-$(uname -m)" in
    Darwin-arm64)
        folder="$output/osx-arm64"
        compiler=(xcrun clang)
        ;;
    Linux-aarch64)
        folder="$output/linux-arm64"
        compiler=("${CC:-cc}")
        ;;
    Linux-x86_64)
        folder="$output/linux-x64"
        compiler=("${CC:-cc}")
        ;;
    *)
        echo "Cross-checked all objects. The runtime test requires Arm64 macOS or Arm64/x64 Linux."
        exit 0
        ;;
esac

"${compiler[@]}" -std=c11 -Wall -Wextra -Werror -O2 -I "$folder" \
    examples/Native/check.c "$folder/policy.o" -o "$folder/check"
"$folder/check"

# Exercise the same direct C ABI used in the throughput comparison.
# Check the results in CI without imposing a machine-dependent time limit.
"${compiler[@]}" -std=c11 -O3 -Wall -Wextra -Werror -pedantic -I "$folder" \
    benchmarks/Native/kernels.c benchmarks/Native/throughput.c "$folder/policy.o" -o "$folder/throughput"
"$folder/throughput" --smoke > "$folder/throughput.json"

if [[ "$(uname -s)" == Linux ]]; then
    bash examples/AgentLabel/check.sh "$folder/label.elf"
fi
