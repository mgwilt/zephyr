#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."

source_dir=src/Compilers/Native/Zephyr.Native/Verified
lock="$source_dir/contracts.lock.json"
mkdir -p artifacts
work="$(mktemp -d artifacts/agent-compiler.XXXXXXXX)"
mkdir "$work/candidate"
cp "$source_dir"/*.zcs "$work/candidate/"
original="$source_dir/BranchEncoding.zcs"
patch="$work/candidate/BranchEncoding.zcs"
echo "Candidate and review reports are in $work"

expect_failure() {
    local diagnostic="$1"
    local report="$work/$2.json"
    shift 2
    local status=0
    ./zephyr verify "$@" --all --il --lock "$lock" --json > "$report" || status=$?
    if [[ $status -ne 1 ]] || ! grep -Fq "\"code\": \"$diagnostic\"" "$report"; then
        cat "$report" >&2
        echo "Expected verification failure $diagnostic" >&2
        exit 1
    fi
    echo "Rejected with $diagnostic. See $report"
}

# Simulate changing an opcode during a rewrite of the displacement field.
sed 's/0x14000000u/0x1C000000u/' "$original" > "$patch"
expect_failure ZPH2001 opcode "$work/candidate"

# Changing the promise as well makes the new method internally consistent.
# Neither its source nor the resulting DLL passes the original review.
sed -e 's/0x14000000u/0x1C000000u/' -e 's/result >> 26 == 5/result >> 26 == 7/' "$original" > "$patch"
./zephyr build "$work/candidate" --all --il -o "$work/stale.dll"
expect_failure ZPH3001 contract "$work/candidate"
expect_failure ZPH2001 binary "$source_dir" --binary "$work/stale.dll"

# A legitimate rewrite uses addition. The masked fields never overlap.
sed 's/0x14000000u |/0x14000000u +/' "$original" > "$patch"
if cmp -s "$original" "$patch"; then
    echo "The proposed rewrite did not change the encoder." >&2
    exit 1
fi
./zephyr compare "$source_dir" "$work/candidate" --lock "$lock" --all --report "$work/comparison.json"
./zephyr build "$work/candidate" --all --il --lock "$lock" -o "$work/reviewed.dll" \
    --evidence "$work/reviewed.proof.json" --certificate "$work/reviewed.rup.json"
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll \
    "$work/reviewed.proof.json" "$work/reviewed.rup.json" --binary "$work/reviewed.dll" --lock "$lock"

# A malformed encoding can make a valid Boolean assignment disappear.
# Check the actual code that constructs clauses for the proof checker.
source_dir=src/Compilers/Proofs/Zephyr.ProofChecking/Verified
lock="$source_dir/contracts.lock.json"
mkdir "$work/checker"
cp "$source_dir"/*.zcs "$work/checker/"
original="$source_dir/GateEncoding.zcs"
patch="$work/checker/GateEncoding.zcs"
sed 's/literals\[14\] = wires.Output;/literals[14] = -wires.Output;/' "$original" > "$patch"
expect_failure ZPH2001 consensus "$work/checker"

# Even when an edit preserves every equation, it can change the meaning
# of the model used on both sides. Keep the reviewed masks pinned.
sed 's/0xAAAA/0x5555/' "$original" > "$patch"
expect_failure ZPH3001 truth-table "$work/checker"
cp "$original" "$patch"

# A complementary pair reduces to condition XOR no. Choosing yes flips
# every row. A negative selector must also swap the cache operands.
original="$source_dir/GateReduction.zcs"
patch="$work/checker/GateReduction.zcs"
sed 's/GateAction.Xor, condition, no/GateAction.Xor, condition, yes/' "$original" > "$patch"
expect_failure ZPH2001 gate-choice "$work/checker"
sed 's/(-condition, no, yes)/(-condition, yes, no)/' "$original" > "$patch"
expect_failure ZPH2001 gate-key "$work/checker"
cp "$original" "$patch"

# A fifth byte can contribute only four bits to a 32-bit value.
sed 's/input\[4\] > 15/input[4] > 16/' "$source_dir/ProofEncoding.zcs" > "$work/checker/ProofEncoding.zcs"
expect_failure ZPH2001 packed-overflow "$work/checker"
cp "$source_dir/ProofEncoding.zcs" "$work/checker/"

# A model bit must become the correct polarity of the pinned true literal.
sed 's/? 1 : -1;/? -1 : 1;/' "$source_dir/ModelRules.zcs" > "$work/checker/ModelRules.zcs"
expect_failure ZPH2009 model-bit "$work/checker"
cp "$source_dir/ModelRules.zcs" "$work/checker/"

# Copying the first bit loses the sign whenever the low and high bits differ.
sed 's/Fill(signed ? input\[\^1\]/Fill(signed ? input[0]/' "$source_dir/WordBits.zcs" > "$work/checker/WordBits.zcs"
expect_failure ZPH2001 sign-bit "$work/checker"

# A two-byte field must use the byte order specified by the file format.
source_dir=src/Compilers/Verification/Zephyr.Verification/Verified
lock="$source_dir/contracts.lock.json"
mkdir "$work/decoder"
cp "$source_dir"/*.zcs "$work/decoder/"
sed 's/ReadUInt16LittleEndian(bytes)/ReadUInt16BigEndian(bytes)/' "$source_dir/OperandReader.zcs" > "$work/decoder/OperandReader.zcs"
expect_failure ZPH2001 byte-order "$work/decoder"
cp "$source_dir/OperandReader.zcs" "$work/decoder/"

sed 's/bytes\[i\] << (8 \* i)/bytes[i] << (7 * i)/' "$source_dir/TableEncoding.zcs" > "$work/decoder/TableEncoding.zcs"
expect_failure ZPH2009 table-shift "$work/decoder"
sed 's/available >= 8/available >= 7/' "$source_dir/TableEncoding.zcs" > "$work/decoder/TableEncoding.zcs"
expect_failure ZPH2001 table-overread "$work/decoder"
cp "$source_dir/TableEncoding.zcs" "$work/decoder/"

# Relaxing the comparison permits a branch to its own instruction.
sed 's/rank\[target\] <= current/rank[target] < current/' "$source_dir/ControlFlow.zcs" > "$work/decoder/ControlFlow.zcs"
expect_failure ZPH2009 branch-order "$work/decoder"

# A matching change to the invariant must still fail the original promise.
sed -e 's/rank\[target\] <= current/rank[target] < current/' \
    -e 's/rank\[t\] > current/rank[t] >= current/' "$source_dir/ControlFlow.zcs" > "$work/decoder/ControlFlow.zcs"
expect_failure ZPH2001 branch-invariant "$work/decoder"
