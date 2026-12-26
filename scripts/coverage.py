"""Merge Coverlet JSON by branch identity for one build. Reject incomplete measurements."""
import hashlib
import json
import sys
from pathlib import Path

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


def main():
    out = ROOT / 'artifacts' / 'coverage'
    suites = sorted((ROOT / 'tests').glob('*.Tests/*.csproj'))
    modules = {p.stem + '.dll' for p in (ROOT / 'src').glob('*/*.csproj')}
    reports = []
    for suite in suites:
        found = list((out / suite.stem).glob('*/coverage.json'))
        check(len(found) == 1, f"Expected one report for {suite.stem}, found {len(found)}")
        reports += found
        testbin = suite.parent / 'bin/qa/Release/net10.0'
        for library in modules:
            binary = testbin / library
            if binary.is_file():
                built = ROOT / 'src' / library[:-4] / 'bin/qa/Release/net10.0' / library
                check(hashlib.sha256(binary.read_bytes()).digest() == hashlib.sha256(built.read_bytes()).digest(),
                      f"Different production binary {binary}")
    branches, lines = collect(reports, modules)
    for module in sorted(modules):
        counts = [hit for key, hit in branches.items() if key[0] == module]
        print(f"{module:33} {sum(counts):5}/{len(counts):5}  {sum(counts)/len(counts):6.2%}")
    total, hits = len(branches), sum(branches.values())
    print(f"All branches {hits}/{total} = {hits/total:.3%}. Lines {sum(lines.values())}/{len(lines)} = {sum(lines.values())/len(lines):.3%}")
    (out / 'uncovered.txt').write_text('\n'.join(str(k) for k, hit in branches.items() if not hit), encoding='utf-8')
    (out / 'totals.json').write_text(json.dumps(dict(covered=hits, total=total, lineCovered=sum(lines.values()),
                                                lineTotal=len(lines), passed=passes(hits, total))))
    return 0 if passes(hits, total) else 1


if __name__ == '__main__':
    sys.exit(main())
