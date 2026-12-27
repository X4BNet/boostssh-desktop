"""Fill a Partner Center CSV export using the desktop package's reviewed language map."""
import argparse
import csv
import json
from pathlib import Path

from store import ROOT, package_languages


LISTING = ROOT / "store/listing"
SCREENS = range(1, 5)
SHARED = ["AdditionalLicenseTerms", "StoreLogo1080x1080", *(f"DesktopScreenshot{i}" for i in SCREENS)]


def check_text(value, limit, tag):
    if (not isinstance(value, str) or not value.strip() or value.strip() != value
            or len(value.encode("utf-16-le")) > limit * 2 or value.startswith(("=", "+", "-", "@"))):
        raise ValueError(f"Invalid or overlong listing text for {tag}")
    return value


def translations():
    tags = [tag.lower() for tag in package_languages(ROOT / "store/AppxManifest.xml")]
    folder = LISTING / "translations"
    if tags[0] != "en-us" or set(tags[1:]) != {p.stem for p in folder.glob("*.json")}:
        raise ValueError("Expected a localized listing for every translated package language")
    result = {}
    for tag in tags[1:]:
        entry = json.loads((folder / f"{tag}.json").read_text(encoding="utf-8"))
        if len(entry["captions"]) != len(SCREENS):
            raise ValueError(f"Expected four desktop screenshot captions for {tag}")
        result[tag] = {
            "Description": check_text(entry["description"], 10000, tag),
            "ShortDescription": check_text(entry["shortDescription"], 150, tag),
            **{f"DesktopScreenshotCaption{i}": check_text(entry["captions"][i - 1], 200, tag) for i in SCREENS},
        }
    return result


def localize(rows, copy):
    # Preserve Microsoft's field IDs and order, the default column, en-US,
    # and the remaining fields, including trailer references.
    header = rows[0]
    if (header[:2] != ["Field", "ID"] or header[3].lower() != "default"
            or any(len(row) != len(header) for row in rows)):
        raise ValueError("Expected an unmodified Partner Center listing export")
    tags = [cell.lower() for cell in header[4:]]
    if set(tags) != {"en-us", *copy} or len(tags) != len(set(tags)):
        raise ValueError("Export the listing again after saving the matching MSIX")
    source = 4 + tags.index("en-us")
    # Microsoft's CSV may end in multiple fully padded, empty rows.
    content = [row for row in rows[1:] if any(row)]
    fields = {row[0]: row for row in content}
    if len(fields) != len(content) or fields["Title"][source] != "BoostSSH":
        raise ValueError("Expected a BoostSSH listing with unique field names")
    for key in SHARED:
        if not fields[key][source].strip():
            raise ValueError(f"Missing English {key} in the export")
    for tag, values in copy.items():
        column = 4 + tags.index(tag)
        if fields["Title"][column] not in ("", "BoostSSH"):
            raise ValueError(f"Unexpected reserved name for {tag}")
        fields["Title"][column] = "BoostSSH"
        for key, text in values.items():
            fields[key][column] = text
        for key in SHARED:
            if not fields[key][column]:
                fields[key][column] = fields[key][source]


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("export", type=Path)
    cli.add_argument("output", type=Path)
    args = cli.parse_args()
    with args.export.open(encoding="utf-8-sig", newline="") as file:
        rows = list(csv.reader(file))
    copy = translations()
    localize(rows, copy)
    with args.output.open("x", encoding="utf-8-sig", newline="") as file:
        csv.writer(file).writerows(rows)
    print(f"Prepared {len(copy)} translations and retained the English listing.")


if __name__ == "__main__":
    main()
