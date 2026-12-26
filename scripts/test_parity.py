"""Offline parity gate tests. No branches, tracked files or repository refs are altered."""
import contextlib
import io
import json
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

if __package__:
    from . import parity
else:
    import parity


class ParityTests(unittest.TestCase):
    android = "a" * 40
    changed = "b" * 40
    sync = "feature/drive/src/main/java/com/example/drive/VaultCrypto.java"
    forward = "app/src/androidTest/java/com/example/PortForwardTest.java"

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.manifest = Path(temp.name) / "baseline.json"
        self.enter_patch(patch.object(parity, "MANIFEST", self.manifest))
        self.enter_patch(patch.object(parity, "git", self.git))
        self.refs = {"HEAD": self.android, "origin/main": self.changed}
        self.trees = {self.android: {self.sync: "1", self.forward: "2"}}
        self.trees[self.changed] = self.trees[self.android].copy()
        self.assertEqual(0, self.run_check("--record", "HEAD"))

    def enter_patch(self, mock):
        mock.start()
        self.addCleanup(mock.stop)

    def git(self, *args):
        if args[0] == "rev-parse":
            self.assertEqual(("--verify", "--end-of-options"), args[1:3])
            ref = args[-1].removesuffix("^{commit}")
            revision = self.refs.get(ref, ref)
            if revision not in self.trees:
                raise ValueError("Missing Git ref")
            return (revision + "\n").encode()
        self.assertEqual(("ls-tree", "-rz", "--full-tree"), args[:3])
        entries = []
        for path, content in self.trees[args[3]].items():
            mode = "100755" if content.endswith("+") else "100644"
            entries.append(f"{mode} blob {content[0] * 40}\t{path}\0".encode())
        return b"".join(entries)

    def run_check(self, *args):
        output = io.StringIO()
        with contextlib.redirect_stdout(output), contextlib.redirect_stderr(output):
            status = parity.main(args)
        self.output = output.getvalue()
        return status

    def test_checks_both_refs_even_if_one_matches_and_never_rewrites_the_baseline(self):
        baseline = self.manifest.read_bytes()
        self.trees[self.changed][self.sync] = "3"
        self.assertEqual(1, self.run_check("--target", "HEAD", "--target", "origin/main"))
        self.assertIn("HEAD (", self.output)
        self.assertIn("Unreviewed Android changes in origin/main", self.output)
        self.assertIn("Drive and backup / source", self.output)
        self.assertIn(f'M "{self.sync}"', self.output)
        self.assertIn("--record", self.output)
        self.assertEqual(baseline, self.manifest.read_bytes())
        self.assertEqual(0, self.run_check("--record", "origin/main"))
        self.assertEqual(self.changed, json.loads(self.manifest.read_bytes())["revision"])
        self.assertEqual(0, self.run_check("--target", "origin/main"))
        self.assertEqual(1, self.run_check())

    def test_reviewed_android_feature_ahead_of_main_is_enforced_on_windows_only(self):
        self.trees[self.changed][self.sync] = "3"
        self.assertEqual(2, self.run_check("--pre-merge-main", "origin/main"))
        self.assertEqual(0, self.run_check("--record", "HEAD", "--pre-merge-main", "origin/main"))
        self.assertEqual(0, self.run_check("--target", "HEAD", "--target", "origin/main"))
        self.refs["HEAD"] = self.changed
        self.assertEqual(1, self.run_check())
        self.refs["origin/main"] = "c" * 40
        self.trees["c" * 40] = {self.sync: "4", self.forward: "2"}
        self.assertEqual(1, self.run_check("--target", "origin/main"))
        self.refs["origin/main"] = self.android
        self.assertEqual(0, self.run_check("--target", "origin/main"))
        self.assertEqual(0, self.run_check("--record", "origin/main"))
        self.assertNotIn("preMergeMain", json.loads(self.manifest.read_bytes()))

    def test_lite_only_changes_do_not_hide_shared_drift_or_missing_icons(self):
        icon = "app/src/main/java/example/ConnectionIconPicker.java"
        self.trees[self.android][icon] = "4"
        self.assertEqual(0, self.run_check("--record", "HEAD", "--pre-merge-main", "origin/main"))
        next_main = "c" * 40
        self.refs["origin/main"] = next_main
        remote = self.trees[next_main] = self.trees[self.changed].copy()
        remote["lite/store/en-AU/02-terminal.png"] = "f"
        remote["lite/src/main/java/example/Terminal.java"] = "e"
        self.assertEqual(0, self.run_check("--target", "HEAD", "--target", "origin/main"))
        self.refs["HEAD"] = next_main
        self.assertEqual(1, self.run_check())
        self.assertIn(f'D "{icon}"', self.output)
        self.assertNotIn("02-terminal.png", self.output)
        for path in (self.sync, "settings.gradle", "scripts/publish-play-internal.py",
                     "lite-tools/src/main/java/Terminal.java", "app/src/main/res/lite/item.xml"):
            with self.subTest(path=path):
                self.trees[next_main] = {**remote, path: "7"}
                self.assertEqual(1, self.run_check("--target", "origin/main"))
                self.assertIn(path, self.output)
                self.assertNotIn(icon, self.output)
                self.assertNotIn("02-terminal.png", self.output)

    def test_test_only_changes_and_executable_modes_trigger_review(self):
        self.trees[self.changed][self.forward] = "2+"
        self.assertEqual(1, self.run_check("--target", "origin/main"))
        self.assertIn("SSH and forwarding / tests", self.output)
        self.assertNotIn("Drive and backup / source", self.output)

    def test_renames_deletions_new_modules_and_non_ascii_names_are_reported(self):
        remote = self.trees[self.changed]
        del remote[self.sync]
        remote["new-feature/src/main/Future.kt"] = "1"
        remote["app/src/screenOffAndroidTest/java/Terminal π.java"] = remote.pop(self.forward)
        self.assertEqual(1, self.run_check("--target", "origin/main"))
        self.assertIn(f'D "{self.sync}"', self.output)
        self.assertIn("Other Android modules / source", self.output)
        self.assertIn("Terminal / tests", self.output)
        self.assertIn("Terminal \\u03c0.java", self.output)

    def test_ignores_desktop_and_documentation_only_changes(self):
        remote = self.trees[self.changed]
        for name in ("windows/src/Anything.cs", "docs/SSH.md", ".github/workflows/windows.yml", "README.md"):
            remote[name] = "e"
        self.assertEqual(0, self.run_check("--target", "origin/main"))
        self.assertEqual(0, self.run_check())

    def test_shallow_checkout_still_checks_android_content(self):
        del self.trees[self.android]
        self.refs["HEAD"] = self.changed
        self.assertEqual(0, self.run_check())
        self.trees[self.changed][self.sync] = "8"
        self.assertEqual(1, self.run_check())
        self.assertIn("Drive and backup / source", self.output)
        self.assertIn("git fetch --depth=1", self.output)

    def test_fails_closed_on_missing_target_bad_manifest_and_empty_inventory(self):
        self.assertEqual(2, self.run_check("--target", "unfetched"))
        self.assertIn("Missing Git ref", self.output)
        self.trees[self.changed] = {"windows/file.cs": "2"}
        self.assertEqual(2, self.run_check("--record", "origin/main"))
        data = json.loads(self.manifest.read_bytes())
        data["sha256"] = "0" * 64
        self.manifest.write_text(json.dumps(data), encoding="utf-8")
        self.assertEqual(2, self.run_check())
        self.assertIn("hashes", self.output)
        for broken in ("{", "[]", "{}", '{"schemaVersion":1,"revision":"bad"}'):
            self.manifest.write_text(broken, encoding="utf-8")
            self.assertEqual(2, self.run_check())

    def test_groups_include_native_android_tests_and_shared_fixtures(self):
        for name, expected in {
            "native/kubernetes/bridge/stream_test.go": "Kubernetes / tests",
            "native/patches/libssh.diff": "SSH and forwarding / source",
            "app/src/test/java/example/backup/CodecTest.java": "Drive and backup / tests",
            "core/persistence/src/main/java/audit/TranscriptCodec.java": "Transcripts / source",
            "emulatorview/src/main/java/Screen.java": "Terminal / source",
            "test-fixtures/ssh/authorized_keys": "Build and fixtures / tests",
            "scripts/test-kubernetes-recovery.py": "Kubernetes / tests",
            "core/sessions/src/main/java/Service.java": "Sessions / source",
            "app/src/main/java/example/files/Editor.java": "Remote files / source",
        }.items():
            with self.subTest(path=name):
                self.assertEqual(expected, parity.domain(name))


class GitCommandTests(unittest.TestCase):
    def test_honors_nonzero_git_exit_code(self):
        with patch.object(subprocess, "run", return_value=subprocess.CompletedProcess([], 1, b"", b"missing")):
            with self.assertRaisesRegex(ValueError, "missing"):
                parity.resolve("absent")

    def test_requires_one_full_commit_id(self):
        with patch.object(parity, "git", return_value=b"1234\n"):
            with self.assertRaises(ValueError):
                parity.resolve("HEAD")


if __name__ == "__main__":
    unittest.main()
