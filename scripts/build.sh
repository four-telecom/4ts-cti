#!/usr/bin/env bash
# Build and test the platform-independent parts (Linux/macOS/CI). The TSP is Windows-only.
set -euo pipefail
cd "$(dirname "$0")/.."
dotnet restore VodiaCti.sln --locked-mode
dotnet build VodiaCti.sln -c "${CONFIGURATION:-Release}" --no-restore
dotnet test VodiaCti.sln -c "${CONFIGURATION:-Release}" --no-build
if [[ "${1:-}" == "--publish" ]]; then
  rid="${RID:-linux-x64}"
  for p in agent/Vodia.Cti.Agent apps/Vodia.Cti.Cli; do
    dotnet publish "$p" -c Release -r "$rid" --self-contained -p:PublishSingleFile=true -o "artifacts/publish/$rid"
  done
fi
