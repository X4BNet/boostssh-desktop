from contextlib import redirect_stdout
from io import BytesIO, StringIO
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch
import zipfile

from submit_store import main, submit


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
        self.log = self.enterContext(redirect_stdout(StringIO()))
        self.enterContext(patch.dict(os.environ, {
            "GITHUB_ACTIONS": "true", "ACTIONS_ID_TOKEN_REQUEST_TOKEN": "runner-token",
            "ACTIONS_ID_TOKEN_REQUEST_URL": "https://example.test/token?api-version=2",
            "TENANT": "tenant", "CLIENT": "client", "SELLER": "123", "PRODUCT_ID": "product",
            "MSIX_PATH": str(self.package), "MSSTORE_CLIENT_ASSERTION_FILE": "unused",
        }, clear=True))
        self.request = self.enterContext(patch("submit_store.urlopen", side_effect=self.oidc))
        self.enterContext(patch("submit_store.subprocess.run", side_effect=self.cli))

    def oidc(self, request, *, timeout):
        self.assertEqual("https://example.test/token?api-version=2&audience=api://AzureADTokenExchange", request.full_url)
        self.assertEqual("Bearer runner-token", request.get_header("Authorization"))
        return BytesIO(json.dumps({"value": f"header.payload.signature{self.request.call_count}"}).encode())

    def cli(self, args, *, input, stdout, stderr, env):
        assertion = f"header.payload.signature{len(self.calls) + 1}"
        self.assertEqual(assertion, env["MSSTORE_CLIENT_ASSERTION"])
        self.assertIn(f"::add-mask::{assertion}\n", self.log.getvalue())
        self.assertNotIn(assertion, str(args))
        for key in ("ACTIONS_ID_TOKEN_REQUEST_URL", "ACTIONS_ID_TOKEN_REQUEST_TOKEN", "MSSTORE_CLIENT_ASSERTION_FILE",
                    "TENANT", "SELLER", "CLIENT"):
            self.assertNotIn(key, env)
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

    def test_fresh_masked_assertion_for_configuration_and_each_command(self):
        main()
        self.assertEqual(["reconfigure", "--tenantId", "tenant", "--sellerId", "123", "--clientId", "client",
                          "--clientAssertion"], self.calls[0])
        self.assertEqual(["submission", "publish", "product"], self.calls[-1])
        self.assertEqual(len(self.calls), self.request.call_count)
        self.assertNotIn("runner-token", self.log.getvalue())
        self.assertNotIn("MSSTORE_CLIENT_ASSERTION", os.environ)

    def test_no_cli_or_sensitive_output_on_oidc_failure(self):
        for response in (b"private", b'{"value":"private\\n::error::leak"}', b'{"value":null}', OSError("private")):
            self.request.side_effect = [BytesIO(response) if isinstance(response, bytes) else response]
            with self.assertRaisesRegex(RuntimeError, "^Could not obtain a GitHub OIDC assertion for Microsoft Store$"):
                main()
        self.assertEqual([], self.calls)
        self.assertEqual("", self.log.getvalue())

    def test_incomplete_configuration_stops_before_authentication(self):
        with patch.dict(os.environ, {"CLIENT": ""}), self.assertRaises(ValueError):
            main()
        self.request.assert_not_called()
        self.assertEqual([], self.calls)

    def test_oidc_failure_after_upload_stops_before_commit(self):
        def lose_runner_token(request, *, timeout):
            if self.app["PendingApplicationSubmission"]:
                raise OSError("private")
            return self.oidc(request, timeout=timeout)

        self.request.side_effect = lose_runner_token
        with self.assertRaisesRegex(RuntimeError, "GitHub OIDC"):
            main()
        self.assertEqual("publish", self.calls[-1][0])
        self.assertNotIn("private", self.log.getvalue())

    def test_malformed_cli_response_is_not_logged(self):
        with patch("submit_store.subprocess.run", return_value=subprocess.CompletedProcess([], 0, b"private")):
            with self.assertRaisesRegex(RuntimeError, "^Invalid JSON from Microsoft Store$"):
                submit("product", self.package)
        self.assertNotIn("private", self.log.getvalue())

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
