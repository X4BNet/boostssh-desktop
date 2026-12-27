"""Verify a release or a pinned client copy using only the Python standard library."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import sys
import uuid

ROOT = Path(__file__).resolve().parent
REPOSITORY = "https://github.com/X4BNet/boostssh-contracts"
VERSION = 1


def require(ok, message):
    if not ok:
        raise ValueError(message)


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def unique(items):
    result = {}
    for key, value in items:
        require(key not in result, f"Repeated JSON key {key}")
        result[key] = value
    return result


def read(path):
    return json.loads(path.read_text(encoding="utf-8"), object_pairs_hook=unique)


def encode(data):
    return (json.dumps(data, indent=2, sort_keys=True, ensure_ascii=False) + "\n").encode()


def inventory(root):
    directory = root / "formats"
    files = [root / "check.py", root / "LICENSE"]
    for path in sorted(directory.rglob("*")):
        require(not path.is_symlink(), f"Symlinks are not allowed in formats: {path.name}")
        if path.is_file():
            require(path.suffix in {".json", ".md"}, f"Unexpected format file {path.name}")
            files.append(path)
    return {"version": VERSION, "files": {p.relative_to(root).as_posix(): sha(p) for p in files}}


def group_name_key(value):
    return value.strip(''.join(chr(i) for i in range(33))).translate(
        str.maketrans('ABCDEFGHIJKLMNOPQRSTUVWXYZ', 'abcdefghijklmnopqrstuvwxyz'))


def validate_groups(data):
    require(data['version'] == 1 and data['groupRecord'] == 'ConnectionGroup'
            and data['sshMembershipRecord'] == 'ConnectionGroupMembership'
            and data['clusterGroupsField'] == 'groupIds', 'Invalid shared group contract')

    def identifier(value):
        require(str(uuid.UUID(value)) == value, 'Groups require canonical bare UUIDs')
        return value

    groups = {identifier(row['id']): row['name'] for row in data['groups']}
    require(len(groups) == len(data['groups']) and all(group_name_key(n) for n in groups.values()),
            'Missing or repeated group definitions')
    counts = dict.fromkeys(groups, 0)
    connections = set()
    kinds = set()
    for connection in data['connections']:
        key = (connection['kind'], identifier(connection['id']))
        require(key not in connections and key[0] in {'ssh', 'kubernetes'}, 'Invalid group member')
        connections.add(key)
        kinds.add(key[0])
        ids = connection['groupIds']
        require(len(ids) == len(set(ids)) and all(identifier(i) in groups for i in ids),
                'Missing or repeated group reference')
        for group in ids:
            counts[group] += 1
    require(kinds == {'ssh', 'kubernetes'} and counts == data['expectedCounts'], 'Incorrect combined group counts')
    require(all(group_name_key(row['input']) == row['key'] for row in data['names']), 'Invalid group name matching')
    migration = data['migration']
    existing = {identifier(row['id']): row for row in migration['existing']}
    aliases = {}
    for legacy in sorted(migration['legacy'], key=lambda row: row['id']):
        original = identifier(legacy['id'])
        name = legacy['name'].strip(''.join(chr(i) for i in range(33)))
        require(name, 'Empty migrated group name')
        matches = sorted(row['id'] for row in existing.values() if row['scope'] == 'personal'
                         and group_name_key(row['name']) == group_name_key(name))
        target = original if original in matches else matches[0] if matches else None
        if target is None:
            target, attempt = original, 0
            while target in existing or target in migration.get('tombstones', []):
                digest = hashlib.md5(f'BoostSSH Kubernetes group:{original}:{attempt}'.encode()).digest()
                target = str(uuid.UUID(bytes=digest, version=3))
                attempt += 1
            existing[target] = {'id': target, 'name': name, 'scope': 'personal'}
        aliases[original] = target
    require(aliases == migration['expectedAliases'], 'Incorrect legacy group migration')


def validate(root, android=None):
    formats = root / "formats"
    validate_groups(read(formats / "groups/ConnectionGroups.json"))
    for client in ("Android", "Windows"):
        vault = read(formats / "vault" / f"{client}.json")
        require(vault["code"].startswith("BSR1-"), f"{client} recovery code prefix")
        for name, purpose in (("header", "key-wrap"), ("snapshot", "snapshot")):
            row = vault[name]
            require(row["formatVersion"] == 3 and row["purpose"] == purpose, f"{client} {name} type")
            require(row["vaultId"] == vault["header"]["vaultId"], f"{client} vault identity")
            require(row["ciphertext"] and row["nonce"], f"{client} empty {name}")
        backup = read(formats / "backup" / f"{client}Local.json")
        require(backup["formatVersion"] == 2 and backup["schemaVersion"] == 1, f"{client} backup type")
        require(backup["cipher"] and backup["kdf"], f"{client} empty backup")
    packet = read(formats / "transcripts/Android.json")
    require(packet["version"] == 1 and packet["sequence"] == 0 and packet["previous"] == "",
            "Expected the first transcript segment")
    require(packet["nonce"] and packet["data"] and packet["session"] and packet["part"], "Incomplete transcript")
    # Only inspect the serialized header. Both readers authenticate its original text.
    wrapped = json.loads(packet["wrapped"], object_pairs_hook=unique)
    require(wrapped["deviceId"] == packet["epoch"], "Transcript key epoch mismatch")
    icons = read(formats / "icons/ConnectionIcons.json")
    prefix = "terminal:connection_icon:"
    require(icons["version"] == 1 and icons["connectionKey"] == prefix + icons["id"]
            and icons["clusterKey"] == prefix + "kube:" + icons["id"], "Invalid icon key")
    cases = icons["cases"]
    require(cases and len({case["saved"] for case in cases}) == len(cases), "Missing or repeated icon cases")
    require(all(isinstance(case[key], str) for case in cases for key in ("saved", "canonical")), "Invalid icon case")
    matrix = read(formats / "kubernetes/releases.json")
    rows = matrix["engines"]
    require(matrix["protocol"] == 1 and rows and len({r["minor"] for r in rows}) == len(rows),
            "Missing or duplicate Kubernetes lines")
    for row in rows:
        require(row["clientVersion"].startswith(row["minor"] + ".") and row["helmVersion"], "Invalid tool pairing")
    if android:
        lock = read(android)
        fields = ("minor", "clientVersion", "helmVersion")
        pairs = [{k: r[k] for k in fields} for r in lock["engines"]]
        require(matrix == {"protocol": lock["protocol"], "engines": pairs}, "Android Kubernetes tool versions differ")


def verify_manifest(root, pinned=False):
    manifest = root / "manifest.json"
    require(manifest.read_bytes() == encode(inventory(root)), "Contract files differ from manifest.json")
    if pinned:
        pin = read(root / "source.json")
        require(pin["repository"] == REPOSITORY and re.fullmatch("[0-9a-f]{40}", pin["revision"]), "Invalid source pin")
        require(pin["manifestSha256"] == sha(manifest), "Corrupt or stale contract pin")


def check(root, pinned=False, android=None):
    verify_manifest(root, pinned)
    validate(root, android)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    options = parser.add_mutually_exclusive_group()
    options.add_argument("--pinned", action="store_true", help="Require a client source.json pin")
    options.add_argument("--record", action="store_true", help="Refresh the canonical manifest after review")
    parser.add_argument("--android-lock", type=Path, help="Check the Android Kubernetes tool matrix")
    args = parser.parse_args()
    if args.record:
        require(not (ROOT / "source.json").exists(), "Refresh the original repository, not a client copy")
        validate(ROOT)
        (ROOT / "manifest.json").write_bytes(encode(inventory(ROOT)))
    check(ROOT, args.pinned, args.android_lock)
    print(f"BoostSSH contracts v{VERSION} verified")


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, TypeError, KeyError, AttributeError) as error:
        sys.exit(f"Contract verification failed: {error}")
