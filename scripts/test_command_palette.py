import tempfile
import unittest
from unittest.mock import patch
from pathlib import Path
import xml.etree.ElementTree as ET
from command_palette import ROOT, CLSID, PACKAGED_CLSID, add_to_desktop, publish, verify


class CommandPalettePackagingTests(unittest.TestCase):
    def test_publish_excludes_sdk_symbols_but_preserves_payload_checks(self):
        with tempfile.TemporaryDirectory() as folder:
            output = Path(folder)
            (output / "BoostSSH.CommandPalette.runtimeconfig.json").write_text(
                '{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.16"}]}}')
            (output / "Notices").mkdir()
            for name in ("Microsoft.CommandPalette.Extensions.pdb", "Microsoft.CommandPalette.Extensions.dll",
                         "unexpected.pdb", "unexpected.key"):
                (output / name).touch()
            with patch("command_palette.subprocess.run"), patch("command_palette.collect_notices"):
                publish(output)
                publish(output)  # Also works if an SDK version omits the PDB.
            self.assertFalse((output / "Microsoft.CommandPalette.Extensions.pdb").exists())
            for name in ("Microsoft.CommandPalette.Extensions.dll", "unexpected.pdb", "unexpected.key"):
                self.assertTrue((output / name).is_file())

    def test_standalone_and_embedded_registration(self):
        with tempfile.TemporaryDirectory() as folder:
            for embedded in (False, True):
                doc = ET.parse(ROOT / ("store/AppxManifest.xml" if embedded else "store/CommandPaletteManifest.xml"))
                if embedded:
                    add_to_desktop(doc)
                target = Path(folder) / "AppxManifest.xml"
                doc.write(target, encoding="utf-8", xml_declaration=True)
                verify(target)
                app = next(a for a in doc.findall("{*}Applications/{*}Application") if a.get("Id") == "CommandPalette")
                prefix = "CommandPalette/" if embedded else ""
                self.assertEqual(prefix + "BoostSSH.CommandPalette.exe", app.get("Executable"))
                self.assertEqual(prefix + "Public", app.find(".//{*}AppExtension").get("PublicFolder"))
                self.assertEqual(PACKAGED_CLSID if embedded else CLSID, app.find(".//{*}Class").get("Id"))

    def test_duplicate_and_mismatched_registration_rejected(self):
        doc = ET.parse(ROOT / "store/AppxManifest.xml")
        add_to_desktop(doc)
        with self.assertRaises(ValueError):
            add_to_desktop(doc)
        doc.find(".//{*}Class").set("Id", "wrong")
        with tempfile.TemporaryDirectory() as folder:
            file = Path(folder) / "AppxManifest.xml"
            doc.write(file)
            with self.assertRaises(ValueError):
                verify(file)
