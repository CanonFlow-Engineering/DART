#!/usr/bin/env bash
set -euo pipefail
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
export PATH="/home/arun/.cache/fsassay-refresh/sdk-11.0.100:/home/arun/.local/state/canonflow/assay-documentation-audit/2026-11-24.4IXCiK/setup/node-v20.20.2-linux-x64/bin:$PATH"
export DOTNET_ROOT="/home/arun/.cache/fsassay-refresh/sdk-11.0.100"
cd "$repo_root"

rm -rf artifacts/assays
mkdir -p artifacts/assays

dotnet build "$repo_root/Dart.CSharp.slnx" -c Release
dotnet build "$repo_root/Dart.FSharp.slnx" -c Release

echo "=== 1. CSharpAssay (Dart.CSharp.slnx) ==="
dotnet /home/arun/Developer/CanonFlow-Assay/CSharpAssay/src/CsAssay.Runner/bin/Release/net11.0/cs-assay.dll \
  verify "$repo_root/Dart.CSharp.slnx" \
  --policy "$repo_root/.csassay.json" \
  --json "$repo_root/artifacts/assays/csassay-verify.json" \
  --sarif "$repo_root/artifacts/assays/csassay-verify.sarif" \
  --markdown "$repo_root/artifacts/assays/csassay-verify.md"

echo "=== 2. FSharpAssay (Dart.FSharp.slnx) ==="
dotnet /home/arun/Developer/CanonFlow-Assay/FSharpAssay/FsAssay.Runner/bin/Release/net11.0/FsAssay.Runner.dll \
  verify \
  --out-json "$repo_root/artifacts/assays/fsassay-verify.json" \
  --out-sarif "$repo_root/artifacts/assays/fsassay-verify.sarif" \
  --test-artifacts "$repo_root/artifacts/assays/fsassay-test-artifacts" \
  "$repo_root/Dart.FSharp.slnx"

echo "=== 3. UXAssay (ux-contract.json + A2UI v1.0 + behavioral test suite) ==="
/home/arun/Developer/CanonFlow-Assay/UXAssay/ux-assay doctor "$repo_root" --json > "$repo_root/artifacts/assays/uxassay-doctor.json"
/home/arun/Developer/CanonFlow-Assay/UXAssay/ux-assay verify "$repo_root" --json "$repo_root/artifacts/assays/uxassay-verify.json" --sarif "$repo_root/artifacts/assays/uxassay-verify.sarif"
