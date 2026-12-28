import copy
import unittest

import store_listings as listing


class ListingTests(unittest.TestCase):
    def setUp(self):
        self.translated = listing.translations()
        self.tags = sorted(self.translated)
        # Partner Center can change the order and casing of language columns.
        self.header = ["Field", "ID", "Type (Type)", "default", *self.tags, "en-US"]
        self.rows = [self.header]
        self.fields = {}
        for key in ("Title", *listing.SHARED, *self.translated["fr"], "Trailer1", "Feature1"):
            english = "BoostSSH" if key == "Title" else "original-" + key
            row = [key, str(len(self.rows)), "Text", "", *([""] * len(self.tags)), english]
            self.fields[key] = row
            self.rows.append(row)
        self.rows.extend([[""] * len(self.header) for _ in range(2)])

    def test_import_preserves_english_default_ids_and_existing_artwork(self):
        self.fields["DesktopScreenshot1"][4] = "localized-image"
        self.fields["Trailer1"][4] = "localized-trailer"
        original = copy.deepcopy(self.rows)
        listing.localize(self.rows, self.translated)
        for before, after in zip(original, self.rows):
            self.assertEqual(before[:4], after[:4])
            self.assertEqual(before[-1], after[-1])
        self.assertEqual("localized-image", self.fields["DesktopScreenshot1"][4])
        self.assertEqual(original[-3:], self.rows[-3:])
        self.assertEqual("localized-trailer", self.fields["Trailer1"][4])
        for index, tag in enumerate(self.tags, 4):
            self.assertEqual("BoostSSH", self.fields["Title"][index])
            for key in listing.SHARED:
                self.assertTrue(self.fields[key][index])
            for key in ("Description", "ShortDescription", *(f"DesktopScreenshotCaption{i}" for i in listing.SCREENS)):
                self.assertEqual(self.translated[tag][key], self.fields[key][index])
            for token in ("BoostSSH", "Windows", "user@host", "SFTP"):
                self.assertIn(token, self.fields["Description"][index], tag)
        once = copy.deepcopy(self.rows)
        listing.localize(self.rows, self.translated)
        self.assertEqual(once, self.rows)

    def test_inconsistent_import_inputs_are_rejected(self):
        for row, index, text in ((self.header, 4, "unknown"), (self.header, 5, self.header[4]),
                                 (self.fields["Title"], -1, "Another app"),
                                 (self.fields["DesktopScreenshot2"], -1, "")):
            before = row[index]
            row[index] = text
            with self.subTest(text=text), self.assertRaises(ValueError):
                listing.localize(self.rows, self.translated)
            row[index] = before
        self.rows[-1].pop()
        with self.assertRaises(ValueError):
            listing.localize(self.rows, self.translated)

    def test_full_trust_justification_fits_the_draft(self):
        notes = (listing.LISTING / "certification.md").read_text(encoding="utf-8")
        explanation = notes.split("## Restricted capability justification", 1)[1].split("## ", 1)[0].strip()
        self.assertIn("runFullTrust", explanation)
        self.assertLessEqual(len(explanation.encode("utf-16-le")) // 2, 500)

    def test_unsafe_empty_and_overlong_copy_rejected(self):
        for text in ("", "   ", " leading", "=1+2", "abcde", "🚀🚀🚀"):
            with self.assertRaises(ValueError):
                listing.check_text(text, 4, "test")
