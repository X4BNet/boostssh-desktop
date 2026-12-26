"""Publish one tested desktop build. Only the final CI job gets write access."""
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys

from release_assets import ASSETS, CHECKSUMS

VERSION = re.compile(r"v?[0-9]+(?:\.[0-9]+)*(?P<pre>-[0-9A-Za-z][0-9A-Za-z.-]*)?(?:\+[0-9A-Za-z][0-9A-Za-z.-]*)?")


def gh(*args, data=None):
    result = subprocess.run(["gh", *args], check=True, stdout=subprocess.PIPE,
                            input=None if data is None else json.dumps(data).encode())
    return result.stdout


def api(path, method="GET", data=None):
    args = ["api", "repos/{owner}/{repo}/" + path, "--method", method]
    if data is not None:
        args += ["--input", "-"]
    return json.loads(gh(*args, data=data))


def pages(path):
    page = 1
    while True:
        items = api(f"{path}?per_page=100&page={page}")
        yield from items
        if len(items) < 100:
            return
        page += 1


def release_tag(event, ref, sha):
    if not re.fullmatch("[0-9a-f]{40}", sha):
        raise ValueError("Expected a full commit SHA")
    if event == "push" and ref == "refs/heads/main":
        return "git-" + sha
    if event in ("push", "release") and ref.startswith("refs/tags/"):
        tag = ref.removeprefix("refs/tags/")
        if VERSION.fullmatch(tag):
            return tag
    return None


def check_target(tag, sha):
    # GitHub's tags list resolves both annotated and lightweight tags to commits.
    # Never attach an old build to a version somebody has moved.
    versioned = False
    for remote in pages("tags"):
        if remote["commit"]["sha"] == sha and VERSION.fullmatch(remote["name"]):
            versioned = True
        if remote["name"] == tag:
            if remote["commit"]["sha"] != sha:
                raise ValueError(f"{tag} points at a different commit")
            return True
    if not tag.startswith("git-"):
        raise ValueError(f"Version tag {tag} was removed")
    return not versioned


def notes(tag, sha, repo):
    drive = (f"Choose **Sync** to [connect Google Drive]({repo}/blob/{sha}/docs/Windows.md#sharing-configuration-with-android)."
             if repo.lower() == "https://github.com/x4bnet/boostssh-desktop" else "Google Drive requires a configured client.")
    return f"""BoostSSH Desktop **{tag}** · [source]({repo}/tree/{sha})

- Windows x64 and Linux x64 have passed CI. Windows ARM64 is **untested**.
- {drive}
- These builds are unsigned. [Linux setup]({repo}/blob/{sha}/docs/linux.md)
- Check downloads against `SHA256SUMS`. Keep `BoostSSH-notices.zip` with the Windows executables.

[Build instructions and patches]({repo}/tree/{sha}/native) · [Third-party notices]({repo}/blob/{sha}/THIRD_PARTY_NOTICES.md) · [libssh 0.12.2 source](https://www.libssh.org/files/0.12/libssh-0.12.2.tar.xz) · [mosh-rs source](https://github.com/Arunjay4213/mosh-rs/tree/v0.2.0)
"""


def checksums(digests):
    return "".join(f"{digests[name]}  {name}\n" for name in digests).encode()


def digest(asset):
    value = asset.get("digest") or ""
    if asset["state"] != "uploaded" or not asset["size"] or not re.fullmatch("sha256:[0-9a-f]{64}", value):
        raise ValueError(f"Cannot verify uploaded asset {asset['name']}")
    return value.split(":")[1]


def publish(folder, tag, sha, repo):
    if not check_target(tag, sha):
        print("This commit already has a version tag. Its tag build owns publication.")
        return
    marker = f"<!-- boostssh-desktop:{sha} -->"
    release = next((r for r in pages("releases") if r["tag_name"] == tag), None)
    if release is None:
        version = VERSION.fullmatch(tag)
        release = api("releases", "POST", {
            "tag_name": tag, "target_commitish": sha, "name": "BoostSSH " + tag,
            "body": marker + "\n" + notes(tag, sha, repo), "draft": True,
            "prerelease": version is None or bool(version["pre"]),
        })

    path = f"releases/{release['id']}"
    owned = release["draft"] and (release.get("body") or "").startswith(marker)
    if tag.startswith("git-") and release["draft"] and release["target_commitish"] != sha:
        raise ValueError("Draft targets a different commit")

    # Published binaries can be different on a rebuild of the same revision.
    # Keep them and use their GitHub digests when completing a partial release.
    existing = {a["name"]: a for a in pages(path + "/assets")}
    expected = {}
    upload = []
    for name in ASSETS:
        if name == CHECKSUMS:
            continue
        if name in existing and not owned:
            expected[name] = digest(existing[name])
        else:
            with (folder / name).open("rb") as stream:
                expected[name] = hashlib.file_digest(stream, "sha256").hexdigest()
            upload.append(name)
    manifest = checksums(expected)
    expected[CHECKSUMS] = hashlib.sha256(manifest).hexdigest()
    keep_manifest = CHECKSUMS in existing and not owned
    if keep_manifest:
        if digest(existing[CHECKSUMS]) != expected[CHECKSUMS]:
            raise ValueError("Existing SHA256SUMS conflicts with this release")
    flags = ["--clobber"] if owned and existing else []
    if upload:
        gh("release", "upload", tag, *(str(folder / name) for name in upload), *flags)
    # gh uploads files concurrently. A partial upload must not commit the
    # checksums of files that a retry may need to rebuild.
    if not keep_manifest:
        (folder / CHECKSUMS).write_bytes(manifest)
        gh("release", "upload", tag, str(folder / CHECKSUMS), *flags)

    uploaded = {a["name"]: a for a in pages(path + "/assets")}
    for name, checksum in expected.items():
        if name not in uploaded or digest(uploaded[name]) != checksum:
            raise ValueError(f"Upload failed verification for {name}")
    if owned:
        if not check_target(tag, sha):
            raise ValueError("A version tag appeared during upload. Leaving the preview as a draft.")
        api(path, "PATCH", {"draft": False, "make_latest": "false" if release["prerelease"] else "legacy"})
    print(f"Verified {len(expected)} assets for {tag}")


if __name__ == "__main__":
    commit = os.environ["GITHUB_SHA"]
    target = release_tag(os.environ["GITHUB_EVENT_NAME"], os.environ["GITHUB_REF"], commit)
    if target:
        publish(Path(sys.argv[1]), target, commit, os.environ["GITHUB_SERVER_URL"] + "/" + os.environ["GITHUB_REPOSITORY"])
