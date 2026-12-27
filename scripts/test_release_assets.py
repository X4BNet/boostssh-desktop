import hashlib
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import zipfile

import release_assets


class ReleaseAssetsTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        root = Path(temp.name)
        checkout = root / "source"
        self.artifacts = root / "artifacts"
        self.output = root / "release"
        self.enterContext(patch.object(release_assets, "ROOT", checkout))
        self.notices = {}
        self.inputs = []

        def write(path, data):
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(data)
            self.inputs.append(path)

        def notice(base, name):
            self.notices[name] = name.encode()
            write(base / name, self.notices[name])

        for rid, artifact in (("win-x64", "BoostSSH-win-x64"),
                              ("win-arm64", "BoostSSH-win-arm64-UNTESTED")):
            base = self.artifacts / artifact
            write(base / "artifacts" / rid / "BoostSSH.exe", rid.encode())
            for name in ("LICENSE", "THIRD_PARTY_NOTICES.md", "assets/license_unicode_cldr.txt",
                         "assets/licenses/Terminal-fonts.txt", "src/BoostSSH/Fonts/OFL.txt", f"native/out/{rid}/NOTICES.txt"):
                notice(base, name)
            for pack in ("microsoft.netcore.app.runtime", "microsoft.netcore.app.runtime.nativeaot"):
                for filename in ("LICENSE.TXT", "THIRD-PARTY-NOTICES.TXT"):
                    notice(base, f"artifacts/notices/{rid}/{pack}.{rid}/{filename}")
        notice(checkout, "native/README.md")
        notice(checkout, "native/patches/libssh-client-agent.patch")
        write(self.artifacts / "BoostSSH-linux-x64/BoostSSH-linux-x64.tar.gz", b"linux\x00archive")

    def test_exact_downloads_notices_and_checksums(self):
        for name in ("Windows-test-evidence/run.trx", "BoostSSH-win-x64/artifacts/win-x64/extra.exe",
                     "BoostSSH-win-arm64-UNTESTED/artifacts/notices/win-arm64/unrelated.TXT"):
            path = self.artifacts / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(b"unrelated")
        release_assets.prepare(self.artifacts, self.output)
        expected = {
            "BoostSSH-win-x64.exe": b"win-x64",
            "BoostSSH-win-arm64-UNTESTED.exe": b"win-arm64",
            "BoostSSH-linux-x64.tar.gz": b"linux\x00archive",
        }
        for name, data in expected.items():
            self.assertEqual((self.output / name).read_bytes(), data)
        with zipfile.ZipFile(self.output / "BoostSSH-notices.zip") as archive:
            self.assertEqual(archive.namelist(), sorted(self.notices))
            for name, data in self.notices.items():
                self.assertEqual(archive.read(name), data)
        expected["BoostSSH-notices.zip"] = (self.output / "BoostSSH-notices.zip").read_bytes()
        self.assertEqual(release_assets.ASSETS, (*expected, "SHA256SUMS"))
        self.assertCountEqual((p.name for p in self.output.iterdir()), release_assets.ASSETS)
        sums = "".join(f"{hashlib.sha256(data).hexdigest()}  {name}\n" for name, data in expected.items())
        self.assertEqual((self.output / "SHA256SUMS").read_bytes(), sums.encode("ascii"))

    def test_repeatable_archive(self):
        other = self.output.with_name("repeat")
        release_assets.prepare(self.artifacts, self.output)
        release_assets.prepare(self.artifacts, other)
        for name in release_assets.ASSETS:
            self.assertEqual((other / name).read_bytes(), (self.output / name).read_bytes())

    def test_missing_or_empty_input_never_creates_a_partial_release(self):
        for path in self.inputs:
            with self.subTest(path=path):
                data = path.read_bytes()
                path.unlink()
                with self.assertRaises(ValueError):
                    release_assets.prepare(self.artifacts, self.output)
                path.write_bytes(b"")
                with self.assertRaises(ValueError):
                    release_assets.prepare(self.artifacts, self.output)
                self.assertFalse(self.output.exists())
                path.write_bytes(data)

    def test_mismatched_notices_and_stale_output_are_rejected(self):
        license_path = self.artifacts / "BoostSSH-win-x64/LICENSE"
        license_path.write_bytes(b"mismatched")
        with self.assertRaisesRegex(ValueError, "LICENSE"):
            release_assets.prepare(self.artifacts, self.output)
        license_path.write_bytes(self.notices["LICENSE"])
        self.output.mkdir()
        unrelated = self.output / "previous"
        unrelated.write_bytes(b"unchanged")
        with self.assertRaisesRegex(ValueError, "empty"):
            release_assets.prepare(self.artifacts, self.output)
        self.assertEqual(unrelated.read_bytes(), b"unchanged")


if __name__ == "__main__":
    unittest.main()
