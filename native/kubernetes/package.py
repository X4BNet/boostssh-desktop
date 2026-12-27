"""Publish a complete set of desktop engines for the shared Android version matrix."""
import argparse
import json
from pathlib import Path
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[2]
BUILD = Path(__file__).with_name("build.py")


def package(rid, output):
    output.mkdir(parents=True, exist_ok=True)
    catalog = json.loads((ROOT / "contracts/formats/kubernetes/releases.json").read_text("utf8"))
    suffix = ".exe" if rid.startswith("win-") else ""
    for lane in catalog["engines"]:
        minor = lane["minor"]
        target = output / ("boostssh-kube-engine-" + minor + suffix)
        cmd = [sys.executable, "-B", str(BUILD), "--rid", rid, "--output", str(target), "--minor", minor]
        if rid.endswith("x64") and minor == "1.37":
            cmd.append("--test")
        subprocess.run(cmd, check=True)
        if not target.is_file() or target.stat().st_size == 0:
            raise RuntimeError("Missing engine " + minor)
        notices = output / "boostssh-kube-notices.txt"
        if not notices.is_file() or notices.stat().st_size == 0:
            raise RuntimeError("Engine dependency notices missing for " + minor)
        notices.replace(output / ("boostssh-kube-notices-" + minor + ".txt"))


if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("rid", choices=["win-x64", "win-arm64", "linux-x64"])
    p.add_argument("output", type=Path)
    args = p.parse_args()
    package(args.rid, args.output.resolve())
