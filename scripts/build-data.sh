#!/usr/bin/env bash
# Builds the app's data with the Native AOT data builder (PhilaSDB.Bible.DataBuilder):
#   .data/model/    the embedding model pinned in data/model.json (downloaded once, checked by sha256)
#   .data/bible.db  the text, full-text index and verse embeddings
# Skips the build when .data/bible.db was already built from the same inputs; pass --force to rebuild.
# CI runs the same builder (.github/workflows/ci.yml).
#
# Usage: scripts/build-data.sh [--force]
# Needs the .NET SDK and the Native AOT toolchain (clang and zlib1g-dev on Linux, Xcode on macOS).
# Without them, or on Windows: dotnet run --project PhilaSDB.Bible.DataBuilder -c Release
set -euo pipefail
cd "$(dirname "$0")/.."

case "$(uname -s)-$(uname -m)" in
    Linux-x86_64) rid=linux-x64 ;;
    Linux-aarch64 | Linux-arm64) rid=linux-arm64 ;;
    Darwin-arm64) rid=osx-arm64 ;;
    Darwin-x86_64) rid=osx-x64 ;;
    *) echo "Unsupported platform $(uname -s)-$(uname -m); use: dotnet run --project PhilaSDB.Bible.DataBuilder -c Release"; exit 1 ;;
esac

dotnet publish src/PhilaSDB.Bible.DataBuilder -c Release -r "$rid" -o .data/builder -v quiet -nologo
.data/builder/PhilaSDB.Bible.DataBuilder "$@"
