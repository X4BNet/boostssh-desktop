"""Submit a free, private-audience MSIX update for certification with a manual release hold."""
import json
import os
from pathlib import Path
import re
import subprocess
from urllib.request import Request, urlopen
import xml.etree.ElementTree as ET
import zipfile


def github_assertion():
    # An upload can outlive the GitHub assertion. Request a new one for each
    # CLI process, including reconfigure, without using a file or GITHUB_ENV.
    try:
        url = os.environ["ACTIONS_ID_TOKEN_REQUEST_URL"]
        token = os.environ["ACTIONS_ID_TOKEN_REQUEST_TOKEN"]
        if os.environ.get("GITHUB_ACTIONS") != "true" or not url.startswith("https://") or not token:
            raise ValueError
        request = Request(url + "&audience=api://AzureADTokenExchange")
        request.add_unredirected_header("Authorization", f"Bearer {token}")
        with urlopen(request, timeout=30) as response:
            assertion = json.load(response)["value"]
        # Reject malformed responses, including newlines in the mask command.
        if not re.fullmatch(r"[A-Za-z0-9_-]+(?:\.[A-Za-z0-9_-]+){2}", assertion):
            raise ValueError
    except Exception:
        raise RuntimeError("Could not obtain a GitHub OIDC assertion for Microsoft Store") from None
    print(f"::add-mask::{assertion}", flush=True)
    return assertion


def msstore(*args, payload=None):
    # The v0.4.5 CLI sends progress to stderr and PascalCase JSON to stdout.
    # Drafts can contain private review notes and signed upload URLs. Keep both
    # streams out of public logs and pass the full update on stdin, never argv.
    env = {key: value for key, value in os.environ.items()
           if not key.startswith(("ACTIONS_", "GITHUB_", "MSSTORE_CLIENT_ASSERTION"))
           and key not in ("TENANT", "SELLER", "CLIENT", "CLIENT_SECRET")}
    env["MSSTORE_CLIENT_ASSERTION"] = github_assertion()
    result = subprocess.run(["msstore", *args], env=env, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                            input=json.dumps(payload).encode() if payload is not None else b"")
    if result.returncode:
        raise RuntimeError(f"Microsoft Store {args[0]} failed ({result.returncode}). Check Partner Center.")
    if args[:2] in (("apps", "get"), ("submission", "get")):
        try:
            return json.loads(result.stdout)
        except ValueError:
            raise RuntimeError("Invalid JSON from Microsoft Store") from None


def read_private_submission(product, expected_id):
    # The CLI returns the pending draft if one exists, otherwise the last
    # published submission. Hidden alone does not guarantee restricted access.
    data = msstore("submission", "get", product)
    match data:
        case {"Id": actual, "Visibility": "Private", "Pricing": {"PriceId": "Free"}} if actual == expected_id:
            return data
    raise ValueError("Cannot verify the expected free, private Store submission")


def submit(product, package):
    with zipfile.ZipFile(package) as archive:
        identity = ET.fromstring(archive.read("AppxManifest.xml")).find("{*}Identity").get("Name")
    app = msstore("apps", "get", product)
    if not identity or app["PackageIdentityName"] != identity or app["Id"] != product:
        raise ValueError("The MSIX identity does not match the configured Store product")
    # publish may delete an existing draft. Never replace another submission.
    if app["PendingApplicationSubmission"] is not None or not app["LastPublishedApplicationSubmission"]:
        raise ValueError("Expected a published product without a pending submission")
    published_id = app["LastPublishedApplicationSubmission"]["Id"]
    if not published_id:
        raise ValueError("Missing published submission ID")

    # Refuse to create an update for a public product or change its pricing.
    read_private_submission(product, published_id)
    msstore("publish", str(package), "--appId", product, "--priceId", "Free", "--noCommit")

    def pending_id():
        current = msstore("apps", "get", product)
        pending = current["PendingApplicationSubmission"]
        if (current["Id"] != product or not pending or not pending["Id"]
                or pending["Id"] == published_id):
            raise ValueError("Expected a new pending submission")
        return pending["Id"]

    draft_id = pending_id()

    def draft():
        data = read_private_submission(product, draft_id)
        active = [item["FileName"] for item in data["ApplicationPackages"]
                  if item["FileStatus"] != "PendingDelete"]
        if data["Status"] != "PendingCommit" or active != [package.name]:
            raise ValueError("Unexpected Store draft status or package")
        return data

    data = draft()
    if data["TargetPublishMode"] != "Manual":
        data["TargetPublishMode"] = "Manual"
        msstore("submission", "update", product, "-", payload=data)
    if pending_id() != draft_id or draft()["TargetPublishMode"] != "Manual":
        raise ValueError("Cannot confirm manual publication of this draft")
    msstore("submission", "publish", product)


def main():
    if not all(os.environ.get(key) for key in ("PRODUCT_ID", "MSIX_PATH", "TENANT", "SELLER", "CLIENT")):
        raise ValueError("Incomplete Microsoft Store configuration")
    msstore("reconfigure", "--tenantId", os.environ["TENANT"], "--sellerId", os.environ["SELLER"],
            "--clientId", os.environ["CLIENT"], "--clientAssertion")
    submit(os.environ["PRODUCT_ID"], Path(os.environ["MSIX_PATH"]))
    print("Submitted for certification. Verify the private groups and no public release date before releasing manually.")


if __name__ == "__main__":
    main()
