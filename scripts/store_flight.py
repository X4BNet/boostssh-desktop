"""Send an x64 MSIX only to the BoostSSH internal Microsoft Store package flight."""
from http.client import HTTPException
import json
import os
from pathlib import Path
import re
import tempfile
import time
from urllib.error import HTTPError
from urllib.parse import parse_qs, urlencode, urlsplit
from urllib.request import build_opener, HTTPRedirectHandler, Request
import xml.etree.ElementTree as ET
import zipfile

from submit_store import github_assertion


PRODUCT = "9P2RT8D1RBQF"
RESOURCE = "https://manage.devcenter.microsoft.com"
GUID = re.compile(r"[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}", re.I)
ACCEPTED = {"PreProcessing", "Certification", "Release", "PendingPublication", "Publishing", "Published"}
SUBMISSIONS = rf"/flights/{GUID.pattern}/submissions"
WRITES = {
    "POST": re.compile(rf"/flights|{SUBMISSIONS}(?:/[0-9]+/commit)?", re.I),
    "PUT": re.compile(rf"{SUBMISSIONS}/[0-9]+", re.I),
}


class FlightError(RuntimeError):
    """Only fixed diagnostics suitable for public CI logs."""


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, *args):
        return None


def send(request, operation, *, upload=False, empty_list=False):
    # Do not forward assertions, access tokens, packages or SAS URLs on redirects.
    # Only retry reads. A failed POST response can still mean a successful write.
    for attempt in range(4):
        try:
            with build_opener(NoRedirect).open(request, timeout=600 if upload else 60) as response:
                if upload:
                    if response.status != 201:
                        raise FlightError("Azure did not confirm the package upload")
                    return
                data = json.load(response)
                if not isinstance(data, dict):
                    raise FlightError(f"Unexpected response from {operation}")
                return data
        except HTTPError as error:
            with error:
                # A numeric Entra diagnostic helps fix federation without exposing the JWT or subject.
                if operation == "Entra token exchange":
                    match = re.search(rb"\bAADSTS([0-9]{4,10})\b", error.read(8192))
                    if match:
                        raise FlightError(f"Entra token exchange failed (AADSTS{match[1].decode()})") from None
            if empty_list and error.code == 404:  # Documented /listflights response for zero flights.
                return {"value": [], "totalCount": 0}
            if error.code not in (408, 429, 500, 502, 503, 504) or request.get_method() != "GET" or attempt == 3:
                raise FlightError(f"{operation} failed (HTTP {error.code})") from None
        except (HTTPException, OSError, ValueError):
            if request.get_method() != "GET" or attempt == 3:
                raise FlightError(f"Could not complete {operation}") from None
        time.sleep(5 * 2**attempt)


class Store:
    def __init__(self, tenant, client):
        if not GUID.fullmatch(tenant) or not GUID.fullmatch(client):
            raise FlightError("Expected Entra tenant and application IDs")
        self.tenant, self.client = tenant, client
        self.refresh_at = 0

    def token(self):
        if time.monotonic() >= self.refresh_at:
            body = urlencode({
                "client_id": self.client,
                "grant_type": "client_credentials",
                "scope": RESOURCE + "/.default",
                "client_assertion_type": "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
                "client_assertion": github_assertion(),
            }).encode()
            request = Request(f"https://login.microsoftonline.com/{self.tenant}/oauth2/v2.0/token", body)
            auth = send(request, "Entra token exchange")
            token = auth.get("access_token")
            if not isinstance(token, str) or not re.fullmatch(r"[a-zA-Z0-9._~+/-]+=*", token):
                raise FlightError("Missing or invalid Store access token")
            self.access_token = token
            self.refresh_at = time.monotonic() + min(3000, int(auth["expires_in"]) - 120)
        return self.access_token

    def call(self, method, path, payload=None):
        # Application submissions are read-only. Never fall back to a non-flighted update.
        if method != "GET" and (method not in WRITES or not WRITES[method].fullmatch(path)):
            raise FlightError("Refusing a non-flight Store write")
        url = f"{RESOURCE}/v1.0/my/applications/{PRODUCT}{path}"
        body = json.dumps(payload).encode() if payload is not None else None
        request = Request(url, body, {"Content-Type": "application/json"}, method=method)
        request.add_unredirected_header("Authorization", "Bearer " + self.token())
        operation = re.sub(rf"{GUID.pattern}|[0-9]+", "<id>", path, flags=re.I)
        return send(request, f"Store {method} {operation or 'product'}", empty_list=path == "/listflights")


def upload_package(url, package):
    parts = urlsplit(url)
    if (parts.scheme != "https" or not re.fullmatch(r"[a-z0-9]{3,24}\.blob\.core\.windows\.net", parts.netloc)
            or not parse_qs(parts.query).get("sig") or parts.fragment):
        raise FlightError("Invalid Azure Blob upload URL")
    with tempfile.TemporaryFile() as stream:
        with zipfile.ZipFile(stream, "w") as archive:
            archive.write(package, package.name)
        headers = {"x-ms-blob-type": "BlockBlob", "x-ms-version": "2021-12-02",
                   "Content-Type": "application/zip", "Content-Length": str(stream.tell())}
        stream.seek(0)
        send(Request(url, stream, headers, method="PUT"), "Azure package upload", upload=True)


def version(value):
    if not re.fullmatch(r"[0-9]{1,5}(?:\.[0-9]{1,5}){3}", value):
        raise FlightError("Missing or invalid Store package version")
    fields = tuple(map(int, value.split(".")))
    if fields[0] == 0 or max(fields) > 65535:
        raise FlightError("Invalid Store package version")
    return fields[:3]  # Microsoft controls the revision field.


def submission_id(data):
    identifier = data["id"]
    if not re.fullmatch(r"[0-9]+", identifier):
        raise FlightError("Invalid Store submission ID")
    return identifier


def check_product(store, package):
    with zipfile.ZipFile(package) as archive:
        identity = ET.fromstring(archive.read("AppxManifest.xml")).find("{*}Identity")
    number = identity.get("Version", "")
    candidate = version(number)
    if (not number.endswith(".0") or package.name != f"BoostSSH-{number}-x64.msix"
            or identity.get("ProcessorArchitecture") != "x64"):
        raise FlightError("Expected a production x64 MSIX matching the manifest version")
    app = store.call("GET", "")
    if (app["id"] != PRODUCT or not app["packageIdentityName"] or not app["publisherName"]
            or app["packageIdentityName"] != identity.get("Name")
            or app["publisherName"] != identity.get("Publisher")
            or not app.get("lastPublishedApplicationSubmission")):
        raise FlightError("MSIX identity does not match the published BoostSSH product")
    published = submission_id(app["lastPublishedApplicationSubmission"])
    base = store.call("GET", f"/submissions/{published}")
    if (base["id"] != published or base["status"] != "Published" or not base["applicationPackages"]
            or candidate <= max(version(item["version"]) for item in base["applicationPackages"])):
        raise FlightError("Expected a version newer than the published base package")
    return candidate, base.get("notesForCertification")


def check_flight(flight, name, group):
    # Store API visibility is discoverability. Only the flight's groupIds pin its audience.
    if (flight["friendlyName"] != name or flight["groupIds"] != [group]
            or not GUID.fullmatch(flight["flightId"])):
        raise FlightError("Expected exactly the configured internal flight and tester group")
    return flight["flightId"]


def find_flight(store, name, group):
    result = store.call("GET", "/listflights")
    flights = result["value"]
    if result.get("@nextLink") or result["totalCount"] != len(flights):
        raise FlightError("Incomplete flight list. Refusing to create a duplicate")
    matches = [item for item in flights if item["friendlyName"].strip().casefold() == name.casefold()]
    if len(matches) > 1:
        raise FlightError("Ambiguous internal flight name")
    if matches:
        flight = matches[0]
    else:
        flight = store.call("POST", "/flights", {"friendlyName": name, "groupIds": [group]})
    return check_flight(flight, name, group)


def active_packages(data):
    return [item for item in data["flightPackages"] if item["fileStatus"] != "PendingDelete"]


def check_delivery(data):
    options = data["packageDeliveryOptions"]
    if (data["targetPublishMode"] != "Immediate" or options["isMandatoryUpdate"] is not False
            or options["packageRollout"]["isPackageRollout"] is not False):
        raise FlightError("Expected automatic delivery to the entire internal flight after certification")


def wait_for_commit(store, path, status):
    # A successful commit request starts ingestion asynchronously. Catch commit failures.
    for attempt in range(12):
        if status != "CommitStarted":
            break
        time.sleep(min(60, 5 * 2**attempt))
        status = store.call("GET", path + "/status")["status"]
    if status not in ACCEPTED:
        raise FlightError("Microsoft Store did not confirm flight ingestion. Check Partner Center")


def submit(store, package, name, group):
    candidate, notes = check_product(store, package)
    print("Verified the published product and candidate version.", flush=True)
    flight_id = find_flight(store, name, group)
    path = f"/flights/{flight_id}"
    submissions = path + "/submissions"

    def current():
        flight = store.call("GET", path)
        if check_flight(flight, name, group) != flight_id:
            raise FlightError("Internal Store flight changed")
        return flight

    def read(reference):
        sid = submission_id(reference)
        data = store.call("GET", f"{submissions}/{sid}")
        if data["id"] != sid or data["flightId"] != flight_id:
            raise FlightError("Unexpected Store flight submission")
        return data

    # A flight can have only one pending submission. Never replace someone else's work.
    deadline = time.monotonic() + 5 * 60 * 60
    delay = 30
    flight = current()
    print("Verified the internal flight and its single tester group.", flush=True)
    bootstrap = None
    while flight.get("pendingFlightSubmission") is not None:
        pending = read(flight["pendingFlightSubmission"])
        # Partner Center can expose an empty initial draft for a new flight.
        # Add our first package there; never overwrite a package-bearing draft.
        if (flight.get("lastPublishedFlightSubmission") is None
                and pending["status"] == "PendingCommit" and not pending["flightPackages"]):
            bootstrap = pending
            print("Using the empty initial internal flight draft.", flush=True)
            break
        if pending["status"] not in ACCEPTED | {"CommitStarted"}:
            raise FlightError("An unfinished or failed submission needs attention in Partner Center")
        check_delivery(pending)
        if [item["fileName"] for item in active_packages(pending)] == [package.name]:
            wait_for_commit(store, f"{submissions}/{pending['id']}", pending["status"])
            print("This package is already submitted to the internal flight.")
            return
        if time.monotonic() + delay > deadline:
            raise FlightError("Timed out waiting for the previous flight to publish. Check Partner Center")
        print("Waiting for the previous internal flight to publish.", flush=True)
        time.sleep(delay)
        delay = min(300, 2 * delay)
        flight = current()

    previous = flight.get("lastPublishedFlightSubmission")
    if previous is not None:
        published = read(previous)
        active = active_packages(published)
        if published["status"] != "Published" or len(active) != 1:
            raise FlightError("Expected one published x64 package in the internal flight")
        latest = version(active[0]["version"])
        if candidate == latest and active[0]["fileName"] == package.name:
            check_delivery(published)
            print("This package is already published to the internal flight.")
            return
        if candidate <= latest:
            raise FlightError("Refusing to reuse or downgrade a published flight version")

    draft = bootstrap if bootstrap is not None else store.call("POST", submissions)
    print("Prepared an internal flight draft.", flush=True)
    sid = submission_id(draft)
    if (draft["flightId"] != flight_id or draft["status"] != "PendingCommit"
            or previous is not None and sid == previous["id"]):
        raise FlightError("Expected a new pending internal flight submission")
    packages = draft["flightPackages"] or []
    if (len(packages) > 1 or any(item.get("architecture", "x64").lower() != "x64" or
                               version(item["version"]) >= candidate for item in packages)):
        raise FlightError("Refusing to replace unexpected flight packages")
    updates = [dict(item, fileStatus="PendingDelete") for item in packages]
    updates.append({"fileName": package.name, "fileStatus": "PendingUpload",
                    "minimumDirectXVersion": "None", "minimumSystemRam": "None"})
    payload = {
        "flightPackages": updates,
        "notesForCertification": draft.get("notesForCertification") or notes or "",
        "targetPublishMode": "Immediate",
        "packageDeliveryOptions": {"isMandatoryUpdate": False, "packageRollout": {"isPackageRollout": False}},
    }
    draft_path = f"{submissions}/{sid}"
    store.call("PUT", draft_path, payload)
    upload_package(draft["fileUploadUrl"], package)
    print("Uploaded the package. Verifying the draft before commit.", flush=True)

    # Re-read the exact draft before committing. Never publish by "latest" or by app ID.
    updated = read(draft)
    check_delivery(updated)
    active = active_packages(updated)
    if (updated["status"] != "PendingCommit" or len(active) != 1
            or active[0]["fileName"] != package.name or active[0]["fileStatus"] != "PendingUpload"
            or updated.get("statusDetails", {}).get("errors")):
        raise FlightError("Could not verify the uploaded flight draft")
    pending = current().get("pendingFlightSubmission")
    if not pending or pending["id"] != sid:
        raise FlightError("Internal flight draft changed before commit")
    result = store.call("POST", draft_path + "/commit")
    print("Requested commit. Checking Microsoft Store ingestion.", flush=True)
    wait_for_commit(store, draft_path, result["status"])
    print("Store accepted the internal flight submission for automatic delivery after certification.")


def main():
    env = os.environ
    name, group = env.get("FLIGHT_NAME", ""), env.get("GROUP_ID", "")
    if (env.get("PRODUCT_ID") != PRODUCT or not env.get("MSIX_PATH") or not name or name != name.strip()
            or not (re.fullmatch(r"[0-9]+", group) or GUID.fullmatch(group))):
        raise FlightError("Invalid Microsoft Store product, flight, group or MSIX configuration")
    store = Store(env.get("TENANT", ""), env.get("CLIENT", ""))
    submit(store, Path(env["MSIX_PATH"]), name, group)


if __name__ == "__main__":
    try:
        main()
    except FlightError as error:
        raise SystemExit(str(error)) from None
    except Exception as error:
        # Never include Store metadata, review notes, signed URLs or credentials in CI logs.
        import traceback
        frames = [f.lineno for f in traceback.extract_tb(error.__traceback__) if f.filename == __file__]
        line = frames[-1] if frames else "unknown"
        raise SystemExit(f"Could not verify the MSIX, GitHub OIDC or Store response "
                         f"({type(error).__name__} at store_flight.py:{line}). Check Partner Center.") from None
