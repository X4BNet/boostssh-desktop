"""Disposable multiple-session test device. Loopback only, no command execution."""
import socket
import threading
import time
import sys
import paramiko


class Peer(paramiko.ServerInterface):
    def __init__(self):
        self.ready = threading.Event()

    def check_auth_password(self, username, password):
        if username == "load" and password == "synthetic":
            return paramiko.AUTH_SUCCESSFUL
        return paramiko.AUTH_FAILED

    def get_allowed_auths(self, username):
        return "password"

    def check_channel_request(self, kind, _):
        return paramiko.OPEN_SUCCEEDED if kind == "session" else paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED

    def check_channel_pty_request(self, *args):
        return True

    def check_channel_window_change_request(self, *args):
        return True

    def check_channel_shell_request(self, channel):
        self.ready.set()
        return True


key = paramiko.RSAKey.generate(2048)
lock = threading.Lock()
opened = set()


def mark(n, opening):
    with lock:
        if opening:
            opened.add(n)
        else:
            opened.discard(n)
        print("active", len(opened), n, flush=True)


def serve(conn, n):
    with conn:
        with paramiko.Transport(conn) as session:
            session.add_server_key(key)
            peer = Peer()
            session.start_server(server=peer)
            channel = session.accept(15)
            if channel is None or not peer.ready.wait(10):
                return
            mark(n, True)
            try:
                channel.sendall(f"Session {n} > ".encode())
                while data := channel.recv(32768):
                    channel.sendall(data)
            finally:
                mark(n, False)


with socket.socket() as listener:
    listener.bind(("127.0.0.1", 0))
    listener.listen(100)
    print(listener.getsockname()[1], key.get_base64(), flush=True)
    for index in range(100):
        sock, _ = listener.accept()
        threading.Thread(target=serve, args=(sock, index), daemon=True).start()
    # Keep the listener count fixed: reconnecting cannot substitute a fresh shell.
    listener.close()
    sys.stdin.readline()
