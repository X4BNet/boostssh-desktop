"""Merge Coverlet JSON by branch identity for one build. Reject incomplete measurements."""
import argparse
import hashlib
import json
import sys
from collections import Counter
from pathlib import Path
from xml.etree import ElementTree

ROOT = Path(__file__).resolve().parents[1]


def check(condition, message):
    if not condition:
        raise ValueError(message)


def passes(hits, total):
    return total > 0 and 10 * hits >= 9 * total


def collect(reports, required):
    branches, lines, seen = {}, {}, set()
    manifests = {}
    for report in reports:
        check(report.resolve() not in seen, f"Repeated report {report}")
        seen.add(report.resolve())
        modules = json.loads(report.read_bytes())
        check(bool(modules), f"Empty report {report}")
        for library, documents in modules.items():
            check(library in required, f"Unexpected module {library}")
            inventory = set()
            for document, classes in documents.items():
                # Coverlet uses an absolute PDB source path. Match the same
                # repository document on both runners, never just its basename.
                document = document.replace('\\', '/')
                if '/src/' in document:
                    document = 'src/' + document.rsplit('/src/', 1)[1]
                for name, methods in classes.items():
                    for method, data in methods.items():
                        prefix = (library, document, name, method)
                        for line, count in data['Lines'].items():
                            lines[library, document, line] = lines.get((library, document, line), False) or count > 0
                        for branch in data['Branches']:
                            key = (*prefix, branch['Offset'], branch['EndOffset'], branch['Path'], branch['Ordinal'])
                            inventory.add(key)
                            branches[key] = branches.get(key, False) or branch['Hits'] > 0
            check(inventory, f"Missing branch inventory for {library}")
            check(manifests.setdefault(library, inventory) == inventory, f"Inconsistent symbols for {library}")
    check(required == set(manifests), f"Missing production modules {required-set(manifests)}")
    return branches, lines


def suite_reports(out, suites, modules, verify_binaries):
    reports = []
    for suite in suites:
        found = list((out / suite.stem).glob('*/coverage.json'))
        check(len(found) == 1, f"Expected one report for {suite.stem}, found {len(found)}")
        reports += found
        if not verify_binaries:
            continue
        framework = ElementTree.parse(suite).findtext("./PropertyGroup/TargetFramework") or "net10.0"
        testbin = suite.parent / 'bin/qa/Release' / framework
        for library in modules:
            binary = testbin / library
            if binary.is_file():
                project = ROOT / 'src' / library[:-4] / (library[:-4] + '.csproj')
                target = ElementTree.parse(project).findtext("./PropertyGroup/TargetFramework") or "net10.0"
                built = ROOT / 'src' / library[:-4] / 'bin/qa/Release' / target / library
                check(hashlib.sha256(binary.read_bytes()).digest() == hashlib.sha256(built.read_bytes()).digest(),
                      f"Different production binary {binary}")
    return reports


def compare_test_results(windows, linux, suites):
    # The same suites run on both platforms, with explicit skips for OS-specific cases.
    # A child writing to the runner's output can otherwise silently drop test results.
    def inventory(folder, suite):
        files = list((folder / suite.stem).glob('*.trx'))
        check(len(files) == 1, f"Expected one TRX for {suite.stem} in {folder}, found {len(files)}")
        results = ElementTree.parse(files[0]).findall('./{*}Results/{*}UnitTestResult')
        check(results, f"Empty test results in {files[0]}")
        return Counter(result.attrib['testName'] for result in results)

    for suite in suites:
        win, lin = inventory(windows, suite), inventory(linux, suite)
        check(win == lin, f"Inconsistent results for {suite.stem}. "
                          f"Missing on Windows {lin - win}. Missing on Linux {win - lin}.")


def main():
    parser = argparse.ArgumentParser()
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument('--collect-only', action='store_true',
                      help='Validate the local build and its reports before uploading to the joint CI gate.')
    mode.add_argument('--combine', type=Path, nargs=2, metavar=('WINDOWS', 'LINUX'),
                      help='Combine two complete, validated sets of reports from the same checkout.')
    args = parser.parse_args()
    out = ROOT / 'artifacts' / 'coverage'
    all_suites = sorted((ROOT / 'tests').glob('*.Tests/*.csproj'))
    suites = [p for p in all_suites if '.Windows.Tests' not in p.stem]
    windows_suites = [p for p in all_suites if '.Windows.Tests' in p.stem]
    common_modules = {p.stem + '.dll' for p in (ROOT / 'src').glob('*/*.csproj')
                      if p.stem != 'BoostSSH.CommandPalette'}
    modules = common_modules | {'BoostSSH.CommandPalette.dll'} if args.combine or sys.platform == 'win32' else common_modules
    if args.combine:
        out.mkdir(parents=True, exist_ok=True)
        compare_test_results(*args.combine, suites)
        reports = suite_reports(args.combine[0], suites + windows_suites, modules, False)
        reports += suite_reports(args.combine[1], suites, modules, False)
    else:
        selected = suites + windows_suites if sys.platform == 'win32' else suites
        reports = suite_reports(out, selected, modules, True)
    branches, lines = collect(reports, modules)
    for module in sorted(modules):
        counts = [hit for key, hit in branches.items() if key[0] == module]
        print(f"{module:33} {sum(counts):5}/{len(counts):5}  {sum(counts)/len(counts):6.2%}")
    total, hits = len(branches), sum(branches.values())
    print(f"All branches {hits}/{total} = {hits/total:.3%}. Lines {sum(lines.values())}/{len(lines)} = {sum(lines.values())/len(lines):.3%}")
    (out / 'uncovered.txt').write_text('\n'.join(str(k) for k, hit in branches.items() if not hit), encoding='utf-8')
    (out / 'totals.json').write_text(json.dumps(dict(covered=hits, total=total, lineCovered=sum(lines.values()),
                                                lineTotal=len(lines), passed=passes(hits, total))))
    return 0 if args.collect_only or passes(hits, total) else 1


if __name__ == '__main__':
    sys.exit(main())
