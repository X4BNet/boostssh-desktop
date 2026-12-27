import json
from pathlib import Path
import tempfile
import unittest

from store_google import client_resource, verify_resource


class StoreGoogleTests(unittest.TestCase):
    def setUp(self):
        self.client = {
            "project_id": "boostssh",
            "client_id": "697894035503-test_only.apps.googleusercontent.com",
            "client_secret": "synthetic-test-value",
            "auth_uri": "https://unused.example.invalid",
            "other": "discarded",
        }

    def test_resource_only_contains_the_required_desktop_client_fields(self):
        source = json.dumps({"installed": self.client, "extra": "discarded"})
        result = json.loads(client_resource(source))
        self.assertEqual({"installed": {"client_id": self.client["client_id"],
                                        "client_secret": self.client["client_secret"]}}, result)

    def test_invalid_input_is_rejected_without_including_its_contents_in_errors(self):
        invalid = ["", "{", "null", "[]", json.dumps({"web": self.client}), '{"installed":{}}',
                   json.dumps({"type": "service_account", "private_key": "discarded"})]
        for key, value in (("project_id", "other"), ("client_id", "1-x.apps.googleusercontent.com"),
                           ("client_id", self.client["client_id"] + "\n"), ("client_id", 45),
                           ("client_secret", {}), ("client_secret", " \t")):
            invalid.append(json.dumps({"installed": self.client | {key: value}}))
        for source in invalid:
            with self.subTest(source=source), self.assertRaisesRegex(ValueError, "BOOSTSSH_GOOGLE_CLIENT_JSON") as error:
                client_resource(source)
            self.assertNotIn("synthetic-test-value", str(error.exception))
            self.assertNotIn("discarded", str(error.exception))

    def test_resource_must_match_the_expected_build_and_payload(self):
        payload = client_resource(json.dumps({"installed": self.client}))
        name = b"BoostSSH.GoogleDesktop\0"
        resource = len(payload).to_bytes(4, "little") + payload
        with tempfile.TemporaryDirectory() as folder:
            assembly = Path(folder) / "BoostSSH.dll"
            assembly.write_bytes("BoostSSH.GoogleDesktop".encode("utf-16le"))
            verify_resource(assembly, None)
            for data in [name, resource, name + payload, name + resource[:-1], name + b"wrong"]:
                assembly.write_bytes(data)
                with self.assertRaises(ValueError):
                    verify_resource(assembly, payload)
            assembly.write_bytes(b"prefix" + name + b"padding" + resource)
            verify_resource(assembly, payload)
            with self.assertRaises(ValueError):
                verify_resource(assembly, None)
