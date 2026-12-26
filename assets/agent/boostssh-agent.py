#!/usr/bin/env python3
"""Per-user SSH agent socket for WSL. Binary frames, no keys or local TCP port."""

import base64
import concurrent.futures
import contextlib
import os
import socket
import struct
import subprocess
import sys
import tempfile
import threading

# Set at the user's request. Public executable path and profile selector only.
EXE = "__BOOSTSSH_EXECUTABLE__"
PROFILE = "__BOOSTSSH_PROFILE__"
MAX_FRAME = 256 * 1024


def send(stream, data):
    if not 0 < len(data) <= MAX_FRAME:
        raise ValueError("Invalid agent reply size")
    stream.write(struct.pack(">I", len(data)) + data)
    stream.flush()


def receive(stream):
    size, = struct.unpack(">I", stream.read(4))
    if not 0 < size <= MAX_FRAME:
        raise ValueError("Invalid agent request size")
    data = stream.read(size)
    if len(data) != size:
        raise EOFError()
    return data


def serve(client, executable, slots):
    # The Windows broker treats this information as an advisory description.
    # Linux enforces UID membership locally. Windows authorizes WSL separately.
    try:
        with client:
            pid, uid, _ = struct.unpack("3i", client.getsockopt(socket.SOL_SOCKET, socket.SO_PEERCRED, 12))
            if uid != os.getuid() or pid <= 0:
                return
            name = os.readlink("/proc/%d/exe" % pid)
            description = "uid %d, pid %d, %s" % (uid, pid, name[:256])
            client.settimeout(300)
            with client.makefile("rwb") as conn:
                first = receive(conn)
                relay = subprocess.Popen([executable, "--wsl-agent"], stdin=subprocess.PIPE,
                                         stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
                try:
                    send(relay.stdin, PROFILE.encode("ascii"))
                    send(relay.stdin, description.encode("utf-8"))
                    while True:
                        send(relay.stdin, first)
                        send(conn, receive(relay.stdout))
                        first = receive(conn)
                finally:
                    # WSL 1 interop can retain an intermediate Linux process after
                    # the Windows relay has exited. Never wait indefinitely for it.
                    with contextlib.suppress(OSError):
                        relay.stdin.close()
                    relay.stdout.close()
                    try:
                        relay.wait(timeout=2)
                    except subprocess.TimeoutExpired:
                        relay.kill()
                        with contextlib.suppress(subprocess.TimeoutExpired):
                            relay.wait(timeout=2)
    except (OSError, EOFError, ValueError, struct.error):
        # Refused, disconnected and declined clients must not stop the listener.
        pass
    finally:
        slots.release()


def shell_started(pid):
    # Field 22, after the process name in parentheses. Guard against PID reuse.
    with open("/proc/%d/stat" % pid, "rb") as stat:
        return stat.read().rsplit(b")", 1)[1].split()[19]


def start(executable, shell):
    born = shell_started(shell)
    # Each activation uses an unpredictable directory on the Linux filesystem.
    with tempfile.TemporaryDirectory(prefix="boostssh-", dir="/tmp") as root:
        os.chmod(root, 0o700)
        path = os.path.join(root, "agent.sock")
        with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as listener:
            listener.bind(path)
            os.chmod(path, 0o600)
            listener.listen(8)
            listener.settimeout(60)
            print(path, flush=True)
            sys.stdout.close()
            slots = threading.BoundedSemaphore(8)
            with concurrent.futures.ThreadPoolExecutor(max_workers=8) as pool:
                while True:
                    try:
                        if shell_started(shell) != born:
                            return
                        client, _ = listener.accept()
                    except socket.timeout:
                        continue
                    except OSError:
                        return
                    if slots.acquire(blocking=False):
                        pool.submit(serve, client, executable, slots)
                    else:
                        client.close()


def main():
    executable = subprocess.check_output(
        ["/usr/bin/wslpath", "-u", base64.b64decode(EXE).decode("utf-8")], text=True).rstrip("\n")
    if not os.access(executable, os.X_OK):
        raise SystemExit("Windows BoostSSH executable unavailable. Check WSL interop and reinstall the helper.")
    if len(sys.argv) == 3 and sys.argv[1] == "--listen":
        start(executable, int(sys.argv[2]))
    else:
        shell = int(sys.argv[1]) if len(sys.argv) > 1 else os.getppid()
        proc = subprocess.Popen([sys.executable, "-I", "-B", os.path.abspath(__file__), "--listen", str(shell)],
                                cwd="/", stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                                start_new_session=True, text=True)
        path = proc.stdout.readline().strip()
        if not path.startswith("/tmp/boostssh-"):
            raise SystemExit("Could not start the BoostSSH socket.")
        print(path)


if __name__ == "__main__":
    main()
