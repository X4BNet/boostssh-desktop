"""Validate the Google desktop client for portable and Store builds."""

import json
from pathlib import Path
import re


# Match Publish.ps1. Only installed clients in Android's project can share Drive app data.
_CLIENT_ID = re.compile(r"697894035503-[A-Za-z0-9_-]+\.apps\.googleusercontent\.com")
_RESOURCE = b"BoostSSH.GoogleDesktop\0"
_INVALID_CLIENT = "Expected BOOSTSSH_GOOGLE_CLIENT_JSON to contain the BoostSSH Google Desktop OAuth client."


def client_resource(json_text: str) -> bytes:
    """Keep only the two desktop client fields read by Account.ReadClient."""
    try:
        installed = json.loads(json_text)["installed"]
        client_id = installed["client_id"]
        secret = installed["client_secret"]
        if (installed["project_id"] != "boostssh"
                or not isinstance(client_id, str) or not _CLIENT_ID.fullmatch(client_id)
                or not isinstance(secret, str) or not secret.strip()):
            raise ValueError()
    except (KeyError, TypeError, ValueError, RecursionError):
        # Suppress parser exceptions so that bad input cannot appear in build logs.
        raise ValueError(_INVALID_CLIENT) from None
    return json.dumps({"installed": {"client_id": client_id, "client_secret": secret}},
                      separators=(",", ":")).encode("utf-8")


def verify_resource(assembly: Path, payload: bytes | None) -> None:
    """Check both the metadata name and the exact length-prefixed managed resource."""
    data = assembly.read_bytes()
    if (_RESOURCE in data) != (payload is not None) or (
        payload is not None and len(payload).to_bytes(4, "little") + payload not in data
    ):
        raise ValueError("Unexpected Google desktop client packaging in the desktop application.")
