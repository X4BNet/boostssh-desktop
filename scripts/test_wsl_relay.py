"""Resolve the exported Windows relay without requiring a Windows install or WSL."""
from pathlib import Path
import runpy
import tempfile
import unittest
from unittest.mock import patch


Relay = runpy.run_path(str(Path(__file__).resolve().parents[1] / "assets/agent/boostssh-agent.py"))["Relay"]
APP = r"D:\Program Files\WindowsApps\Example.BoostSSH_1.2.3.0_x64__abcdefghijklm\BoostSSH.exe"


class RelayTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.marker = Path(tmp.name) / "wsl-version"

    def test_portable_ignores_store_marker(self):
        self.marker.write_bytes(b"1.3.0.0")
        exe = r"C:\A B\BoostSSH-win-x64.exe"
        self.assertEqual(exe, Relay(exe, None).target())

    def test_new_client_in_existing_shell_resolves_updated_package(self):
        relay = Relay(APP, self.marker)
        self.marker.write_bytes(b"1.2.3.0")
        self.assertEqual(APP, relay.target())
        self.marker.write_bytes(b"1.10.0.0")
        self.assertEqual(APP.replace("1.2.3.0", "1.10.0.0"), relay.target())
        self.marker.write_bytes(b"1.9.0.0")
        with self.assertRaises(ValueError):
            relay.target()

    def test_missing_invalid_or_downgraded_marker_has_no_fallback(self):
        relay = Relay(APP, self.marker)
        with self.assertRaises(FileNotFoundError):
            relay.target()
        for marker in (b"", b"1.2.3", b"1.2.2.0", b"02.0.0.0", b"65536.0.0.0",
                       b"1.2.3.4\n", b"1.2.3.4_x64__other", b"1.2.3.4\\..\\other", b"\xff"):
            with self.subTest(marker=marker), self.assertRaises(ValueError):
                self.marker.write_bytes(marker)
                relay.target()

    def test_wslpath_must_resolve_to_an_executable_absolute_path(self):
        self.marker.write_bytes(b"1.2.3.0")
        relay = Relay(APP, self.marker)
        with patch("subprocess.check_output", return_value="BoostSSH.exe") as convert, \
             patch("os.access", return_value=True) as access:
            with self.assertRaises(OSError):
                relay.executable()
            convert.assert_called_once_with(["/usr/bin/wslpath", "-u", APP], text=True)
            convert.return_value = "/mnt/d/My App/BoostSSH.exe\n"
            self.assertEqual("/mnt/d/My App/BoostSSH.exe", relay.executable())
            access.return_value = False
            with self.assertRaises(OSError):
                relay.executable()
