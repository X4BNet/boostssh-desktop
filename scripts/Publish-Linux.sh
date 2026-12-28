#!/usr/bin/env bash
# The same Avalonia UI and protocol as the Windows client, with an executable
# NativeAOT worker and a tiny POSIX PTY bridge beside the single-file launcher.
set -euo pipefail
cd "$(dirname "$0")/.."
rid=linux-x64
out="$PWD/artifacts/$rid"
archive="$PWD/artifacts/BoostSSH-$rid.tar.gz"
runtime=10.0.16
export NUGET_PACKAGES="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
publish=(-c Release -r "$rid" --self-contained true "-p:RuntimeFrameworkVersion=$runtime")
worker="$PWD/artifacts/worker/$rid"
engine="$PWD/artifacts/kubernetes/$rid"
python3 -B native/kubernetes/package.py "$rid" "$engine"
dotnet publish native/worker/BoostSSH.Worker.csproj "${publish[@]}" -o "$worker"
test -x "$worker/BoostSSH.Worker"
dotnet publish src/BoostSSH/BoostSSH.csproj "${publish[@]}" -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=false \
  "-p:BoostSshDesktopClientResource=${1:-}" \
  "-p:WorkerImage=$worker/BoostSSH.Worker" "-p:KubeEngineDirectory=$engine" -p:DebugType=None -o "$out"
install -m 755 "$engine"/boostssh-kube-engine-* "$out/"
install -m 644 "$engine"/boostssh-kube-notices-*.txt "$out/"
test -x "$out/BoostSSH"
install -m 755 "$worker/BoostSSH.Worker" "$worker/libboostssh-pty.so" "$worker/libe_sqlite3.so" "$out/"
for pack in microsoft.netcore.app.runtime.$rid microsoft.netcore.app.runtime.nativeaot.$rid; do
  mkdir -p "$out/dotnet/$pack"
  cp "$NUGET_PACKAGES/$pack/$runtime/"{LICENSE.TXT,THIRD-PARTY-NOTICES.TXT} "$out/dotnet/$pack/"
done
tar -czf "$archive" -C "$out" BoostSSH BoostSSH.Worker libboostssh-pty.so libe_sqlite3.so dotnet \
  boostssh-kube-engine-1.{35,36,37,38} \
  boostssh-kube-notices-1.{35,36,37,38}.txt \
  -C "$PWD" LICENSE docs/linux.md THIRD_PARTY_NOTICES.md assets/license_unicode_cldr.txt src/BoostSSH/Fonts/OFL.txt assets/licenses/Terminal-fonts.txt
sha256sum "$archive"
