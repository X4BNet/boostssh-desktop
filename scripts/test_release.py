import hashlib
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import release


SHA = "ab" * 20
GIT = "git-" + SHA
VERSION = "v1.2.3"


class ReleaseTests(unittest.TestCase):
    def setUp(self):
        output = tempfile.TemporaryDirectory()
        self.addCleanup(output.cleanup)
        self.folder = Path(output.name)
        for name in release.ASSETS:
            (self.folder / name).write_bytes(name.encode())
        self.releases = []
        self.tags = []
        self.files = {}
        self.events = []
        self.enterContext(patch.object(release, "api", self.api))
        self.enterContext(patch.object(release, "gh", self.upload))

    def api(self, endpoint, method="GET", data=None):
        if method == "GET":
            collection = endpoint.split("?")[0]
            return {"releases": self.releases, "tags": self.tags,
                    "releases/1/assets": list(self.files.values())}[collection]
        if method == "POST":
            self.assertEqual("releases", endpoint)
            self.assertEqual(SHA, data["target_commitish"])
            self.assertTrue(data["draft"])
            self.events.append("draft")
            self.releases.append(dict(data, id=1))
        else:
            self.assertEqual(("PATCH", "releases/1"), (method, endpoint))
            self.assertTrue(set(release.ASSETS) <= self.files.keys())
            self.events.append("publish")
            self.releases[0].update(data)
        return self.releases[0]

    def upload(self, command, operation, tag, *args):
        self.assertEqual(("release", "upload", self.releases[0]["tag_name"]), (command, operation, tag))
        self.events.append("checksums" if Path(args[0]).name == release.CHECKSUMS else "upload")
        for arg in args:
            if arg == "--clobber":
                continue
            path = Path(arg)
            if "--clobber" not in args:
                self.assertNotIn(path.name, self.files)
            data = path.read_bytes()
            self.files[path.name] = {"name": path.name, "state": "uploaded", "size": len(data),
                                     "digest": "sha256:" + hashlib.sha256(data).hexdigest()}

    def publish(self, tag=GIT):
        release.publish(self.folder, tag, SHA, "https://github.com/example/desktop")

    def version(self, name=VERSION):
        self.tags = [{"name": name, "commit": {"sha": SHA}}]

    def test_drive_instructions_only_for_official_downloads(self):
        notes = release.notes(GIT, SHA, "https://github.com/X4BNet/boostssh-desktop")
        self.assertIn("Choose **Sync**", notes)
        self.assertNotIn("omit the Google", notes)
        self.assertNotIn("Choose **Sync**", release.notes(VERSION, SHA, "https://github.com/example/fork"))

    def test_selection(self):
        select = release.release_tag
        self.assertEqual(GIT, select("push", "refs/heads/main", SHA))
        for tag in (VERSION, "1.2.3", "v2.0.0-rc.1+build.2"):
            for event in ("push", "release"):
                self.assertEqual(tag, select(event, "refs/tags/" + tag, SHA))
        for event, ref in (("pull_request", "refs/heads/main"), ("push", "refs/heads/feature"),
                           ("workflow_dispatch", "refs/heads/main"), ("release", "refs/tags/" + GIT),
                           ("push", "refs/tags/demo"), ("push", "refs/tags/v1/other")):
            self.assertIsNone(select(event, ref, SHA))
        with self.assertRaises(ValueError):
            select("push", "refs/heads/main", "main")

    def test_preview_publishes_once_and_preserves_original_binaries_on_retry(self):
        self.publish()
        self.assertEqual(["draft", "upload", "checksums", "publish"], self.events)
        self.assertTrue(self.releases[0]["prerelease"])
        self.assertEqual("false", self.releases[0]["make_latest"])
        self.assertEqual(set(release.ASSETS), set(self.files))
        self.version(GIT)
        (self.folder / release.ASSETS[0]).write_bytes(b"different rebuild")
        self.publish()
        self.assertEqual(["draft", "upload", "checksums", "publish"], self.events)

    def test_version_release_uses_the_pushed_tag_and_prerelease_status(self):
        self.version()
        self.publish(VERSION)
        self.assertFalse(self.releases[0]["prerelease"])
        self.assertEqual("legacy", self.releases[0]["make_latest"])
        self.assertEqual(VERSION, self.releases[0]["tag_name"])

    def test_candidate_is_not_latest(self):
        tag = "v2.0.0-rc.1"
        self.version(tag)
        self.publish(tag)
        self.assertTrue(self.releases[0]["prerelease"])
        self.assertEqual("false", self.releases[0]["make_latest"])

    def test_user_release_gets_missing_files_and_keeps_notes_and_visibility(self):
        self.version()
        for draft in (False, True):
            self.files.clear()
            self.events.clear()
            existing = {"id": 1, "tag_name": VERSION, "draft": draft, "body": "My release notes"}
            self.releases = [existing.copy()]
            self.files["other.zip"] = {"name": "other.zip"}
            self.publish(VERSION)
            self.assertEqual(["upload", "checksums"], self.events)
            self.assertEqual([existing], self.releases)
            self.assertEqual(set(release.ASSETS) | {"other.zip"}, set(self.files))

    def test_incomplete_upload_stays_draft_and_can_be_repaired(self):
        def partial(*args):
            self.upload(*args)
            del self.files[release.ASSETS[0]]
            raise OSError("Interrupted upload")
        with patch.object(release, "gh", partial), self.assertRaises(OSError):
            self.publish()
        self.assertTrue(self.releases[0]["draft"])
        self.assertNotIn(release.CHECKSUMS, self.files)
        self.publish()
        self.assertEqual(["draft", "upload", "upload", "checksums", "publish"], self.events)

    def test_partial_manual_release_keeps_existing_files_on_retry(self):
        self.version()
        self.releases = [{"id": 1, "tag_name": VERSION, "draft": False}]
        first, second = release.ASSETS[:2]
        self.upload("release", "upload", VERSION, str(self.folder / first))
        original = self.files[first].copy()
        (self.folder / first).write_bytes(b"rebuilt")
        self.publish(VERSION)
        self.assertEqual(original, self.files[first])
        self.assertIn(second, self.files)
        self.assertIn(original["digest"][7:], (self.folder / release.CHECKSUMS).read_text())

    def test_conflicting_checksums_stop_upload_to_existing_release(self):
        self.version()
        self.releases = [{"id": 1, "tag_name": VERSION, "draft": False}]
        self.upload("release", "upload", VERSION, str(self.folder / release.CHECKSUMS))
        with self.assertRaisesRegex(ValueError, "conflicts"):
            self.publish(VERSION)
        self.assertEqual([release.CHECKSUMS], list(self.files))

    def test_digest_mismatch_blocks_publication(self):
        def corrupt(*args):
            self.upload(*args)
            self.files[release.ASSETS[0]]["digest"] = "sha256:" + "0" * 64
        with patch.object(release, "gh", corrupt), self.assertRaises(ValueError):
            self.publish()
        self.assertTrue(self.releases[0]["draft"])

    def test_existing_version_suppresses_preview_and_stale_tags_are_rejected(self):
        self.version()
        self.publish()
        self.assertEqual([], self.events)
        self.tags[0]["commit"]["sha"] = "ba" * 20
        with self.assertRaises(ValueError):
            self.publish(VERSION)
        self.tags.clear()
        with self.assertRaises(ValueError):
            self.publish(VERSION)
        self.assertEqual([], self.events)
