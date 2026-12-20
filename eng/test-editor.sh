#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "$0")/.."
package="$PWD/artifacts/zephyr-csharp.vsix"
tests="$PWD/src/Editors/VSCode/out/test/suite.js"
if [[ ! -f "$package" || ! -f "$tests" ]]; then
    echo "Run npm --prefix src/Editors/VSCode run package first." >&2
    exit 2
fi

# Load the actual package in an isolated extension host without installing into the user's profile.
scratch="$(mktemp -d "$PWD/artifacts/editor.XXXXXXXX")"
unzip -q "$package" -d "$scratch"
export ZEPHYR_EDITOR_RESULT="$scratch/result.txt"
"${VSCODE_PATH:-code}" --new-window --wait \
    --user-data-dir "$scratch/profile" --extensions-dir "$scratch/extensions" \
    --disable-extensions --disable-gpu --disable-updates --skip-welcome --skip-release-notes \
    --extensionDevelopmentPath="$scratch/extension" --extensionTestsPath="$tests"
cat "$ZEPHYR_EDITOR_RESULT"
rm -rf "$scratch"
