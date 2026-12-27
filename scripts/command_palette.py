"""Build a standalone search companion or stage it inside the desktop MSIX."""
import argparse
import copy
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
FOUNDATION = "http://schemas.microsoft.com/appx/manifest/foundation/windows10"
NS = {
    "": FOUNDATION,
    "uap": "http://schemas.microsoft.com/appx/manifest/uap/windows10",
    "uap3": "http://schemas.microsoft.com/appx/manifest/uap/windows10/3",
    "com": "http://schemas.microsoft.com/appx/manifest/com/windows10",
    "rescap": "http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities",
}
for prefix, uri in NS.items():
    ET.register_namespace(prefix, uri)
CLSID = "683B7A19-142C-42AF-81B2-BA3726D1431E"
PACKAGED_CLSID = "911EA305-5741-4C9B-BC74-608992C84866"


def companion_application(prefix=""):
    app = copy.deepcopy(ET.parse(ROOT / "store/CommandPaletteManifest.xml").find("{*}Applications/{*}Application"))
    if prefix:
        for node in app.iter():
            for key in ("Executable", "PublicFolder"):
                if key in node.attrib:
                    node.set(key, prefix + "/" + node.get(key))
            for key in ("Id", "ClassId"):
                if node.get(key) == CLSID:
                    node.set(key, PACKAGED_CLSID)
            if "Arguments" in node.attrib:
                node.set("Arguments", "-RegisterProcessAsComServer --packaged")
    return app


def add_to_desktop(document):
    root = document.getroot()
    root.set("IgnorableNamespaces", "uap uap3 com rescap")
    apps = root.find("{*}Applications")
    if any(app.get("Id") == "CommandPalette" for app in apps):
        raise ValueError("Companion already registered")
    apps.append(companion_application("CommandPalette"))


def publish(output, rid="win-x64"):
    subprocess.run(["dotnet", "publish", str(ROOT / "src/BoostSSH.CommandPalette/BoostSSH.CommandPalette.csproj"),
                    "-c", "Release", "-r", rid, "--self-contained", "true",
                    "-p:PublishSingleFile=false", "-p:PublishTrimmed=false", "-p:DebugType=embedded",
                    "-o", str(output)], check=True)
    # The SDK ships a loose symbol file even when our own symbols are embedded.
    # Keep the Store's recursive check for all other unexpected files intact.
    (output / "Microsoft.CommandPalette.Extensions.pdb").unlink(missing_ok=True)
    import json
    runtime = json.loads((output / "BoostSSH.CommandPalette.runtimeconfig.json").read_text(encoding="utf-8"))
    included = runtime["runtimeOptions"].get("includedFrameworks", [])
    if not any(f["name"] == "Microsoft.NETCore.App" and f["version"] == "10.0.16" for f in included):
        raise ValueError("Unexpected companion runtime version")
    public = output / "Public"
    public.mkdir(exist_ok=True)
    (public / "README.txt").write_text("Enable connection search in BoostSSH Settings. Credentials remain in BoostSSH. "
                                     "Source: https://github.com/X4BNet/boostssh-desktop", encoding="utf-8")
    shutil.copyfile(ROOT / "LICENSE", public / "LICENSE.txt")
    shutil.copyfile(ROOT / "THIRD_PARTY_NOTICES.md", public / "THIRD_PARTY_NOTICES.md")
    collect_notices(output / "Notices", rid)
    shutil.copyfile(ROOT / "assets/licenses/CommandPalette-MIT.txt", output / "Notices/CommandPalette-MIT.txt")


def collect_notices(output, rid):
    import json
    assets = json.loads((ROOT / "src/BoostSSH.CommandPalette/obj/project.assets.json").read_text(encoding="utf-8"))
    output.mkdir(exist_ok=True)
    inventory = []
    for name, library in assets["libraries"].items():
        if library.get("type") != "package":
            continue
        folder = next((Path(base) / library["path"] for base in assets["packageFolders"]
                       if (Path(base) / library["path"]).is_dir()), None)
        if folder is None:
            raise FileNotFoundError("Resolved package not found: " + name)
        inventory.append(name)
        candidates = [p for p in folder.iterdir() if p.is_file() and
                      ("license" in p.name.lower() or "notice" in p.name.lower() or p.suffix == ".nuspec")]
        for file in candidates:
            destination = output / name.replace("/", "-")
            destination.mkdir(exist_ok=True)
            shutil.copyfile(file, destination / file.name)
    # Runtime packs are download dependencies rather than NuGet libraries.
    runtime = "microsoft.netcore.app.runtime." + rid
    folder = next((Path(base) / runtime / "10.0.16" for base in assets["packageFolders"]
                   if (Path(base) / runtime / "10.0.16").is_dir()), None)
    if folder is None:
        raise FileNotFoundError("Missing resolved .NET runtime notices")
    destination = output / (runtime + "-10.0.16")
    destination.mkdir(exist_ok=True)
    for name in ("LICENSE.TXT", "THIRD-PARTY-NOTICES.TXT"):
        shutil.copyfile(folder / name, destination / name)
    (output / "packages.txt").write_text("\n".join(sorted(inventory)) + "\n", encoding="utf-8")


def verify(manifest):
    doc = ET.parse(manifest)
    app = next(a for a in doc.findall("{*}Applications/{*}Application") if a.get("Id") == "CommandPalette")
    com = app.find(".//{*}ExeServer")
    extension = app.find(".//{*}AppExtension")
    classes = [n.get("Id") for n in app.findall(".//{*}Class")]
    creates = [n.get("ClassId") for n in app.iter() if n.tag.rsplit("}", 1)[-1] == "CreateInstance"]
    embedded = app.get("Executable", "").startswith("CommandPalette/")
    expected = PACKAGED_CLSID if embedded else CLSID
    arguments = "-RegisterProcessAsComServer --packaged" if embedded else "-RegisterProcessAsComServer"
    if (classes != [expected] or creates != [expected] or extension is None or com is None or extension.get("Name") != "com.microsoft.commandpalette"
            or com.get("Arguments") != arguments):
        raise ValueError("Invalid Command Palette registration")


def package(version, rid):
    from store import sdk_tool, package_version
    output = ROOT / "artifacts" / "command-palette" / rid
    output.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="layout-", dir=output) as temporary:
        layout = Path(temporary)
        if not layout.resolve().is_relative_to(output.resolve()):
            raise ValueError("Staging directory escaped package output")
        publish(layout, rid)
        assets = layout / "Assets"
        assets.mkdir(exist_ok=True)
        for size in (44, 50, 150):
            shutil.copyfile(ROOT / "store/Assets" / f"Logo{size}.png", assets / f"Logo{size}.png")
        doc = ET.parse(ROOT / "store/CommandPaletteManifest.xml")
        identity = doc.find("{*}Identity")
        identity.set("Version", package_version(version))
        identity.set("ProcessorArchitecture", rid.removeprefix("win-"))
        manifest = layout / "AppxManifest.xml"
        doc.write(manifest, encoding="utf-8", xml_declaration=True)
        verify(manifest)
        target = output / f"BoostSSH-CommandPalette-{version}-{rid}-TEST.msix"
        subprocess.run([str(sdk_tool()), "pack", "/d", str(layout), "/p", str(target), "/o"], check=True)
    return target


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--version", default="1.0.0")
    parser.add_argument("--rid", choices=("win-x64", "win-arm64"), default="win-x64")
    parser.add_argument("--stage", type=Path, help="Publish into a parent desktop MSIX staging directory.")
    args = parser.parse_args()
    if args.stage:
        publish(args.stage / "CommandPalette", args.rid)
    else:
        print(package(args.version, args.rid))


if __name__ == "__main__":
    main()
