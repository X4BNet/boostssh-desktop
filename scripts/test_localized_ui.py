"""Run the prebuilt Avalonia UI suite in isolated, bounded processes."""
import argparse
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import time
import unittest

ROOT = Path(__file__).resolve().parents[1]
TESTS = ROOT / "tests" / "BoostSSH.Tests"
CATALOG = ROOT / "localization"
RESULTS = ROOT / "artifacts" / "coverage" / "locale-ui"
SAMPLE = "en ar he fa de el hy ka ml ta th zh-hant ja sr-latn ak".split()


def check_inventory():
    # New window and popup construction sites require a fixture review.
    pattern = re.compile(r":\s*Window\b|\bnew\s+(?:Window|ContextMenu|Popup|NativeMenu)\b"
                         r"|=\s*(?:Ui\.)?(?:Panel|Dialog)\(")
    actual = {}
    for path in (ROOT / "src").glob("BoostSSH*/*.cs"):
        count = len(pattern.findall(path.read_text(encoding="utf-8")))
        if count:
            actual[path.name] = count
    expected = json.loads((TESTS / "LocaleUiInventory.json").read_text(encoding="utf-8"))
    if actual != expected:
        diff = {key: (expected.get(key), actual.get(key)) for key in set(expected) | set(actual)
                if expected.get(key) != actual.get(key)}
        raise RuntimeError(f"Update localized screen fixtures for changed UI factories: {diff}")


class LocaleInventoryTests(unittest.TestCase):
    def test_screen_factories_have_reviewed_fixtures(self):
        # Catch merge mismatches in the baseline job before the native builds complete.
        check_inventory()


def run():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--sample", action="store_true", help="Representative Linux scripts and fallback")
    args = parser.parse_args()
    start = time.monotonic()
    check_inventory()
    review = json.loads((CATALOG / "review.json").read_text(encoding="utf-8"))
    tags = ["en", *review]
    if len(set(tags)) < 160 or len(set(tags)) != len(tags):
        raise RuntimeError("Incomplete X4B locale roster")
    if args.sample:
        if not set(SAMPLE).issubset(tags):
            raise RuntimeError("Linux sample contains an unknown locale")
        tags = SAMPLE
    workers = 1 if args.sample else min(3, os.cpu_count() or 1)
    processes = []
    results = []
    run_dir = RESULTS / str(time.time_ns())
    try:
        for i in range(workers):
            out = run_dir / str(i)
            out.mkdir(parents=True)
            batch = tags[i::workers]
            env = dict(os.environ, BOOSTSSH_UI_TAGS=",".join(batch), BOOSTSSH_UI_OUT=str(out),
                       BOOSTSSH_UI_CATALOG=str(CATALOG))
            cmd = ["dotnet", "test", str(TESTS / "BoostSSH.Tests.csproj"), "--no-build", "-c", "Release",
                   "-p:BaseOutputPath=bin/qa/", "--filter", "FullyQualifiedName~LocaleUiTests.LocalizedScreens",
                   "--results-directory", str(out), "--logger", "trx"]
            with (out / "test.log").open("w", encoding="utf-8") as log:
                process = subprocess.Popen(cmd, cwd=ROOT, env=env, stdout=log, stderr=subprocess.STDOUT)
            processes.append((process, out, batch))

        failed = False
        for process, out, batch in processes:
            process.wait(timeout=max(1, 520 - (time.monotonic() - start)))
            report = out / "results.jsonl"
            rows = [json.loads(s) for s in report.read_text(encoding="utf-8").splitlines()] if report.exists() else []
            completed = [row for row in rows if "screens" in row]
            for row in completed:
                if row["active"] != review.get(row["tag"], {}).get("active", 0):
                    raise RuntimeError(f"Catalog count mismatch for {row['tag']}")
            results.extend(completed)
            if process.returncode or [row["tag"] for row in completed] != batch or len(rows) != len(completed):
                failed = True
                print((out / "test.log").read_text(encoding="utf-8", errors="replace")[-3500:], flush=True)
            print(f"Worker {out.name} completed {len(completed)} of {len(batch)} requests.", flush=True)
        if failed:
            raise RuntimeError("Localized screen checks failed. See worker results.jsonl, logs and screenshots.")
        if any(set(row["screens"]) != set(results[0]["screens"]) for row in results):
            raise RuntimeError("Unequal screen inventory across locales")
        summary = dict(requests=len(tags), active=sum(review[t]["active"] > 0 for t in tags if t != "en"),
                       draftOnly=sum(review[t]["active"] == 0 for t in tags if t != "en"),
                       screens=len(results[0]["screens"]), observations=sum(len(r["screens"]) for r in results),
                       labels=sum(r["labels"] for r in results), controls=sum(r["actions"] for r in results),
                       seconds=round(time.monotonic() - start, 1))
        print(json.dumps(summary))
        (run_dir / "summary.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
    finally:
        for process, _, _ in processes:
            if process.poll() is None:
                process.kill()
                process.wait()


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8", errors="backslashreplace")
    sys.stderr.reconfigure(encoding="utf-8", errors="backslashreplace")
    run()
