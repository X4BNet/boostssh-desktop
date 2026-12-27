"""Build the portable CI downloads with the official Drive client on release refs."""

import os
from pathlib import Path
import subprocess
import sys
import tempfile

from release import VERSION
from store_google import client_resource, verify_resource


def official_build(repository, event, ref):
    if repository.lower() != "x4bnet/boostssh-desktop":
        return False
    if event not in ("push", "release", "workflow_dispatch"):
        return False
    return ref == "refs/heads/main" or (
        ref.startswith("refs/tags/") and VERSION.fullmatch(ref.removeprefix("refs/tags/")) is not None
    )


def official_ref():
    return official_build(os.environ["GITHUB_REPOSITORY"], os.environ["GITHUB_EVENT_NAME"],
                          os.environ["GITHUB_REF"])


def publish(rid):
    # Consume the Actions input here, before starting a build tool or worker.
    config = os.environ.pop("BOOSTSSH_GOOGLE_CLIENT_JSON", "")
    client = client_resource(config) if official_ref() else None
    linux = rid == "linux-x64"
    if not linux and rid not in ("win-x64", "win-arm64"):
        raise ValueError("Unexpected desktop platform")
    command = (["bash", "scripts/Publish-Linux.sh"] if linux else
               ["pwsh", "-NoProfile", "-File", "scripts/Publish.ps1", "-RuntimeIdentifier", rid])
    with tempfile.TemporaryDirectory(prefix="boostssh-publish-") as temp:
        if client:
            resource = Path(temp) / "desktop.json"
            if linux:
                resource.write_bytes(client)
                command.append(str(resource))
            else:
                # The Windows publisher accepts a Google download and validates the project
                # independently. Only its two-field resource is passed to MSBuild.
                resource.write_text(config, encoding="utf-8")
                command.extend(["-GoogleDesktopClient", str(resource)])
        subprocess.run(command, check=True)
    launcher = Path("artifacts") / rid / ("BoostSSH" if linux else "BoostSSH.exe")
    verify_resource(launcher, client)
    print("Verified Google Drive client in portable build:", bool(client))


if __name__ == "__main__":
    if sys.argv[1] == "--environment":
        print("environment=" + ("store-build" if official_ref() else "store-validation"))
    else:
        publish(sys.argv[1])
