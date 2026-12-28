"""Offline checks for the fail-closed disposable cluster runner."""
import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

from native.kubernetes.integration import run


class KubernetesIntegrationTests(unittest.TestCase):
    def test_archive_is_verified_before_any_extraction(self):
        with tempfile.TemporaryDirectory() as work:
            dest = Path(work)
            archive = dest / "invalid.tar.gz"
            archive.write_bytes(b"not an envtest archive")
            with self.assertRaisesRegex(ValueError, "checksum mismatch"):
                run.unpack(archive, dest)
            self.assertEqual([archive], list(dest.iterdir()))

    def test_default_engine_is_the_linux_package_copy(self):
        root = Path(__file__).resolve().parents[1]
        self.assertEqual(root / "artifacts/linux-x64/boostssh-kube-engine-1.37", run.DEFAULT_ENGINE)

    @patch.object(run.subprocess, "run")
    def test_missing_and_skipped_live_cases_cannot_pass_the_job(self, invoke):
        # A successful go process can still skip TestWorkspace or a subtest.
        for action in (None, "skip"):
            with self.subTest(action=action):
                events = [{"Action": "pass", "Test": "TestWorkspace/" + name}
                          for name in ("ConfigMap", "OwnershipAndStaleReviews", "Watch")]
                if action:
                    events.append({"Action": action, "Test": "TestWorkspace/Helm"})
                events.append({"Action": "pass", "Test": "TestWorkspace"})
                invoke.return_value = subprocess.CompletedProcess([], 0, "\n".join(map(json.dumps, events)))
                with self.assertRaisesRegex(RuntimeError, "TestWorkspace/Helm"):
                    run.exercise(run.DEFAULT_ENGINE, Path("assets"))

    @patch.object(run.subprocess, "run")
    def test_go_failure_is_fatal_even_after_subtests_pass(self, invoke):
        output = "\n".join(json.dumps({"Action": "pass", "Test": "TestWorkspace/" + name})
                           for name in ("ConfigMap", "OwnershipAndStaleReviews", "Helm", "Watch"))
        invoke.return_value = subprocess.CompletedProcess([], 1, output)
        with self.assertRaises(subprocess.CalledProcessError):
            run.exercise(run.DEFAULT_ENGINE, Path("assets"))
