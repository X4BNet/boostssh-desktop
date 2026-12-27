import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch
import zipfile

from submit_store import submit


class SubmitStoreTests(unittest.TestCase):
    def setUp(self):
        root = self.enterContext(tempfile.TemporaryDirectory())
        self.package = Path(root) / "BoostSSH-1.2.3.0-x64.msix"
        with zipfile.ZipFile(self.package, "w") as archive:
            archive.writestr("AppxManifest.xml", '<Package><Identity Name="Example.App"/></Package>')
        self.app = {"Id": "product", "PackageIdentityName": "Example.App",
                    "PendingApplicationSubmission": None, "LastPublishedApplicationSubmission": {"Id": "1"}}
        self.published = {"Id": "1", "Visibility": "Private", "Pricing": {"PriceId": "Free"}}
        self.draft = {"Id": "2", "Status": "PendingCommit", "Visibility": "Private", "Pricing": {"PriceId": "Free"},
                      "ApplicationPackages": [{"FileStatus": "PendingDelete", "FileName": "old.msix"},
                                              {"FileStatus": "PendingUpload", "FileName": self.package.name}],
                      "TargetPublishMode": "Immediate", "NotesForCertification": "Private notes"}
        self.calls = []
        self.on_update = lambda: None
        self.enterContext(patch("submit_store.subprocess.run", side_effect=self.cli))

    def cli(self, args, *, input, stdout, stderr):
        self.assertEqual(subprocess.PIPE, stdout)
        self.assertEqual(subprocess.DEVNULL, stderr)
        self.assertNotIn("Private notes", str(args))
        self.calls.append(args[1:])
        if args[1] == "publish":
            self.assertEqual(["publish", str(self.package), "--appId", "product", "--priceId", "Free", "--noCommit"], args[1:])
            self.app["PendingApplicationSubmission"] = {"Id": "2"}
        elif args[1:3] == ["submission", "update"]:
            self.assertEqual(["product", "-"], args[3:])
            self.assertEqual({**self.draft, "TargetPublishMode": "Manual"}, json.loads(input))
            self.draft.update(json.loads(input))
            self.on_update()
        response = self.draft if self.app["PendingApplicationSubmission"] else self.published
        if args[1] == "apps":
            response = self.app
        return subprocess.CompletedProcess(args, 0, json.dumps(response).encode())

    def test_only_verified_manual_draft_is_committed(self):
        submit("product", self.package)
        self.assertEqual(["apps get", "submission get", "publish", "apps get", "submission get", "submission update",
                          "apps get", "submission get", "submission publish"],
                         [" ".join(call[:2]) if call[0] != "publish" else "publish" for call in self.calls])

    def test_existing_draft_unpublished_or_wrong_product_never_upload(self):
        for key, value in [("PendingApplicationSubmission", {"Id": "3"}),
                           ("LastPublishedApplicationSubmission", None), ("PackageIdentityName", "Different")]:
            with patch.dict(self.app, {key: value}), self.assertRaises(ValueError):
                submit("product", self.package)
        self.assertEqual([["apps", "get", "product"]] * 3, self.calls)

    def test_only_existing_free_private_product_can_receive_upload(self):
        for changes in ({"Id": "other"}, {"Visibility": "Public"}, {"Visibility": "Hidden"},
                        {"Visibility": None}, {"Visibility": "private"}, {"Pricing": {"PriceId": "Tier2"}},
                        {"Pricing": None}):
            with self.subTest(changes=changes), patch.dict(self.published, changes), self.assertRaises(ValueError):
                submit("product", self.package)
        with patch.dict(self.published), self.assertRaises(ValueError):
            del self.published["Visibility"]
            submit("product", self.package)
        self.assertTrue(all(call[1] == "get" for call in self.calls))

    def test_unexpected_draft_audience_or_price_stops_before_metadata_change(self):
        for changes in ({"Visibility": "Public"}, {"Visibility": "Hidden"}, {"Visibility": None},
                        {"Pricing": {"PriceId": "Base"}}):
            self.app["PendingApplicationSubmission"] = None
            with self.subTest(changes=changes), patch.dict(self.draft, changes), self.assertRaises(ValueError):
                submit("product", self.package)
        self.assertNotIn(["submission", "update", "product", "-"], self.calls)
        self.assertNotIn(["submission", "publish", "product"], self.calls)

    def test_changed_draft_or_unconfirmed_hold_never_commit(self):
        for changes in ({"Id": "1"}, {"TargetPublishMode": "Immediate"}, {"Pricing": {"PriceId": "Tier2"}},
                        {"Visibility": "Public"}, {"Visibility": "Hidden"}, {"Visibility": None},
                        {"Status": "PendingPublication"}, {"ApplicationPackages": []}):
            with self.subTest(changes=changes):
                self.app["PendingApplicationSubmission"] = None
                self.on_update = lambda: self.draft.update(changes)
                with patch.dict(self.draft), self.assertRaises(ValueError):
                    submit("product", self.package)
        self.assertNotIn(["submission", "publish", "product"], self.calls)

    def test_cli_failure_halts_submission(self):
        with patch("submit_store.subprocess.run", return_value=subprocess.CompletedProcess([], 1)) as run:
            with self.assertRaises(RuntimeError):
                submit("product", self.package)
            run.assert_called_once()
