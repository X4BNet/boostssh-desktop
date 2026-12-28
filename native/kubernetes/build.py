# SPDX-License-Identifier: GPL-3.0-or-later
"""Build one desktop engine using the Android release's verified source revision."""
import argparse
import io
import json
import os
from pathlib import Path
import re
import shutil
import stat
import subprocess
import tempfile
import zipfile

ROOT = Path(__file__).resolve().parent
REPO = "https://github.com/X4BNet/android-boostssh-kubernetes.git"
REVISION = "68eff8a3df7a2cea54870711f8eee4133fde110a"
LICENSE_REVISION = "196e3f3e8eef78fa4b6a5352b6e7a91906dc8edf"
TARGETS = {
    "win-x64": ("windows", "amd64"), "win-arm64": ("windows", "arm64"),
    "linux-x64": ("linux", "amd64"), "linux-arm64": ("linux", "arm64")
}


def extract(work, local, minor):
    # Archive the locked Git objects even when a local checkout has edits.
    if local is None:
        local = work / "source"
        subprocess.run(["git", "init", "--quiet", local], check=True)
        subprocess.run(["git", "-C", local, "fetch", "--depth=1", "--no-tags",
                        REPO, REVISION], check=True)
    git = ["git", "-C", local.resolve()]
    archive = subprocess.check_output([*git, "archive", "--format=zip", REVISION,
                                       "engine", "compat", "versions.json", f"versions/{minor}"])
    with zipfile.ZipFile(io.BytesIO(archive)) as package:
        if any(not (work / name).resolve().is_relative_to(work) for name in package.namelist()):
            raise ValueError("Invalid path in engine sources")
        package.extractall(work)
    matrix = json.loads((work / "versions.json").read_text("utf-8"))
    version = next(v for v in matrix["engines"] if v["minor"] == minor)
    contracts = ROOT.parents[1] / "contracts/formats/kubernetes/releases.json"
    required = json.loads(contracts.read_text("utf-8"))
    if (matrix["protocol"] != 1 or required["protocol"] != 1 or
            not any(all(version[k] == v for k, v in lane.items()) for lane in required["engines"])):
        raise ValueError("The pinned engine version does not match desktop contracts")
    engine = work / "engine"
    for name in ("go.mod", "go.sum"):
        shutil.copyfile(work / "versions" / minor / name, engine / name)
    # Reuse the checked PartialObjectMetadata already fetched by relations.
    # Tree expansion must never fetch whole objects just to read owner IDs.
    relations = engine / "relations.go"
    source = relations.read_text("utf-8")
    fields = '{"items": items, "warnings": warnings}'
    if source.count(fields) != 1:
        raise ValueError("Review the pinned relations response before rebuilding.")
    relations.write_text(source.replace(fields, '{"owners": owner.OwnerReferences, "items": items, "warnings": warnings}'),
                         encoding="utf-8")
    shutil.copytree(ROOT / "host", engine / "cmd" / "boostssh-kube-engine")
    return engine, version


def notices(go, engine, package, output):
    """Inventory modules linked into this target without relying on cache contents."""
    header = [
        "BoostSSH Desktop Kubernetes engine",
        f"Source: {REPO.removesuffix('.git')}/tree/{REVISION}",
        "Original BoostSSH source and desktop host: GPL-3.0-or-later",
        f"License grant: {REPO.removesuffix('.git')}/blob/{LICENSE_REVISION}/README.md#license",
        "GNU General Public License: https://www.gnu.org/licenses/gpl-3.0.html",
        "Third-party components retain their own licenses.",
        (ROOT.parents[1] / "LICENSE").read_text("utf-8"),
    ]
    # Go list walks actual imports, including target-specific ones and module
    # replacements. This avoids an inventory that depends on which unrelated
    # tools, test fixtures and cache entries happen to be installed.
    template = ("{{if and .Module (not .Module.Main)}}{{.Module.Path}}\t"
                "{{.Module.Version}}\t{{.Module.Dir}}{{end}}")
    deps = go("list", "-mod=readonly", "-deps", "-f", template, package, capture=True)
    goroot = Path(go("env", "GOROOT", capture=True).decode().strip())
    header.extend(["Go " + go("env", "GOVERSION", capture=True).decode().strip(),
                   (goroot / "LICENSE").read_text("utf-8")])
    for notice in sorted(engine.glob("*.LICENSE.txt")):
        header.extend([notice.name, notice.read_text("utf-8")])
    expression = re.compile(r"^(licen[cs]e|copying|notice|patents)([._-].*)?$", re.I)
    rows = sorted(set(filter(None, deps.decode().splitlines())))
    if not rows:
        raise RuntimeError("No Go module dependencies resolved")
    for row in rows:
        name, version, directory = row.split("\t")
        if not directory or not version:
            raise RuntimeError(f"Missing source for {name}")
        files = sorted(path for path in Path(directory).iterdir()
                       if path.is_file() and expression.match(path.name))
        if not any(path.name.lower().startswith(("licen", "copying")) for path in files):
            raise RuntimeError(f"Missing license for {name} {version}")
        header.extend([f"\n{name} {version}", "=" * 72])
        for path in files:
            header.extend([path.name, path.read_text("utf-8")])
    output.write_text("\n".join(header).rstrip() + "\n", encoding="utf-8", newline="\n")
    print(f"Collected notices for {len(rows)} linked Go modules")


def build(options, work):
    engine, lane = extract(work, options.source, options.minor)
    osname, arch = TARGETS[options.rid]
    env = dict(os.environ, GOOS=osname, GOARCH=arch, CGO_ENABLED="0",
               GOWORK="off", GOTOOLCHAIN="local")

    def go(*args, capture=False):
        result = subprocess.run([options.go, *args], cwd=engine, env=env,
                                stdout=subprocess.PIPE if capture else None, check=True)
        return result.stdout

    # Mirror the pinned repository's two narrowly scoped compatibility
    # adapters. Never change the source checkout or shared Go module cache.
    if lane.get("legacyStreaming"):
        path = engine / "streams.go"
        src = path.read_text("utf-8").replace("k8s.io/streaming/pkg/httpstream",
                                               "k8s.io/apimachinery/pkg/util/httpstream")
        path.write_text(src.replace("spdy.NewUpgraderForStreaming(upgrade)", "upgrade"),
                        encoding="utf-8")
    if lane.get("helmCompatibility"):
        module = json.loads(go("mod", "download", "-json", "helm.sh/helm/v4", capture=True))
        if module["Version"] != "v" + lane["helmVersion"]:
            raise ValueError("Unexpected Helm module")
        patch = work / "helm"
        shutil.copytree(module["Dir"], patch, copy_function=shutil.copyfile)
        action = patch / "pkg/action"
        action.chmod(action.stat().st_mode | stat.S_IWUSR)
        shutil.copyfile(work / "compat/helm-4.3.3-client-go-0.38.go",
                        action / "boostssh_delete_result.go")
        go("mod", "edit", "-replace=helm.sh/helm/v4=../helm")

    package = "./cmd/boostssh-kube-engine"
    common = ("-p", str(options.jobs), "-mod=readonly", "-trimpath", "-buildvcs=false")
    if options.test:
        # Only run tests for a native target. Cross-builds use --rid alone.
        go("test", *common, "-count=1", package)
    output = options.output.resolve()
    output.parent.mkdir(exist_ok=True, parents=True)
    notices(go, engine, package, output.parent / "boostssh-kube-notices.txt")
    go("build", *common, "-ldflags=-s -w -buildid=", "-o", output, package)
    print(f"{output.name} ({osname}/{arch}) {output.stat().st_size:,} bytes, "
          f"client-go {lane['clientVersion']}, Helm {lane['helmVersion']}, engine {REVISION}")


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--rid", required=True, choices=TARGETS)
    p.add_argument("--output", type=Path, required=True)
    p.add_argument("--go", default="go", help="Path to Go 1.26+")
    p.add_argument("--source", type=Path, help="Existing engine checkout containing the pinned commit")
    p.add_argument("--minor", choices=("1.35", "1.36", "1.37", "1.38"), default="1.37")
    p.add_argument("--test", action="store_true")
    p.add_argument("--jobs", type=int, default=4)
    options = p.parse_args()
    with tempfile.TemporaryDirectory(prefix="boostssh-go-") as directory:
        build(options, Path(directory).resolve())


if __name__ == "__main__":
    main()
