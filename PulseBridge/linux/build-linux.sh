#!/usr/bin/env bash
# Builds the PulseBridge Linux sender solution and runs the protocol/unit tests.
set -euo pipefail

ScriptDir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
Solution="$ScriptDir/PulseBridge.Linux.sln"

if command -v dotnet >/dev/null 2>&1; then
    DOTNET="dotnet"
elif [ -x "$HOME/.dotnet/dotnet" ]; then
    DOTNET="$HOME/.dotnet/dotnet"
else
    echo "error: .NET SDK not found." >&2
    echo "Install .NET 10 SDK:" >&2
    echo "  curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 10.0" >&2
    exit 1
fi

echo "Restoring and building PulseBridge Linux solution..."
"$DOTNET" restore "$Solution"
"$DOTNET" build "$Solution" -c Release --no-restore

echo "Running PulseBridge.Core & protocol unit tests..."
"$DOTNET" test "$Solution" -c Release --no-build

echo "Linux build and tests succeeded."