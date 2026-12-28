from contextlib import redirect_stdout
from io import BytesIO, StringIO
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import call, patch
from urllib.error import HTTPError
from urllib.parse import parse_qs
import zipfile

import store_flight as flight


TENANT = "11111111-1234-1234-1234-123456789000"
CLIENT = "22222222-1234-1234-1234-123456789000"
ID = "33333333-1234-1234-1234-123456789000"
NAME = "BoostSSH Internal Testers"
GROUP = "1152921504606962205"
URL = "https://manage.devcenter.microsoft.com/v1.0/my/applications/9P2RT8D1RBQF"
BLOB = "https://productingestionbin1.blob.core.windows.net/ingestion/upload?sig=private-sas"
PATH = f"/flights/{ID}"
SUBS = PATH + "/submissions"
DRAFT = SUBS + "/3"
DELIVERY = {"isMandatoryUpdate": False, "packageRollout": {"isPackageRollout": False}}


class StoreFlightTests(unittest.TestCase):
    def setUp(self):
        root = self.enterContext(tempfile.TemporaryDirectory())
        self.package = Path(root) / "BoostSSH-1.2.10.0-x64.msix"
        with zipfile.ZipFile(self.package, "w") as archive:
            archive.writestr("AppxManifest.xml", '<Package><Identity Name="Test.App" Publisher="CN=Example" '
                             'ProcessorArchitecture="x64" Version="1.2.10.0"/></Package>')
        self.enterContext(patch.dict(os.environ, {
            "PRODUCT_ID": "9P2RT8D1RBQF", "TENANT": TENANT, "CLIENT": CLIENT,
            "FLIGHT_NAME": NAME, "GROUP_ID": GROUP, "MSIX_PATH": str(self.package),
        }, clear=True))
        self.log = self.enterContext(redirect_stdout(StringIO()))
        self.assertion = self.enterContext(patch("store_flight.github_assertion", return_value="private.jwt.token"))
        opener = self.enterContext(patch("store_flight.build_opener"))
        opener.return_value.open.side_effect = self.handle
        self.sleep = self.enterContext(patch("store_flight.time.sleep"))
        self.app = {"id": flight.PRODUCT, "packageIdentityName": "Test.App", "publisherName": "CN=Example",
                    "lastPublishedApplicationSubmission": {"id": "1"}}
        self.base = {"id": "1", "status": "Published", "applicationPackages": [{"version": "1.0.0.1"}],
                     "notesForCertification": "private-notes", "visibility": "Public"}
        self.target = {"flightId": ID, "friendlyName": NAME, "groupIds": [GROUP],
                       "lastPublishedFlightSubmission": {"id": "2"}, "pendingFlightSubmission": None}
        self.listing = {"value": [self.target], "totalCount": 1}
        self.old = {"id": "2", "flightId": ID, "status": "Published", "targetPublishMode": "Immediate",
                    "packageDeliveryOptions": DELIVERY, "flightPackages": [
                        {"fileName": "old.msix", "fileStatus": "Uploaded", "version": "1.2.9.0", "architecture": "X64"}]}
        self.draft = {"id": "3", "flightId": ID, "status": "PendingCommit", "fileUploadUrl": BLOB,
                      "flightPackages": self.old["flightPackages"], "targetPublishMode": "Manual"}
        self.writes = []
        self.after_upload = lambda: None
        self.status = "PreProcessing"

    def handle(self, request, *, timeout):
        url = request.full_url
        method = request.get_method()
        self.assertGreater(timeout, 0)
        if url == f"https://login.microsoftonline.com/{TENANT}/oauth2/v2.0/token":
            self.assertIsNone(request.get_header("Authorization"))
            self.assertEqual(method, "POST")
            form = parse_qs(request.data.decode())
            self.assertEqual(form["scope"], ["https://manage.devcenter.microsoft.com/.default"])
            self.assertEqual(form["client_id"], [CLIENT])
            self.assertEqual(form["client_assertion"], ["private.jwt.token"])
            self.assertEqual(form["grant_type"], ["client_credentials"])
            self.assertNotIn("client_secret", form)
            return BytesIO(b'{"access_token":"private-bearer","expires_in":3600}')
        if url == BLOB:
            self.assertEqual(method, "PUT")
            self.assertIsNone(request.get_header("Authorization"))
            self.assertEqual(request.get_header("X-ms-blob-type"), "BlockBlob")
            data = request.data.read()
            self.assertEqual(len(data), int(request.get_header("Content-length")))
            with zipfile.ZipFile(BytesIO(data)) as archive:
                self.assertEqual(archive.namelist(), [self.package.name])
                self.assertEqual(archive.read(self.package.name), self.package.read_bytes())
            self.writes.append(("PUT", "blob"))
            self.after_upload()
            result = BytesIO()
            result.status = 201
            return result
        self.assertEqual(request.get_header("Authorization"), "Bearer private-bearer")
        self.assertTrue(url.startswith(URL))
        path = url.removeprefix(URL)
        if method == "GET":
            data = {"": self.app, "/submissions/1": self.base, "/listflights": self.listing,
                    PATH: self.target, SUBS + "/2": self.old, DRAFT: self.draft,
                    DRAFT + "/status": {"status": self.status}}[path]
            if data is None:
                raise HTTPError(url, 404, "private-message", {}, None)
        else:
            self.writes.append((method, path))
            if (method, path) == ("POST", "/flights"):
                self.assertEqual(json.loads(request.data), {"friendlyName": NAME, "groupIds": [GROUP]})
                data = self.target
            elif (method, path) == ("POST", SUBS):
                self.assertIsNone(request.data)
                self.assertIsNone(self.target.get("pendingFlightSubmission"))
                self.target["pendingFlightSubmission"] = {"id": "3"}
                data = self.draft
            elif (method, path) == ("PUT", DRAFT):
                payload = json.loads(request.data)
                self.assertEqual(set(payload), {"targetPublishMode", "packageDeliveryOptions", "flightPackages",
                                                "notesForCertification"})
                self.draft.update(payload)
                data = self.draft
            elif (method, path) == ("POST", DRAFT + "/commit"):
                self.assertIsNone(request.data)
                data = {"status": "CommitStarted"}
            else:
                self.fail(f"Unexpected Store write {method} {path}")
        return BytesIO(json.dumps(data).encode())

    def test_flight_only_upload_and_automatic_delivery(self):
        flight.main()
        self.assertEqual(self.writes, [("POST", SUBS), ("PUT", DRAFT), ("PUT", "blob"), ("POST", DRAFT + "/commit")])
        old, new = self.draft["flightPackages"]
        self.assertEqual(old["fileStatus"], "PendingDelete")
        self.assertEqual(new, {"fileName": self.package.name, "fileStatus": "PendingUpload",
                               "minimumSystemRam": "None", "minimumDirectXVersion": "None"})
        self.assertEqual(self.draft["targetPublishMode"], "Immediate")
        self.assertEqual(self.draft["packageDeliveryOptions"], DELIVERY)
        self.assertEqual(self.draft["notesForCertification"], "private-notes")
        self.assertNotIn("private", self.log.getvalue())
        self.assertion.assert_called_once()

    def test_first_flight_from_empty_account(self):
        self.listing = None  # 404 from listflights
        self.target["lastPublishedFlightSubmission"] = None
        self.draft["flightPackages"] = []
        flight.main()
        self.assertEqual(self.writes[0], ("POST", "/flights"))
        self.assertEqual(len(self.draft["flightPackages"]), 1)
        self.assertEqual(self.writes[-1], ("POST", DRAFT + "/commit"))

    def test_empty_initial_flight_draft_is_completed_without_creating_a_second_submission(self):
        self.target.update(lastPublishedFlightSubmission=None, pendingFlightSubmission={"id": "3"})
        self.draft["flightPackages"] = []
        flight.main()
        self.assertEqual(self.writes, [("PUT", DRAFT), ("PUT", "blob"), ("POST", DRAFT + "/commit")])
        self.assertEqual(self.draft["flightPackages"][0]["fileName"], self.package.name)
        self.assertEqual(self.draft["targetPublishMode"], "Immediate")

    def test_initial_draft_with_a_package_or_published_history_is_never_overwritten(self):
        self.target.update(lastPublishedFlightSubmission=None, pendingFlightSubmission={"id": "3"})
        with self.assertRaises(flight.FlightError):
            flight.main()
        self.draft["flightPackages"] = []
        self.target["lastPublishedFlightSubmission"] = {"id": "2"}
        with self.assertRaises(flight.FlightError):
            flight.main()
        self.assertFalse(self.writes)

    def test_configuration_and_nonflight_writes_rejected_before_authentication(self):
        for change in ({"TENANT": "../tenant"}, {"CLIENT": ""}, {"GROUP_ID": ""}, {"GROUP_ID": "1,2"},
                       {"MSIX_PATH": ""}, {"FLIGHT_NAME": ""}, {"PRODUCT_ID": "9P2RT8D1RBQG"}):
            with self.subTest(change=change), patch.dict(os.environ, change), self.assertRaises(flight.FlightError):
                flight.main()
        for method, path in (("POST", "/submissions"), ("POST", PATH + "/../../submissions"),
                             ("DELETE", DRAFT), ("PUT", "/flights")):
            with self.assertRaises(flight.FlightError):
                flight.Store(TENANT, CLIENT).call(method, path)
        self.assertion.assert_not_called()

    def test_safe_federation_error_without_response_body_or_request(self):
        body = BytesIO(b'{"error_description":"AADSTS700213: private-subject"}')
        failure = HTTPError("https://example.test", 400, "private-details", {}, body)
        with patch("store_flight.build_opener") as opener, self.assertRaises(flight.FlightError) as error:
            opener.return_value.open.side_effect = failure
            flight.main()
        self.assertIn("AADSTS700213", str(error.exception))
        self.assertNotIn("private", str(error.exception) + self.log.getvalue())
        self.sleep.assert_not_called()

    def test_transient_failures_retry_reads_but_never_repeat_posts(self):
        failure = lambda: HTTPError(URL, 503, "private-details", {}, None)
        with patch("store_flight.build_opener") as opener:
            request = flight.Request(URL)
            opener.return_value.open.side_effect = [failure(), failure(), BytesIO(b'{"ok":true}')]
            self.assertEqual(flight.send(request, "read"), {"ok": True})
            self.assertEqual(self.sleep.call_args_list, [call(5), call(10)])
            opener.return_value.open.side_effect = [failure()]
            with self.assertRaisesRegex(flight.FlightError, "503"):
                flight.send(flight.Request(URL, method="POST"), "write")
            self.assertEqual(self.sleep.call_count, 2)

    def test_published_product_must_match_package_and_advance_version(self):
        for change in ({"id": "other"}, {"packageIdentityName": "wrong"}, {"publisherName": "different"},
                       {"lastPublishedApplicationSubmission": None}):
            with self.subTest(change=change), patch.dict(self.app, change), self.assertRaises(flight.FlightError):
                flight.main()
        self.base["applicationPackages"][0]["version"] = "1.2.10.1"
        with self.assertRaises(flight.FlightError):
            flight.main()
        self.assertFalse(self.writes)

    def test_ambiguous_wrong_or_incomplete_flights_never_write(self):
        for change in ({"groupIds": []}, {"groupIds": ["wrong"]}, {"groupIds": [GROUP, "other"]},
                       {"friendlyName": NAME.upper()}, {"flightId": "../submissions"}):
            with self.subTest(change=change), patch.dict(self.target, change), self.assertRaises(flight.FlightError):
                flight.main()
        for change in ({"value": [self.target, self.target], "totalCount": 2}, {"totalCount": 2},
                       {"@nextLink": "private-next"}):
            with self.subTest(change=change), patch.dict(self.listing, change), self.assertRaises(flight.FlightError):
                flight.main()
        self.assertFalse(self.writes)

    def test_existing_drafts_and_failed_submissions_never_replaced(self):
        self.target["pendingFlightSubmission"] = {"id": "3"}
        for status in ("PendingCommit", "CommitFailed", "CertificationFailed", "Canceled", "Unknown"):
            with self.subTest(status=status), patch.dict(self.draft, status=status), self.assertRaises(flight.FlightError):
                flight.main()
        self.assertFalse(self.writes)

    def test_already_accepted_version_is_idempotent(self):
        self.old["flightPackages"][0].update(version="1.2.10.5", fileName=self.package.name)
        flight.main()
        self.target.update(lastPublishedFlightSubmission=None, pendingFlightSubmission={"id": "2"})
        self.old["status"] = "Certification"
        flight.main()
        self.assertFalse(self.writes)
        self.sleep.assert_not_called()

    def test_duplicate_or_older_build_never_submits(self):
        for number in ("1.2.10.0", "1.2.11.0", "2.0.0.0", "invalid"):
            self.old["flightPackages"][0]["version"] = number
            with self.subTest(number=number), self.assertRaises(flight.FlightError):
                flight.main()
        self.assertFalse(self.writes)

    def test_unexpected_draft_packages_stop_before_upload(self):
        for package in ({"version": "1.2.11.0"}, {"version": "1.2.9.0", "architecture": "ARM"}):
            with patch.dict(self.draft, flightPackages=[package]), patch.dict(self.target), self.assertRaises(
                    flight.FlightError):
                flight.main()
        self.assertEqual(self.writes, [("POST", SUBS)] * 2)

    def test_waits_for_previous_flight_and_refreshes_expired_token(self):
        self.target.update(lastPublishedFlightSubmission=None, pendingFlightSubmission={"id": "2"})
        self.old["status"] = "Certification"

        def publish(delay):
            self.target.update(lastPublishedFlightSubmission={"id": "2"}, pendingFlightSubmission=None)
            self.old["status"] = "Published"
            clock.return_value = 3300

        with patch("store_flight.time.monotonic", return_value=0) as clock:
            self.sleep.side_effect = publish
            flight.main()
        self.assertEqual(self.assertion.call_count, 2)
        self.assertEqual(self.writes[-1], ("POST", DRAFT + "/commit"))

    def test_certification_wait_is_bounded(self):
        self.target.update(lastPublishedFlightSubmission=None, pendingFlightSubmission={"id": "2"})
        self.old["status"] = "Certification"
        with patch("store_flight.time.monotonic", return_value=0) as clock, self.assertRaisesRegex(
                flight.FlightError, "Timed out"):
            self.sleep.side_effect = lambda delay: setattr(clock, "return_value", clock.return_value + delay)
            flight.main()
        self.assertTrue(5 * 3600 - 300 <= clock.return_value <= 5 * 3600)
        self.assertFalse(self.writes)

    def test_draft_tampering_never_commits(self):
        for change in ({"id": "7"}, {"flightId": CLIENT}, {"status": "Published"}, {"flightPackages": []},
                       {"flightPackages": [{"fileName": "wrong.msix", "fileStatus": "PendingUpload"}]},
                       {"targetPublishMode": "Manual"}, {"statusDetails": {"errors": ["private-error"]}},
                       {"packageDeliveryOptions": {"isMandatoryUpdate": False, "packageRollout": {"isPackageRollout": True}}}):
            with self.subTest(change=change), patch.dict(self.draft), patch.dict(self.target), self.assertRaises(
                    flight.FlightError):
                self.after_upload = lambda: self.draft.update(change)
                flight.main()
        for change in ({"groupIds": [GROUP, "other"]}, {"pendingFlightSubmission": {"id": "4"}}):
            with self.subTest(change=change), patch.dict(self.draft), patch.dict(self.target), self.assertRaises(
                    flight.FlightError):
                self.after_upload = lambda: self.target.update(change)
                flight.main()
        self.assertNotIn(("POST", DRAFT + "/commit"), self.writes)

    def test_unsafe_blob_urls_rejected(self):
        for url in (BLOB.replace("https:", "http:"), BLOB.replace(".net/", ".net.other/"),
                    BLOB.replace("https://", "https://private@"), BLOB.split("?")[0]):
            with self.subTest(url=url), self.assertRaises(flight.FlightError):
                flight.upload_package(url, self.package)

    def test_upload_error_redacted_and_commit_failure_propagated(self):
        def fail():
            raise HTTPError(BLOB, 403, "private-error", {}, None)

        with patch.dict(self.target), patch.dict(self.draft), self.assertRaisesRegex(flight.FlightError, "403") as error:
            self.after_upload = fail
            flight.main()
        self.assertNotIn("private", str(error.exception) + self.log.getvalue())
        self.assertNotIn(("POST", DRAFT + "/commit"), self.writes)
        self.after_upload = lambda: None
        self.status = "CommitFailed"
        with self.assertRaisesRegex(flight.FlightError, "ingestion"):
            flight.main()
