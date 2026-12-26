#!/usr/bin/env bash
# Exercise the distributed archive through its normal windows and PTY. Only
# send keystrokes on the private Xvfb display with the disposable keyring.
set -euo pipefail
if [[ ${BOOSTSSH_TEST_KEYRING:-} != 1 || ! ${DISPLAY:-} =~ ^:[0-9]+$ ]] ||
   ! pgrep -u "$(id -u)" -f "(^|/)Xvfb $DISPLAY " >/dev/null; then
    echo 'Run via bash scripts/Test-Keyring.sh xvfb-run -a bash scripts/Smoke-Linux.sh ARCHIVE' >&2
    exit 2
fi
archive=${1:?Specify the packaged Linux tarball}
umask 077
work=$(mktemp -d /tmp/boostssh-smoke.XXXXXXXX)
app=$work/BoostSSH
export BOOSTSSH_DATA_DIR=$work/profile

cleanup() {
    local result=$?
    if (( result != 0 )); then
        xwininfo -root -tree | grep -E 'BoostSSH|bash|Openbox' >&2 || true
        if [[ -f "$BOOSTSSH_DATA_DIR/startup.log" ]]; then cat "$BOOSTSSH_DATA_DIR/startup.log" >&2; fi
    fi
    # setsid gives this supervisor and its children a private process group.
    if [[ -n ${supervisor:-} && $(readlink "/proc/$supervisor/exe") == "$app" &&
          $(ps -o pgid= -p "$supervisor" | tr -d ' ') == "$supervisor" ]]; then
        kill -TERM -- "-$supervisor" 2>/dev/null || true
    fi
    if [[ -n ${wm:-} && $(ps -o ppid= -p "$wm" | tr -d ' ') == "$$" ]]; then
        kill "$wm" 2>/dev/null || true
    fi
    rm -rf -- "$work"
}
trap cleanup EXIT

wait_for() {
    local end=$((SECONDS + 20))
    until "$@"; do
        if (( SECONDS >= end )); then echo "Timed out waiting for $*" >&2; return 1; fi
        sleep 0.1
    done
}

window() {
    local -a matches
    mapfile -t matches < <(xdotool search --onlyvisible --name "$1" 2>/dev/null)
    (( ${#matches[@]} == 1 )) || return 1
    current=${matches[0]}
}

child() {
    local pid
    local -a args
    while read -r pid; do
        [[ $(readlink "/proc/$pid/exe") == "$app$2" ]] || continue
        mapfile -d '' -t args < "/proc/$pid/cmdline" || continue
        if [[ ${args[1]:-} == "$1" && ${args[3]:-} == "$supervisor" ]]; then
            child_pid=$pid
            return 0
        fi
    done < <(pgrep -P "$supervisor")
    return 1
}

activate() {
    wait_for window "$1"
    timeout 5s xdotool windowactivate --sync "$current"
}

type_command() {
    xdotool type --clearmodifiers --delay 12 "$1"
    xdotool key Return
}

tar -xzf "$archive" -C "$work"
test -x "$app"
test -x "$app.Worker"
timeout 60s "$app" --smoke-test
test ! -e "$BOOSTSSH_DATA_DIR"

openbox --sm-disable &
wm=$!
wm_ready() { xprop -root _NET_SUPPORTING_WM_CHECK | grep -q 'window id'; }
wait_for wm_ready

# A store without its original key must be handled by a separate prompt
# process before any desktop is allowed to open. Use a second disposable
# profile so that the functional test below starts completely fresh.
mkdir "$work/locked"
printf 'fixture' > "$work/locked/profiles.db"
BOOSTSSH_DATA_DIR="$work/locked" setsid "$app" &
supervisor=$!
activate 'Unlock saved data$'
wait_for child --confirm ''
if child --desktop ''; then echo 'Desktop started with a locked store' >&2; exit 1; fi
xdotool key Escape
wait_for test ! -d "/proc/$supervisor"
result=0
wait "$supervisor" || result=$?
[[ $result == 1 && $(<"$work/locked/profiles.db") == fixture && ! -e "$work/locked/keyring.id" ]]
echo "PASS broker prompt and cancellation preserve locked profile"

setsid "$app" &
supervisor=$!
activate '^BoostSSH$'
wait_for child --desktop ''
desktop=$child_pid

# Quick connect starts with the host field focused. Select Local in the
# protocol combo, then submit an empty host for the default Bash shell.
xdotool key --delay 100 shift+Tab alt+Down Home Down Down Return Return
activate '^bash .*BoostSSH$'
wait_for child --worker .Worker
worker=$child_pid
wait_for pgrep -P "$worker" -x bash >/dev/null
type_command 'proof=reattached; echo $$ > "$BOOSTSSH_DATA_DIR/before"'
wait_for test -s "$BOOSTSSH_DATA_DIR/before"
read -r shell < "$BOOSTSSH_DATA_DIR/before"
[[ $(ps -o ppid= -p "$shell" | tr -d ' ') == "$worker" ]]
echo "PASS packaged desktop and Bash PTY"

# Close only the launcher. Relaunching must reactivate the existing supervisor.
activate '^BoostSSH$'
xdotool key alt+F4
no_launcher() { ! xwininfo -id "$current" >/dev/null 2>&1; }
wait_for no_launcher
timeout 15s "$app"
activate '^BoostSSH$'
child --desktop ''
[[ $child_pid == "$desktop" ]]
echo "PASS second-instance launcher IPC"

# Recheck the executable, parent and role immediately before simulating a crash.
kill -KILL "$desktop"
recovered() { child --desktop '' && [[ $child_pid != "$desktop" ]]; }
wait_for recovered
activate '^bash .*BoostSSH$'
child --worker .Worker
[[ $child_pid == "$worker" ]]
type_command 'echo $$ $proof > "$BOOSTSSH_DATA_DIR/after"'
wait_for test -s "$BOOSTSSH_DATA_DIR/after"
[[ $(<"$BOOSTSSH_DATA_DIR/after") == "$shell reattached" ]]
echo "PASS same worker, Bash PID and shell state after desktop crash"

type_command exit
wait_for window '^bash .*Disconnected.*BoostSSH$'
xdotool key ctrl+shift+w
wait_for test ! -d "/proc/$supervisor"
wait "$supervisor"
test ! -d "/proc/$worker"
echo "PASS clean shutdown"
