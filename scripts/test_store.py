import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET

import store


class StoreTests(unittest.TestCase):
    def setUp(self):
        tmp = self.enterContext(tempfile.TemporaryDirectory())
        self.root = Path(tmp)
        self.manifest = self.root / "AppxManifest.xml"

    def test_only_stable_tag_pushes_are_eligible_for_submission(self):
        for tag in ("v1.2.3", "2.0", "1.5.1+build.7"):
            self.assertEqual((tag, True), store.plan("push", "refs/tags/" + tag, ""))
            self.assertEqual((tag, False), store.plan("release", "refs/tags/" + tag, ""))
        self.assertEqual(("v2.1-rc.3", False), store.plan("push", "refs/tags/v2.1-rc.3", ""))
        self.assertEqual(("1.2.3", False), store.plan("workflow_dispatch", "refs/tags/v5", "1.2.3"))
        for event, ref in (("push", "refs/heads/dev"), ("release", "refs/tags/git-" + "a"*40),
                           ("pull_request", "refs/tags/v1.2.3"), ("workflow_dispatch", "refs/heads/main"),
                           ("push", "refs/tags/v1.2/test")):
            self.assertEqual(("", False), store.plan(event, ref, ""))

    def test_main_versions_advance_above_1_0_0_and_skip_reserved_assembly_fields(self):
        for number, expected in ((1, "1.0.1"), (55, "1.0.55"), (65534, "1.0.65534"),
                                 (65535, "1.1.0"), (65536, "1.1.1"), (65535**2 - 1, "1.65534.65534")):
            with self.subTest(number=number):
                version, submit = store.plan("push", "refs/heads/main", "9.9.9", str(number))
                self.assertFalse(submit)
                self.assertEqual(expected, version)
                self.assertEqual(expected + ".0", store.package_version(version))

    def test_main_requires_a_representable_run_number(self):
        for number in (None, "", "0", "-1", "01", "1.2", "1_2", "55\n", str(65535**2), "9" * 20):
            with self.subTest(number=number), self.assertRaisesRegex(ValueError, "GITHUB_RUN_NUMBER"):
                store.plan("push", "refs/heads/main", "", number)

    def test_workflow_outputs_keep_internal_builds_separate_from_stable_submissions(self):
        for event, ref, version, submit, internal in (
                ("push", "refs/heads/main", "1.0.55", "false", "true"),
                ("push", "refs/tags/v2", "v2", "true", "false"),
                ("release", "refs/tags/v2", "v2", "false", "false"),
                ("workflow_dispatch", "refs/heads/main", "1.2.3", "false", "false"),
                ("pull_request", "refs/heads/main", "", "false", "false")):
            with self.subTest(event=event, ref=ref):
                output = self.root / "outputs"
                output.write_text("", encoding="utf-8")
                env = dict(os.environ, GITHUB_EVENT_NAME=event, GITHUB_REF=ref, STORE_VERSION="1.2.3",
                           GITHUB_RUN_NUMBER="55", GITHUB_RUN_ATTEMPT="2", GITHUB_OUTPUT=str(output))
                subprocess.run([sys.executable, "-B", store.__file__, "plan"], env=env, check=True)
                self.assertCountEqual([f"version={version}", f"submit={submit}", f"internal={internal}"],
                                      output.read_text(encoding="utf-8").splitlines())

    def test_version_reserves_revision_and_rejects_invalid_input(self):
        for tag in ("v0.5.0", "2.65536", "1.2.3.4"):
            self.assertEqual(("", False), store.plan("push", "refs/tags/" + tag, ""))
        self.assertEqual("1.2.3.0", store.package_version("v1.2.3"))
        self.assertEqual("1.0.0.0", store.package_version("1"))
        self.assertEqual("65535.1.2.0", store.package_version("65535.1.2-rc.4+ci"))
        for version in ("0.9.1", "2.65536.0", "1.2.3.4", "1.2.3.4.5", "git-abcd",
                        "1.0\nsubmit=true", "1; echo", "1.2.3/../test"):
            with self.assertRaises(ValueError):
                store.package_version(version)

    def test_extracted_source_does_not_use_an_unrelated_parent_repository(self):
        commit = "ab" * 20
        self.assertEqual(commit, store.source_commit(self.root, commit))
        for revision in (None, "main", "123abc"):
            with self.assertRaises(ValueError):
                store.source_commit(self.root, revision)

    def test_validation_identity_and_full_trust_only(self):
        self.assertFalse(store.manifest(self.manifest, "1.2.3", {}))
        doc = ET.parse(self.manifest)
        identity = doc.find("{*}Identity")
        self.assertEqual("x64", identity.get("ProcessorArchitecture"))
        self.assertEqual(store.TEST_NAME, identity.get("Name"))
        self.assertEqual("1.2.3.0", identity.get("Version"))
        self.assertEqual(["runFullTrust"], [c.get("Name") for c in doc.find("{*}Capabilities")])
        self.assertEqual("Windows.FullTrustApplication", doc.find("{*}Applications/{*}Application").get("EntryPoint"))

    def test_store_languages_cover_shipped_translations_only(self):
        catalogs = {p.stem: json.loads(p.read_text(encoding="utf-8"))
                    for p in (store.ROOT / "localization/active").glob("*.json")}
        # The Store has one code for each of these equivalent catalogs.
        aliases = {"tl": "fil", "no": "nb", "zh-hant-hk": "zh-hk", "zh-hant-mo": "zh-mo",
                   "zh-hant-tw": "zh-tw"}
        for alias, primary in aliases.items():
            self.assertEqual(catalogs.pop(alias), catalogs[primary], alias)
        # West Frisian ships in the app, but has no supported MSIX Store code.
        self.assertTrue(catalogs.pop("fy"))
        # Use the written forms in localization/review.json. In particular Microsoft's
        # neutral pt and sr mean Portugal and Latin, respectively.
        forms = {"az": "az-Latn", "bs": "bs-Latn", "gd": "gd-GB", "mn": "mn-Cyrl",
                 "pa": "pa-IN", "pt": "pt-BR", "sr": "sr-Cyrl", "sr-latn": "sr-Latn",
                 "zh": "zh-Hans", "zh-hant": "zh-Hant", "zh-hk": "zh-HK",
                 "zh-mo": "zh-MO", "zh-tw": "zh-TW"}
        expected = sorted(forms.get(tag, tag) for tag in catalogs)
        listing = json.loads((store.ROOT / "store/listing/en-US.json").read_text(encoding="utf-8"))
        self.assertIn("West Frisian", " ".join(listing["features"]))
        for identity in ({}, dict(zip(store.IDENTITY_KEYS, ("Example.BoostSSH", "CN=Example", "Example")))):
            store.manifest(self.manifest, "1.0", identity)
            self.assertEqual([listing["language"], *expected], store.package_languages(self.manifest))

    def test_identity_is_all_or_nothing_and_xml_is_escaped(self):
        values = dict(zip(store.IDENTITY_KEYS, ("Example.BoostSSH", "CN=Example & Co", "Example & Co")))
        for key in values:
            with self.assertRaises(ValueError):
                store.manifest(self.manifest, "1.0", {**values, key: ""})
        self.assertTrue(store.manifest(self.manifest, "1.0", values))
        doc = ET.parse(self.manifest)
        self.assertEqual("CN=Example & Co", doc.find("{*}Identity").get("Publisher"))
        self.assertEqual("Example & Co", doc.find("{*}Properties/{*}PublisherDisplayName").text)

    def test_payload_requires_exact_worker_and_native_files(self):
        worker, app = self.root / "worker", self.root / "app"
        for folder in worker, app:
            folder.mkdir()
            for name in ("BoostSSH.Worker.exe", "ssh.dll", "mosh-client.exe", "e_sqlite3.dll"):
                (folder / name).write_bytes(name.encode())
        (app / "BoostSSH.exe").write_bytes(b"launcher")
        pin = hashlib.sha256(b"BoostSSH.Worker.exe").hexdigest().upper().encode()
        (app / "BoostSSH.dll").write_bytes(pin)
        store.check_payload(app, worker, None)
        for file in ("BoostSSH.dll", "BoostSSH.Worker.exe", "ssh.dll", "mosh-client.exe"):
            path = app / file
            original = path.read_bytes()
            path.write_bytes(b"changed")
            with self.assertRaises(ValueError):
                store.check_payload(app, worker, None)
            path.write_bytes(original)
        companion = app / "CommandPalette"
        companion.mkdir()
        for name in ("extra.pdb", "extra.pfx", "extra.key", "extra.pem"):
            path = companion / name
            path.touch()
            with self.subTest(name=name), self.assertRaises(ValueError):
                store.check_payload(app, worker, None)
            path.unlink()
