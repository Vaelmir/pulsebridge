#!/usr/bin/env bash
# Publishes a self-contained single-file linux-x64 PulseBridge binary to dist/linux/.
set -euo pipefail

ScriptDir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
RepoRoot="$(dirname "$ScriptDir")"
Project="$ScriptDir/PulseBridge.Linux/PulseBridge.Linux.csproj"
TempPublishDir="$ScriptDir/bin/publish-linux-x64"
DistDir="$RepoRoot/dist/linux"
OutputBin="$DistDir/PulseBridge"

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

echo "Publishing self-contained single-file linux-x64 PulseBridge..."

rm -rf "$TempPublishDir"

"$DOTNET" publish "$Project" \
    -c Release \
    -r linux-x64 \
    --self-contained true \
    -p:PublishSingleFile=true \
    -p:IncludeNativeLibrariesForSelfExtract=true \
    -p:EnableCompressionInSingleFile=true \
    -o "$TempPublishDir"

mkdir -p "$DistDir"
if [ ! -f "$TempPublishDir/PulseBridge" ]; then
    echo "error: expected published executable not found at $TempPublishDir/PulseBridge" >&2
    exit 1
fi

cp -f "$TempPublishDir/PulseBridge" "$OutputBin"
chmod +x "$OutputBin"

mkdir -p "$DistDir/Assets"
cp -f "$ScriptDir/PulseBridge.Linux/Assets/pulsebridge.png" "$DistDir/Assets/pulsebridge.png"
echo "Published standalone executable to: $OutputBin"