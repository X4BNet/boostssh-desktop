"""Fail CI on Android product or test changes awaiting Windows parity review.

    python scripts/parity.py --android ../android-boostssh --target origin/main
    python scripts/parity.py --android ../android-boostssh --record <reviewed-android-commit>

The check reads committed trees directly from Git. Fetch main first in CI. The pinned
manifest works in a shallow checkout, but fetching the pinned revision also allows
per-file diagnostics. Only --record writes the manifest. Review and test affected
Windows features before updating it, and commit that change with the parity work.
"""
import argparse
import hashlib
import json
import re
import subprocess
import sys
from collections import defaultdict
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1] / 'android-boostssh'
MANIFEST = Path(__file__).with_name("parity-baseline.json")
OBJECT_ID = re.compile(r"(?:[a-f0-9]{40}|[a-f0-9]{64})")

# Treat new modules as product changes by default, even if the module is unfamiliar.
# Repository documentation, release certificates and CI files have no runtime surface.
# BoostSSH Lite has a separate application ID and stages its own copies of shared
# code. Keep the original shared sources, build settings and publishing scripts in scope.
EXCLUDED_ROOTS = {".gitignore", ".gitattributes", ".github", "docs", "README.md", "certificates", "windows", "lite"}

# The domain determines which Windows behavior and tests need review. Android tests
# often live in the app module while the implementation is in a library module.
DOMAINS = [
    ("Kubernetes", r"kubernetes|kubeconfig|kubectl|helm|/k8s/"),
    ("Transcripts", r"/audit/|transcript"),
    ("Drive and backup", r"/(?:drive|backup|vault|sync)/|cloudsync|vault|drive|backup"),
    ("Remote files", r"/files/|sftp|remotefile|fileworkspace|filebrowser"),
    ("Terminal", r"emulatorview/|terminal|keyboard|scrollback"),
    ("SSH and forwarding", r"/transport/|agentforward|portforward|forwarding|libssh|sshagent|native/|mosh|telnet"),
    ("Sessions", r"/sessions/|session|connectionservice"),
    ("Profiles and identities", r"/(?:connections|addressbook|management|models|persistence|db)/|identity|snippet|connection"),
    ("Security and settings", r"/(?:security|settings|preferences)/|pinlock|screenlock"),
    ("Android UI and resources", r"^app/|/ui/|/res/"),
    ("Build and fixtures", r"^scripts/|^gradle|\.gradle(?:\.kts)?$|^version\.json$|^test-fixtures/"),
]


def domain(path):
    if path.split("/", 1)[0] in EXCLUDED_ROOTS:
        return None
    lower = path.lower()
    is_test = (re.search(r"/src/[^/]*test[^/]*/|_test\.go$|/tests?/|/fixtures/", lower)
               or lower.startswith(("test-fixtures/", "scripts/test-")))
    area = next((name for name, pattern in DOMAINS if re.search(pattern, lower)), "Other Android modules")
    return area + (" / tests" if is_test else " / source")


def git(*args):
    result = subprocess.run(["git", *args], cwd=ROOT, capture_output=True, check=False)
    if result.returncode:
        raise ValueError(result.stderr.decode("utf-8", "replace").strip() or "Git could not read the Android tree.")
    return result.stdout


def resolve(ref):
    revision = git("rev-parse", "--verify", "--end-of-options", ref + "^{commit}").decode("ascii").strip()
    if not OBJECT_ID.fullmatch(revision):
        raise ValueError("Expected a full Git commit ID.")
    return revision


def inventory(revision):
    # Use Git object IDs, modes and paths. This avoids checkout line-ending differences
    # and catches renames, removals, executable-bit changes and new submodule pointers.
    files = {}
    for entry in git("ls-tree", "-rz", "--full-tree", revision).split(b"\0"):
        if not entry:
            continue
        metadata, path = entry.split(b"\t", 1)
        name = path.decode("utf-8", "surrogateescape")
        if domain(name):
            files[name] = metadata
    if not files:
        raise ValueError("The target has no Android files.")
    return files


def summarize(files):
    groups = defaultdict(list)
    whole = hashlib.sha256()
    for name in sorted(files):
        entry = files[name] + b"\t" + name.encode("utf-8", "surrogateescape") + b"\0"
        whole.update(entry)
        groups[domain(name)].append(entry)
    return {
        "sha256": whole.hexdigest(),
        "domains": {
            key: {"files": len(rows), "sha256": hashlib.sha256(b"".join(rows)).hexdigest()}
            for key, rows in sorted(groups.items())
        },
    }


def read_baseline(manifest):
    if not isinstance(manifest, dict) or manifest.get("schemaVersion") != 1:
        raise ValueError("Unsupported Android parity baseline format.")
    revision = manifest.get("revision")
    if not isinstance(revision, str) or not OBJECT_ID.fullmatch(revision):
        raise ValueError("Invalid pinned Android revision.")
    expected = {"sha256": manifest["sha256"], "domains": manifest["domains"]}
    if not isinstance(expected["domains"], dict) or not expected["domains"]:
        raise ValueError("Missing domain hashes.")
    try:
        resolve(revision)
    except ValueError:
        return revision, expected, None  # A shallow checkout may lack the original tree.
    files = inventory(revision)
    if summarize(files) != expected:
        raise ValueError("Baseline hashes or domain rules differ from the recorded Android revision.")
    return revision, expected, files


def report_changes(reference, expected, before, after, current):
    changed = defaultdict(list)
    if before is not None:
        for path in sorted(set(before) | set(after)):
            if before.get(path) != after.get(path):
                status = "A" if path not in before else "D" if path not in after else "M"
                changed[domain(path)].append(f"    {status} {json.dumps(path, ensure_ascii=True)}")
    for area in sorted(set(expected["domains"]) | set(current["domains"])):
        old, new = expected["domains"].get(area), current["domains"].get(area)
        if old == new:
            continue
        print(f"  {area}  {(old or {}).get('files', 0)} -> {(new or {}).get('files', 0)} files")
        for detail in changed[area][:30]:
            print(detail)
        if len(changed[area]) > 30:
            print(f"    ... and {len(changed[area]) - 30} more")
    if before is None:
        print(f"  For per-file diagnostics fetch the baseline with git fetch --depth=1 origin {reference}")


def main(argv=None):
    global ROOT
    parser = argparse.ArgumentParser(description="Check Android changes against the reviewed Windows parity baseline.")
    parser.add_argument("--android", type=Path, help="Path to a separate Android checkout.")
    commands = parser.add_mutually_exclusive_group()
    commands.add_argument("--target", action="append", metavar="REF", help="Git ref to check, repeatable. Defaults to HEAD.")
    commands.add_argument("--record", metavar="REF", help="Record an explicitly reviewed Android revision.")
    parser.add_argument("--pre-merge-main", metavar="REF",
                        help="With --record, pin the reviewed origin/main inventory until Android changes land.")
    args = parser.parse_args(argv)
    if args.android is not None:
        ROOT = args.android.resolve()
    try:
        if args.pre_merge_main and not args.record:
            raise ValueError("--pre-merge-main requires --record.")
        if args.record is not None:
            revision = resolve(args.record)
            record = {"schemaVersion": 1, "revision": revision, **summarize(inventory(revision))}
            if args.pre_merge_main:
                record["preMergeMain"] = resolve(args.pre_merge_main)
            MANIFEST.write_text(json.dumps(record, indent=2) + "\n", encoding="utf-8", newline="\n")
            print(f"Recorded Android revision {revision} with inventory SHA-256 {record['sha256']}")
            return 0
        manifest = json.loads(MANIFEST.read_bytes())
        reference, expected, before = read_baseline(manifest)
        upstream = manifest.get("preMergeMain")
        if upstream is not None and (not isinstance(upstream, str) or not OBJECT_ID.fullmatch(upstream)):
            raise ValueError("Invalid pre-merge Android main revision.")
        print(f"Reviewed Android revision {reference} with inventory SHA-256 {expected['sha256']}")
        drift = False
        for ref in args.target or ["HEAD"]:
            revision = resolve(ref)
            # HEAD and the Android feature branch must both retain the integrated inventory.
            after = inventory(revision)
            current = summarize(after)
            if current == expected:
                print(f"{ref} ({revision}) matches all {len(current['domains'])} source and test groups.")
                continue
            base, summary, files = reference, expected, before
            if ref == "origin/main" and upstream:
                # Compare the paid app against its reviewed upstream tree while the
                # feature is pending. A Lite-only change can advance the commit ID.
                base = upstream
                files = after if revision == upstream else inventory(upstream)
                if files == after:
                    print(f"{ref} ({revision}) matches the reviewed pre-merge Android inventory.")
                    continue
                summary = summarize(files)
            drift = True
            print(f"Unreviewed Android changes in {ref} ({revision})")
            report_changes(base, summary, files, after, current)
            print(f"  Inspect with git diff --stat {base} {revision} -- . ':(exclude)windows' ':(exclude)lite'")
        if drift:
            print("Review each changed behavior and test on Windows, then update the baseline with")
            print("  python scripts/parity.py --android <android-checkout> --record <reviewed-android-commit>")
        return int(drift)
    except (OSError, ValueError, KeyError, TypeError) as error:
        print(f"Android parity check failed. {error}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
