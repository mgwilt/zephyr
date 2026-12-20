#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."

case "$(uname -s)-$(uname -m)" in
    Darwin-arm64) target=osx-arm64 ;;
    Linux-aarch64) target=linux-arm64 ;;
    Linux-x86_64) target=linux-x64 ;;
    *) echo "The native benchmark requires Arm64 macOS or Arm64/x64 Linux." >&2; exit 1 ;;
esac

output=artifacts/benchmarks/$target
mkdir -p "$output"
./zephyr native examples/Native examples/AgentDecisions/Policy examples/NativeBuffers/Scanner.zcs \
    examples/AgentEvents/Framing.zcs examples/AgentAccounting/Ledger.zcs examples/Buffers/Copy.zcs \
    --all --target "$target" -o "$output/policy.o" >&2
"${CC:-cc}" --version >&2
"${CC:-cc}" -std=c11 -O3 -Wall -Wextra -Werror -pedantic -I "$output" \
    benchmarks/Native/kernels.c benchmarks/Native/throughput.c "$output/policy.o" -o "$output/throughput"
"$output/throughput" "$@"
