# SPDX-License-Identifier: GPL-3.0-or-later
"""Exercise the shipped Linux engine against a fresh, loopback-only control plane."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import shutil
import subprocess
import sys
import tarfile
import tempfile

HERE = Path(__file__).resolve().parent
DEFAULT_ENGINE = HERE.parents[2] / "artifacts/linux-x64/boostssh-kube-engine-1.37"
URL = ("https://github.com/kubernetes-sigs/controller-tools/releases/download/"
       "envtest-v1.37.0/envtest-v1.37.0-linux-amd64.tar.gz")
SHA512 = ("1d1c453633b72c161a5d5a886cde7ac850be1a2ac796a9e1d4ffacacc6486829"
          "5bdd2d57aa66cd0c158f5ce510f5dfe3fbc61ac21bd3dcfb875bd70658aa663a")


def unpack(archive, dest):
    # Verify the exact bytes we read. Never honor paths, links or modes from tar.
    with archive.open("rb") as source:
        digest = hashlib.sha512()
        for chunk in iter(lambda: source.read(1024 * 1024), b""):
            digest.update(chunk)
        if digest.hexdigest() != SHA512:
            raise ValueError("envtest v1.37.0 archive checksum mismatch")
        source.seek(0)
        with tarfile.open(fileobj=source, mode="r:gz") as bundle:
            for name in ("kube-apiserver", "etcd", "kubectl"):
                member = bundle.getmember("controller-tools/envtest/" + name)
                if not member.isfile():
                    raise ValueError("Expected a regular file for " + name)
                with bundle.extractfile(member) as src, (dest / name).open("xb") as dst:
                    shutil.copyfileobj(src, dst)


def exercise(engine, assets):
    env = dict(os.environ, GOWORK="off", GOTOOLCHAIN="local", GOFLAGS="")
    subprocess.run(["go", "mod", "download"], cwd=HERE, env=env, check=True)
    env["GOPROXY"] = "off"
    result = subprocess.run(
        ["go", "test", "-json", "-mod=readonly", "-count=1", "-timeout=4m", ".",
         "-args", "-engine", str(engine), "-assets", str(assets)],
        cwd=HERE, env=env, stdout=subprocess.PIPE, text=True)
    # A green 'go test' can still mean a missing or skipped integration suite.
    required = {"TestWorkspace/" + case for case in ("ConfigMap", "OwnershipAndStaleReviews", "Helm", "Watch")}
    for line in result.stdout.splitlines():
        event = json.loads(line)
        if event.get("Action") == "pass":
            required.discard(event.get("Test"))
        if "Output" in event:
            print(event["Output"], end="")
    result.check_returncode()
    if required:
        raise RuntimeError("Missing integration checks: " + ", ".join(sorted(required)))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--engine", type=Path, default=DEFAULT_ENGINE, help="trusted desktop 1.37 engine")
    parser.add_argument("--archive", type=Path, help="use a local copy of the pinned envtest archive")
    options = parser.parse_args()
    if sys.platform != "linux" or platform.machine() != "x86_64" or os.geteuid() == 0:
        parser.error("use a non-root Linux x64 account")
    engine = options.engine.resolve()
    if not engine.is_file() or not os.access(engine, os.X_OK):
        parser.error("build the desktop 1.37 engine or supply --engine")
    with tempfile.TemporaryDirectory(prefix="boostssh-envtest-assets-", dir="/tmp") as work:
        assets = Path(work)
        archive = options.archive
        if archive is None:
            archive = assets / "envtest.tar.gz"
            subprocess.run(["curl", "--disable", "--fail", "--silent", "--show-error",
                            "--location", "--proto", "=https", "--retry", "3",
                            "--connect-timeout", "15", "--max-time", "120",
                            "--output", str(archive), URL], check=True)
        unpack(archive, assets)
        exercise(engine, assets)


if __name__ == "__main__":
    main()
