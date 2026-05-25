#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "$0")" && pwd)"
cd "$ROOT"

dotnet restore
dotnet publish -c Release -o "$ROOT/dist"

echo "Built: $ROOT/dist/AdaptiveCoverCapture.dll"
