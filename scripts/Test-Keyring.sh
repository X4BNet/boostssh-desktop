#!/usr/bin/env bash
# Wrap a test command in an isolated D-Bus session and disposable, unlocked keyring.
set -euo pipefail
if (( $# == 0 )); then echo "Usage: bash scripts/Test-Keyring.sh command [args...]" >&2; exit 2; fi
export DOTNET_CLI_HOME="${DOTNET_CLI_HOME:-$HOME}" NUGET_PACKAGES="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
test_home=$(mktemp -d)
trap 'rm -rf -- "$test_home"' EXIT
export HOME="$test_home" XDG_RUNTIME_DIR="$test_home/run" XDG_DATA_HOME="$test_home/data"
export XDG_CONFIG_HOME="$test_home/config" XDG_CACHE_HOME="$test_home/cache"
unset GNOME_KEYRING_CONTROL GNOME_KEYRING_PID DBUS_SESSION_BUS_ADDRESS
mkdir -m 700 "$XDG_RUNTIME_DIR"
dbus-run-session -- bash -eu -c '
    # Keep the daemon inside this bus and HOME. Never use the login keyring.
    gnome-keyring-daemon --foreground --components=secrets --unlock <<< "disposable-test-keyring" &
    daemon=$!
    trap "kill $daemon 2>/dev/null || true" EXIT
    for n in {1..60}; do
        if dbus-send --session --print-reply --dest=org.freedesktop.DBus /org/freedesktop/DBus \
                org.freedesktop.DBus.NameHasOwner string:org.freedesktop.secrets | grep -q "boolean true"; then
            printf probe | secret-tool store --label=BoostSSH-Test boostssh-test probe
            test "$(secret-tool lookup boostssh-test probe)" = probe
            export BOOSTSSH_TEST_KEYRING=1
            "$@"
            exit
        fi
        sleep 0.1
    done
    echo "Could not start an isolated Secret Service." >&2
    exit 1
' test-keyring "$@"
