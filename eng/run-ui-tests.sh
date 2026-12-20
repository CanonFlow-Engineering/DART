#!/usr/bin/env bash
set -euo pipefail
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
export PATH="/home/arun/.cache/fsassay-refresh/sdk-11.0.100:$PATH"
export DOTNET_ROOT="/home/arun/.cache/fsassay-refresh/sdk-11.0.100"
cd "$repo_root"
dotnet run --project tests/Dart.UI.Tests/Dart.UI.Tests.csproj -c Release --no-build
