#!/usr/bin/env bash
set -euo pipefail

label="${1:?Pass the path to the verified Linux label command}"
check_status() {
    local expected="$1" actual=0
    shift
    "$label" "$@" || actual=$?
    if [[ "$actual" -ne "$expected" ]]; then
        printf 'Expected exit %d, got %d with %d argument(s)\n' "$expected" "$actual" "$#" >&2
        exit 1
    fi
}

check_status 64
check_status 64 one two
check_status 0 run_2026
check_status 0 _
check_status 0 abcdefghijklmnopqrstuvwxyz123456
check_status 1 abcdefghijklmnopqrstuvwxyz1234567
check_status 1 ''
check_status 1 'not a label'
check_status 1 '../outside'
check_status 1 'λ'
check_status 1 'PASS'
check_status 1 $'run\n'
check_status 1 $'run\xff'
check_status 1 "$(printf '%04096d' 0)"
echo 'Standalone label checks passed.'
