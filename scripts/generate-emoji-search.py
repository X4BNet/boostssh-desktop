#!/usr/bin/env python3
"""Build the offline emoji search data; Python 3, no third-party dependencies.

Run from any directory. Downloads are cached outside the source tree in --cache.
CLDR 48 supplies localized names/keywords; Emoji 17 supplies fully qualified glyphs.
"""
import argparse
import gzip
import io
import json
from pathlib import Path
import tarfile
import urllib.request

ROOT = Path(__file__).resolve().parents[1]
VERSION = "48.0.0"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cache", type=Path, required=True)
    args = parser.parse_args()
    args.cache.mkdir(parents=True, exist_ok=True)

    def download(name, url):
        path = args.cache / name
        if not path.exists():
            path.write_bytes(urllib.request.urlopen(url, timeout=60).read())
        return path.read_bytes()

    def package(name):
        filename = f"{name}-{VERSION}.tgz"
        return tarfile.open(fileobj=io.BytesIO(download(filename,
            f"https://registry.npmjs.org/{name}/-/{filename}")))

    base = package("cldr-annotations-full")
    derived = package("cldr-annotations-derived-full")
    core = package("cldr-core")
    emoji_test = download("emoji-test-17.0.txt",
        "https://unicode.org/Public/17.0.0/emoji/emoji-test.txt").decode("utf-8")
    glyphs = {}
    for line in emoji_test.splitlines():
        if "; fully-qualified" not in line:
            continue
        glyph = "".join(chr(int(cp, 16)) for cp in line.split(";")[0].split())
        glyphs[glyph.replace("\ufe0f", "")] = glyph

    data = {}
    for archive, section in [(base, "annotations"), (derived, "annotationsDerived")]:
        for member in archive.getmembers():
            if not member.name.endswith("/annotations.json"):
                continue
            locale = member.name.split("/")[-2]
            entries = json.load(archive.extractfile(member))[section].get("annotations", {})
            for key, fields in entries.items():
                glyph = glyphs.get(key.replace("\ufe0f", ""))
                if glyph is None:
                    continue
                target = data.setdefault(locale, {}).setdefault(glyph, {})
                target.update(fields)

    # CLDR's explicit parents handle dialects such as en-AU -> en-001 and es-MX -> es-419.
    parents = json.load(core.extractfile("package/supplemental/parentLocales.json"))[
        "supplemental"]["parentLocales"]["parentLocale"]
    output = ROOT / "assets/emoji-search"
    output.mkdir(parents=True, exist_ok=True)
    manifest = {}
    for locale, entries in sorted(data.items()):
        chain = []
        current = locale
        while current and current != "root":
            if current in data:
                chain.insert(0, current)
            current = parents.get(current, current.rpartition("-")[0])
        manifest[locale] = chain
        rows = []
        for glyph, fields in sorted(entries.items()):
            name = fields.get("tts", [""])[0]
            keywords = " | ".join(fields.get("default", []))
            # Inheritance markers in CLDR are resolved by the manifest's parent chain.
            if name == "↑↑↑":
                name = ""
            if keywords == "↑↑↑":
                keywords = ""
            rows.append(f"{glyph}\t{name}\t{keywords}\n")
        # AAPT strips .gz and decompresses assets with that extension at build time.
        (output / f"{locale}.data").write_bytes(
            gzip.compress("".join(rows).encode("utf-8"), mtime=0))
    for legacy in output.glob("*.tsv.gz"):
        legacy.unlink()
    (output / "locales.json").write_text(json.dumps(manifest, ensure_ascii=False,
        sort_keys=True, separators=(",", ":")) + "\n", encoding="utf-8")
    (ROOT / "assets/license_unicode_cldr.txt").write_bytes(
        base.extractfile("package/LICENSE").read())
    print(f"Generated {len(data)} locales, {len(glyphs)} emoji, "
          f"{sum(p.stat().st_size for p in output.iterdir()):,} bytes")


if __name__ == "__main__":
    main()
