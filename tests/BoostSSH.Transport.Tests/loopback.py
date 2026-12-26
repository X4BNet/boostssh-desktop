"""Disposable SSH test peer. Never executes a command or opens a real shell."""
import io
import json
import logging
import os
import socket
import stat
import sys
import threading
import time

import paramiko

logging.getLogger("paramiko").setLevel(logging.CRITICAL)
mode = sys.argv[1]
auth = paramiko.AUTH_SUCCESSFUL
deny = paramiko.AUTH_FAILED
host_key = paramiko.RSAKey.generate(2048)
client_key = paramiko.RSAKey.generate(2048)
shell_ready = threading.Event()
resized = threading.Event()
files = {"/seed.txt": b"initial"}


class File(paramiko.SFTPHandle):
    def __init__(self, path):
        super().__init__()
        self.path = path

    def read(self, offset, count):
        return files[self.path][offset:offset + count]

    def write(self, offset, payload):
        if len(files[self.path]) != offset:
            return paramiko.SFTP_FAILURE
        files[self.path] += payload
        return paramiko.SFTP_OK


class MemoryFiles(paramiko.SFTPServerInterface):
    def list_folder(self, path):
        result = []
        for name in sorted([*files, "/dir", "/.", "/..", "/empty"]):
            attrs = paramiko.SFTPAttributes()
            attrs.filename = name[1:]
            if name != "/empty":
                attrs.st_mode = stat.S_IFDIR if name == "/dir" else stat.S_IFREG
                attrs.st_uid = attrs.st_gid = 1001
                attrs.st_atime = attrs.st_mtime = 1234567890
                attrs.st_size = len(files.get(name, b""))
                attrs.attr["type"] = "test"
            result.append(attrs)
        return result

    def open(self, path, flags, attr):
        if flags & os.O_CREAT:
            if path in files or not flags & os.O_EXCL:
                return paramiko.SFTP_PERMISSION_DENIED
            files[path] = b""
        if path not in files:
            return paramiko.SFTP_NO_SUCH_FILE
        return File(path)

    def remove(self, path):
        if path not in files:
            return paramiko.SFTP_NO_SUCH_FILE
        del files[path]
        return paramiko.SFTP_OK

    def rename(self, oldpath, newpath):
        if newpath in files:
            return paramiko.SFTP_PERMISSION_DENIED
        files[newpath] = files.pop(oldpath)
        return paramiko.SFTP_OK


def echo_forward(channel):
    with channel:
        if mode == "forward-half-close":
            channel.sendall(b"ready")
            channel.shutdown_write()
            received = bytearray()
            while block := channel.recv(65536):
                received.extend(block)
            print("received " + received.hex(), flush=True)
            return
        while block := channel.recv(65536):
            channel.sendall(block)


def accept_channels(server, peer):
    while server.is_active():
        channel = server.accept(1)
        if channel is None:
            continue
        if channel.get_id() in peer.forwarded:
            threading.Thread(target=echo_forward, args=(channel,), daemon=True).start()


class Peer(paramiko.ServerInterface):
    def __init__(self):
        self.forwarded = set()

    def check_channel_direct_tcpip_request(self, chanid, origin, destination):
        if destination != ("fixture.local", 9001):
            return paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED
        self.forwarded.add(chanid)
        return paramiko.OPEN_SUCCEEDED

    def get_allowed_auths(self, username):
        if mode in ("repeat", "too-many"):
            return "keyboard-interactive"
        return {"challenge": "keyboard-interactive", "key": "publickey",
                "key-challenge": "publickey,keyboard-interactive",
                "two": "publickey,password"}.get(mode, "password")

    def check_auth_none(self, username):
        return auth if mode == "none" else deny

    def check_auth_password(self, username, password):
        return auth if (username, password) == ("test", "test-päss") else deny

    def check_auth_publickey(self, username, key):
        if username != "test" or key != client_key:
            return deny
        return paramiko.AUTH_PARTIALLY_SUCCESSFUL if mode in ("two", "key-challenge") else auth

    def check_auth_interactive(self, username, submethods):
        if mode == "too-many":
            return paramiko.InteractiveQuery("Login", "", *[("First", True)] * 33)
        return paramiko.InteractiveQuery("Login", "Test prompts", ("First", True), ("Second", False))

    def check_auth_interactive_response(self, responses):
        if mode == "repeat":
            return self.check_auth_interactive(None, None)
        return auth if responses == ["one", "two"] else deny

    def check_channel_request(self, kind, chanid):
        return paramiko.OPEN_SUCCEEDED if kind == "session" else paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED

    def check_channel_subsystem_request(self, channel, name):
        def reply():
            channel.recv(9)
            if mode == "sftp-short":
                channel.sendall(b"\x00\x00\x00\x03")
            elif mode == "sftp-huge":
                channel.sendall(b"\x00\x11\x00\x00")
            elif mode == "sftp-stalled":
                print("sftp-stalled", flush=True)
                time.sleep(15)
            channel.shutdown_write()
        if mode.startswith("sftp-"):
            threading.Thread(target=reply, daemon=True).start()
            return True
        return super().check_channel_subsystem_request(channel, name)

    def check_channel_pty_request(self, channel, term, width, height, pixelwidth, pixelheight, modes):
        self.initial = f"{term.decode()} {width}x{height}\n"
        return mode != "no-pty"

    def check_channel_shell_request(self, channel):
        shell_ready.set()
        return True

    def check_channel_exec_request(self, channel, command):
        # Check the exact literal and return test data. Never execute the bytes.
        if mode not in ("mosh", "mosh-overflow", "mosh-stalled") or command != b"mosh-server new -s -l LANG=en_US.UTF-8":
            return False
        shell_ready.set()
        return True

    def check_channel_window_change_request(self, channel, width, height, pixelwidth, pixelheight):
        self.size = f"{width}x{height}\n"
        resized.set()
        return True


with socket.socket() as listener:
    listener.bind(("127.0.0.1", 0))
    listener.listen(1)
    key = io.StringIO()
    client_key.write_private_key(key, "test-phrase" if mode == "key" else None)
    print(json.dumps(dict(port=listener.getsockname()[1], hostKey=host_key.get_base64(),
                          privateKey=key.getvalue())), flush=True)
    listener.settimeout(25)
    conn, _ = listener.accept()
    with conn:
        if mode == "stall":
            time.sleep(25)
            sys.exit(0)
        with paramiko.Transport(conn) as server:
            server.use_compression(True)
            server.set_subsystem_handler("sftp", paramiko.SFTPServer, MemoryFiles)
            server.add_server_key(host_key)
            peer = Peer()
            server.start_server(server=peer)
            channel = server.accept(20)
            if mode == "jump":
                # A second, independent SSH transport entirely inside direct-tcpip.
                # Never resolve or open the requested destination on the machine.
                if channel is None or channel.get_id() not in peer.forwarded:
                    sys.exit(0)
                with paramiko.Transport(channel) as target:
                    target.add_server_key(client_key)
                    target.start_server(server=Peer())
                    shell = target.accept(10)
                    if shell is not None and shell_ready.wait(5):
                        echo_forward(shell)
                sys.exit(0)
            if channel is None or not shell_ready.wait(10):
                sys.exit(0)
            if mode == "mosh-stalled":
                print("mosh-stalled", flush=True)
                channel.recv(1)
                sys.exit(0)
            if mode in ("mosh", "mosh-overflow"):
                if mode == "mosh-overflow":
                    channel.sendall(b"X" * 65536)
                channel.sendall(b"Banner\nMOSH CONNECT 60001 AAAAAAAAAAAAAAAAAAAAAA\r\n")
                channel.send_exit_status(0)
                channel.shutdown_write()
                channel.recv(1)
                sys.exit(0)
            threading.Thread(target=accept_channels, args=(server, peer), daemon=True).start()
            channel.settimeout(15)
            channel.sendall(peer.initial.encode())
            while True:
                data = channel.recv(65536)
                if not data:
                    break
                if data == b"close-only":
                    channel.shutdown_write()
                    channel.recv(1)
                    break
                if data == b"geometry":
                    if resized.wait(4):
                        channel.sendall(peer.size.encode())
                elif data == b"finish":
                    channel.sendall_stderr(b"done\n")
                    channel.send_exit_status(0)
                    channel.shutdown_write()
                    channel.recv(1)
                    break
                else:
                    channel.sendall(data)
