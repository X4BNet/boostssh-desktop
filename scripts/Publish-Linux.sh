#!/usr/bin/env bash
# Build the Linux terminal viewer with its .NET runtime and attribution files.
set -euo pipefail
cd "$(dirname "$0")/.."
out="$PWD/artifacts/linux-x64"
archive="$PWD/artifacts/BoostSSH-linux-x64-preview.tar.gz"
runtime=10.0.16
export NUGET_PACKAGES="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
dotnet publish src/BoostSSH/BoostSSH.csproj -c Release -r linux-x64 \
  --self-contained true -p:RuntimeFrameworkVersion="$runtime" \
  -p:PublishSingleFile=true -p:DebugType=None -o "$out"
test -x "$out/BoostSSH"
pack="$NUGET_PACKAGES/microsoft.netcore.app.runtime.linux-x64/$runtime"
mkdir -p "$out/dotnet"
cp "$pack/LICENSE.TXT" "$pack/THIRD-PARTY-NOTICES.TXT" "$out/dotnet/"
tar -czf "$archive" -C "$out" BoostSSH dotnet/LICENSE.TXT dotnet/THIRD-PARTY-NOTICES.TXT \
  -C "$PWD" LICENSE docs/linux.md THIRD_PARTY_NOTICES.md assets/license_unicode_cldr.txt src/BoostSSH/Fonts/OFL.txt
sha256sum "$archive"
