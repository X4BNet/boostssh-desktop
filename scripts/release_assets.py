"""Collect the tested desktop downloads and their redistribution notices."""

import argparse
import hashlib
from pathlib import Path
import shutil
import zipfile


ROOT = Path(__file__).resolve().parents[1]
WINDOWS = {"win-x64": "BoostSSH-win-x64", "win-arm64": "BoostSSH-win-arm64-UNTESTED"}
LINUX = "BoostSSH-linux-x64"
NOTICES = "BoostSSH-notices.zip"
CHECKSUMS = "SHA256SUMS"
ASSETS = (*(name + ".exe" for name in WINDOWS.values()), LINUX + ".tar.gz", NOTICES, CHECKSUMS)


def required(root: Path, name: str) -> Path:
    path = root / name
    if path.resolve() != root.resolve() / name or not path.is_file() or not path.stat().st_size:
        raise ValueError(f"Expected a nonempty regular file at {path}")
    return path


def prepare(artifacts: Path, output: Path) -> None:
    """Validate the exact input set before writing any release files."""
    packages = {}
    notices = {}
    for rid, artifact in WINDOWS.items():
        def source(name: str) -> Path:
            return required(artifacts, f"{artifact}/{name}")

        packages[artifact + ".exe"] = source(f"artifacts/{rid}/BoostSSH.exe")
        for name in ("LICENSE", "THIRD_PARTY_NOTICES.md", "assets/license_unicode_cldr.txt",
                     "assets/licenses/Terminal-fonts.txt", "src/BoostSSH/Fonts/OFL.txt"):
            data = source(name).read_bytes()
            if notices.setdefault(name, data) != data:
                raise ValueError(f"Windows builds disagree on {name}")

        native = f"native/out/{rid}/NOTICES.txt"
        notices[native] = source(native).read_bytes()
        for pack in ("microsoft.netcore.app.runtime", "microsoft.netcore.app.runtime.nativeaot"):
            for document in ("LICENSE.TXT", "THIRD-PARTY-NOTICES.TXT"):
                name = f"artifacts/notices/{rid}/{pack}.{rid}/{document}"
                notices[name] = source(name).read_bytes()

    packages[LINUX + ".tar.gz"] = required(artifacts, f"{LINUX}/{LINUX}.tar.gz")
    for name in ("native/README.md", "native/patches/libssh-client-agent.patch"):
        notices[name] = required(ROOT, name).read_bytes()

    output.mkdir(parents=True, exist_ok=True)
    if any(output.iterdir()):
        raise ValueError(f"Release output directory must be empty: {output}")
    for name, path in packages.items():
        shutil.copyfile(path, output / name)

    with zipfile.ZipFile(output / NOTICES, "x") as archive:
        for name, data in sorted(notices.items()):
            # Use ZipInfo's fixed epoch and stored bytes, independent of the runner.
            entry = zipfile.ZipInfo(name)
            entry.create_system = 3
            entry.external_attr = 0o100644 << 16
            archive.writestr(entry, data)

    with (output / CHECKSUMS).open("x", encoding="ascii", newline="\n") as manifest:
        for name in ASSETS[:-1]:
            with (output / name).open("rb") as package:
                digest = hashlib.file_digest(package, "sha256").hexdigest()
            manifest.write(f"{digest}  {name}\n")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("artifacts", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    prepare(args.artifacts, args.output)
