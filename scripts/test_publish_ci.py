from contextlib import chdir
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import publish_ci
from store_google import client_resource


REPO = "X4BNet/boostssh-desktop"
MAIN = "refs/heads/main"
CLIENT = json.dumps({"installed": {
    "client_id": "697894035503-test_only.apps.googleusercontent.com",
    "client_secret": "synthetic-test-value",
    "project_id": "boostssh",
    "other": "ignored"
}})


class PortablePublishTests(unittest.TestCase):
    def setUp(self):
        self.enterContext(patch.dict(os.environ, GITHUB_REPOSITORY=REPO, GITHUB_EVENT_NAME="push",
                                     GITHUB_REF=MAIN, BOOSTSSH_GOOGLE_CLIENT_JSON=CLIENT))
        self.build = self.enterContext(patch.object(publish_ci.subprocess, "run"))
        self.temp = self.enterContext(tempfile.TemporaryDirectory())
        self.enterContext(chdir(self.temp))
        self.resource = None

    def test_release_refs_and_validation_builds(self):
        official = publish_ci.official_build
        self.assertTrue(official(REPO, "push", MAIN))
        self.assertTrue(official(REPO, "workflow_dispatch", MAIN))
        self.assertTrue(official(REPO, "push", "refs/tags/v1.2.3"))
        self.assertTrue(official(REPO, "release", "refs/tags/1.2.3-rc.1"))
        self.assertFalse(official("fork/boostssh-desktop", "push", MAIN))
        self.assertFalse(official(REPO, "pull_request", MAIN))
        self.assertFalse(official(REPO, "workflow_dispatch", "refs/heads/dev"))
        self.assertFalse(official(REPO, "release", "refs/tags/git-" + "ab" * 20))

    def test_official_build_requires_a_valid_client_before_publish(self):
        for value in ("", "{}", CLIENT.replace("boostssh", "other")):
            os.environ["BOOSTSSH_GOOGLE_CLIENT_JSON"] = value
            with self.assertRaisesRegex(ValueError, "BOOSTSSH_GOOGLE_CLIENT_JSON"):
                publish_ci.publish("win-x64")
        self.build.assert_not_called()

    def test_portable_launchers_require_the_exact_resource(self):
        for rid in ("win-x64", "win-arm64", "linux-x64"):
            with self.subTest(rid=rid):
                linux = rid == "linux-x64"
                launcher = Path("artifacts") / rid / ("BoostSSH" if linux else "BoostSSH.exe")
                launcher.parent.mkdir(parents=True)
                expected = client_resource(CLIENT)

                def package(command, check):
                    self.assertTrue(check)
                    self.assertNotIn("BOOSTSSH_GOOGLE_CLIENT_JSON", os.environ)
                    self.assertNotIn("synthetic-test-value", str(command))
                    self.resource = Path(command[-1])
                    if linux:
                        self.assertEqual("scripts/Publish-Linux.sh", command[-2])
                        self.assertEqual(expected, self.resource.read_bytes())
                    else:
                        self.assertEqual([rid, "-GoogleDesktopClient"], command[-3:-1])
                        self.assertEqual(expected, client_resource(self.resource.read_text(encoding="utf-8")))
                    launcher.write_bytes(b"BoostSSH.GoogleDesktop\0" +
                                         len(expected).to_bytes(4, "little") + expected)

                self.build.side_effect = package
                os.environ["BOOSTSSH_GOOGLE_CLIENT_JSON"] = CLIENT
                publish_ci.publish(rid)
                self.assertFalse(self.resource.exists())
                self.build.side_effect = None
                launcher.write_bytes(b"no resource")
                os.environ["BOOSTSSH_GOOGLE_CLIENT_JSON"] = CLIENT
                with self.assertRaisesRegex(ValueError, "packaging"):
                    publish_ci.publish(rid)

    def test_validation_build_does_not_pass_or_bundle_config(self):
        os.environ["GITHUB_EVENT_NAME"] = "pull_request"
        launcher = Path("artifacts/win-x64/BoostSSH.exe")
        launcher.parent.mkdir(parents=True)
        launcher.write_bytes(b"plain launcher")
        publish_ci.publish("win-x64")
        self.assertNotIn("-GoogleDesktopClient", self.build.call_args.args[0])
        self.assertNotIn("BOOSTSSH_GOOGLE_CLIENT_JSON", os.environ)
        launcher.write_bytes(b"BoostSSH.GoogleDesktop\0")
        with self.assertRaisesRegex(ValueError, "packaging"):
            publish_ci.publish("win-x64")
