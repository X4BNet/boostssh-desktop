"""Build the x64 Store package independently of the portable EXE."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
from command_palette import add_to_desktop, publish as publish_companion, verify as verify_companion

from release import VERSION
from store_google import client_resource, verify_resource

ROOT = Path(__file__).resolve().parents[1]
RID = "win-x64"
RUNTIME = "10.0.16"
IDENTITY_KEYS = ("STORE_IDENTITY_NAME", "STORE_PUBLISHER", "STORE_PUBLISHER_DISPLAY_NAME")
TEST_NAME = "BoostSSH.Desktop.Test"
VERSION_RADIX = 65535  # .NET assembly version fields must be below 65535.
NAMESPACE = "http://schemas.microsoft.com/appx/manifest/"
ET.register_namespace("", NAMESPACE + "foundation/windows10")
ET.register_namespace("uap", NAMESPACE + "uap/windows10")
ET.register_namespace("rescap", NAMESPACE + "foundation/windows10/restrictedcapabilities")


def package_version(version):
    if not VERSION.fullmatch(version):
        raise ValueError("Expected a version such as v1.2.3")
    parts = re.split(r"[+-]", version.removeprefix("v"))[0].split(".")
    numbers = [int(part) for part in parts]
    if len(numbers) > 4 or any(n > 65535 for n in numbers) or (len(numbers) == 4 and numbers[3]):
        raise ValueError("Expected Major.Minor.Build with fields <= 65535 and reserved revision zero")
    numbers += [0] * (4 - len(numbers))
    if not numbers[0]:
        raise ValueError("Microsoft Store requires a nonzero major version")
    return ".".join(map(str, numbers))


def internal_push(event, ref):
    return event == "push" and ref == "refs/heads/main"


def plan(event, ref, manual, run_number=None):
    if internal_push(event, ref):
        # The run number survives retries. Keep revision zero for the Store.
        if not re.fullmatch(r"[1-9][0-9]{0,9}", str(run_number)) or int(run_number) >= VERSION_RADIX**2:
            raise ValueError(f"GITHUB_RUN_NUMBER must be between 1 and {VERSION_RADIX**2 - 1}")
        minor, build = divmod(int(run_number), VERSION_RADIX)
        return f"1.{minor}.{build}", False
    if event == "workflow_dispatch" and manual:
        package_version(manual)
        return manual, False
    if event in ("push", "release") and ref.startswith("refs/tags/"):
        tag = ref.removeprefix("refs/tags/")
        match = VERSION.fullmatch(tag)
        if match:
            try:
                package_version(tag)
            except ValueError:
                # Keep portable releases independent of the Store's narrower version rules.
                print("::warning::This tag cannot be expressed as an MSIX version. Skipping Store build.")
            else:
                return tag, event == "push" and not match["pre"]
    return "", False


def source_commit(root, archive_commit):
    if (root / ".git").exists():
        commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
        if archive_commit and archive_commit != commit:
            raise ValueError("Source revision differs from Git HEAD")
    else:
        commit = archive_commit
    if not commit or not re.fullmatch("[0-9a-f]{40}", commit):
        raise ValueError("For an extracted source ZIP pass --source-commit with its full Git revision")
    return commit


def manifest(output, version, settings):
    doc = ET.parse(ROOT / "store/AppxManifest.xml")
    identity = doc.find("{*}Identity")
    identity.set("Version", package_version(version))
    name, publisher, display = [settings.get(k, "").strip() for k in IDENTITY_KEYS]
    production = bool(name or publisher or display)
    if production:
        if (not re.fullmatch(r"[A-Za-z0-9.-]{3,50}", name) or name == TEST_NAME
                or not publisher.startswith("CN=") or not display):
            raise ValueError("Set all three Store identity variables from Partner Center")
        identity.set("Name", name)
        identity.set("Publisher", publisher)
        doc.find("{*}Properties/{*}PublisherDisplayName").text = display
    add_to_desktop(doc)
    doc.write(output, encoding="utf-8", xml_declaration=True)
    verify_companion(output)
    return production


def sdk_tool():
    base = Path(os.environ['ProgramFiles(x86)']) / "Windows Kits/10/bin"
    tools = list(base.glob("10.0.*/x64/makeappx.exe"))
    if not tools:
        raise FileNotFoundError("Install the Windows SDK with MakeAppx.exe")
    return max(tools, key=lambda p: tuple(map(int, p.parents[1].name.split("."))))


def package_languages(path):
    return [resource.attrib["Language"] for resource in ET.parse(path).findall("{*}Resources/{*}Resource")]


def digest(file):
    with file.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def check_payload(folder, worker, client):
    for filename in ("BoostSSH.Worker.exe", "ssh.dll", "mosh-client.exe", "e_sqlite3.dll"):
        if digest(worker / filename) != digest(folder / filename):
            raise ValueError("Mismatched native component " + filename)
    sha = digest(worker / "BoostSSH.Worker.exe").upper().encode()
    assembly = folder / "BoostSSH.dll"
    if sha not in assembly.read_bytes():
        raise ValueError("Missing pinned worker digest")
    verify_resource(assembly, client)
    if not (folder / "BoostSSH.exe").is_file():
        raise ValueError("Missing launcher")
    if any(p.suffix.lower() in (".pdb", ".pfx", ".key", ".pem") for p in folder.rglob("*")):
        raise ValueError("Unexpected symbols or key material in Store payload")


def notices(folder, commit):
    if not re.fullmatch("[0-9a-f]{40}", commit):
        raise ValueError("Expected exact source commit")
    for name in ("LICENSE", "THIRD_PARTY_NOTICES.md", "docs/Source.md", "native/README.md",
                 "native/patches/libssh-client-agent.patch", "native/out/win-x64/NOTICES.txt",
                 "assets/licenses/Terminal-fonts.txt", "src/BoostSSH/Fonts/OFL.txt", "assets/license_unicode_cldr.txt",
                 "assets/licenses/CommandDotNet-MIT.txt", "assets/licenses/CommandPalette-MIT.txt"):
        dst = folder / name
        dst.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(ROOT / name, dst)
    # Resolve the actual package directories used by this native worker build.
    assets = json.loads((ROOT / "native/worker/obj/project.assets.json").read_text(encoding="utf-8-sig"))
    for package in ("microsoft.netcore.app.runtime.win-x64", "microsoft.netcore.app.runtime.nativeaot.win-x64"):
        target = folder / "dotnet" / package
        target.mkdir(parents=True)
        for name in ("LICENSE.TXT", "THIRD-PARTY-NOTICES.TXT"):
            source = next((p for root in assets["packageFolders"] if
                           (p := Path(root) / package / RUNTIME / name).is_file()), None)
            if not source:
                raise ValueError("Missing runtime notices for " + package)
            shutil.copyfile(source, target / name)
    (folder / "Source.txt").write_text(
        f"BoostSSH Desktop, GPL-3.0-or-later\nhttps://github.com/X4BNet/boostssh-desktop/archive/{commit}.zip\n"
        f"https://github.com/X4BNet/boostssh-desktop/blob/{commit}/docs/Source.md\n", encoding="ascii")


def run(*args, quiet=False):
    result = subprocess.run(args, cwd=ROOT, stdout=subprocess.PIPE if quiet else None, stderr=subprocess.STDOUT)
    if result.returncode:
        if quiet:
            print(result.stdout.decode(errors="replace")[-2000:])
        result.check_returncode()


def publish(project, output, *args):
    run("dotnet", "publish", project, "-c", "Release", "-r", RID, "--self-contained", "true",
        "-p:RuntimeFrameworkVersion=" + RUNTIME, "-p:LibsshRid=" + RID, "-o", output, *args)


def build(version, require_production, archive_commit=None):
    normalized = package_version(version)
    config = os.environ.pop("BOOSTSSH_GOOGLE_CLIENT_JSON", "")
    client = client_resource(config) if config else None
    commit = source_commit(ROOT, archive_commit)
    tool = sdk_tool()
    output = ROOT / "artifacts/store"
    output.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="store-", dir=output.parent) as temp:
        work = Path(temp)
        worker, app, staged = work / "worker", work / "app", work / "payload"
        manifest_file = work / "AppxManifest.xml"
        production = manifest(manifest_file, version, os.environ)
        if require_production and not production:
            raise ValueError("Partner Center identity is required for submission")
        if production and not client:
            raise ValueError("A Store submission requires the approved BoostSSH desktop client")
        if not production and os.getenv("GITHUB_ACTIONS") == "true":
            # Never include the live client in a publicly downloadable test package.
            client = None
        publish("native/worker/BoostSSH.Worker.csproj", worker)
        engines = work / "kubernetes"
        run(sys.executable, "-B", ROOT / "native/kubernetes/package.py", RID, engines)
        resource = work / "desktop-client.json"
        try:
            if client:
                resource.write_bytes(client)
            publish("src/BoostSSH/BoostSSH.csproj", app, "-p:WorkerImage=" + str(worker / "BoostSSH.Worker.exe"),
                    "-p:KubeEngineDirectory=" + str(engines),
                    "-p:BoostSshDesktopClientResource=" + (str(resource) if client else ""),
                    "-p:PublishSingleFile=false", "-p:IncludeNativeLibrariesForSelfExtract=false",
                    "-p:IncludeAllContentForSelfExtract=false", "-p:PublishTrimmed=false", "-p:DebugType=embedded",
                    "-p:Version=" + normalized)
        finally:
            resource.unlink(missing_ok=True)
        shutil.copytree(app, staged, ignore=shutil.ignore_patterns("*.pdb"))
        publish_companion(staged / "CommandPalette")
        check_payload(staged, worker, client)
        assembly = (staged / "BoostSSH.dll").read_bytes()
        for minor in range(35, 39):
            name = f"boostssh-kube-engine-1.{minor}.exe"
            expected = digest(engines / name)
            if digest(staged / name) != expected or expected.upper().encode() not in assembly:
                raise ValueError("Missing or unpinned Kubernetes engine " + name)
        shutil.copyfile(manifest_file, staged / manifest_file.name)
        logos = staged / "Assets"
        logos.mkdir()
        for size in (44, 50, 150, 300):
            name = f"Logo{size}.png"
            shutil.copyfile(ROOT / "store/Assets" / name, logos / name)
        notices(staged / "Notices", commit)
        pkg = work / ("BoostSSH-" + normalized + ("-x64.msix" if production else "-x64-TEST.msix"))
        run(tool, "pack", "/d", staged, "/p", pkg, quiet=True)
        unpacked = work / "unpacked"
        run(tool, "unpack", "/p", pkg, "/d", unpacked, quiet=True)
        for path in staged.rglob("*"):
            if path.is_file() and path.name != "AppxManifest.xml":
                relative = path.relative_to(staged)
                if digest(path) != digest(unpacked / relative):
                    raise ValueError("MSIX round trip changed " + str(relative))
        if ET.parse(unpacked / manifest_file.name).find("{*}Identity").attrib != ET.parse(manifest_file).find("{*}Identity").attrib:
            raise ValueError("Unexpected packed identity")
        languages = package_languages(unpacked / manifest_file.name)
        if not languages or languages != package_languages(ROOT / "store/AppxManifest.xml"):
            raise ValueError("MSIX changed the declared languages or their default")
        listing = ROOT / "artifacts/store-listing"
        listing.mkdir(exist_ok=True)
        (listing / "supported-languages.txt").write_text("\n".join(languages) + "\n", encoding="ascii")
        print(f"Verified {len(languages)} Store language tags, default {languages[0]}")
        # Output only the validated package and its digest. Never archive the work folder.
        shutil.copyfile(pkg, output / pkg.name)
        checksum = digest(pkg)
        (output / (pkg.name + ".sha256")).write_text(checksum + "  " + pkg.name + "\n", encoding="ascii")
        print(f"Verified {pkg.name} from {commit} ({pkg.stat().st_size} bytes, SHA256 {checksum})")
        print("Drive enabled:", bool(client))
        return production, checksum, pkg.name


def outputs(**fields):
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as file:
        for key, value in fields.items():
            print(f"{key}={value}", file=file)


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    tasks = cli.add_subparsers(required=True, dest="task")
    tasks.add_parser("plan")
    pack = tasks.add_parser("build")
    pack.add_argument("version")
    pack.add_argument("--require-production", action="store_true")
    pack.add_argument("--source-commit", help="Full Git revision when building a downloaded source ZIP")
    args = cli.parse_args()
    if args.task == "plan":
        event, ref = os.environ["GITHUB_EVENT_NAME"], os.environ["GITHUB_REF"]
        version, submit = plan(event, ref, os.getenv("STORE_VERSION"), os.getenv("GITHUB_RUN_NUMBER"))
        outputs(version=version, submit=str(submit).lower(), internal=str(internal_push(event, ref)).lower())
    else:
        production, sha, file = build(args.version, args.require_production, args.source_commit)
        if os.getenv("GITHUB_OUTPUT"):
            outputs(production=str(production).lower(), sha256=sha, filename=file)
