#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
exec dotnet msbuild eng/Build.proj -m:1 -nologo "$@"
