"""Deliver the published Microsoft Project add-in to a signed-in Dinext user."""

import hashlib
import hmac
import json
import re
from pathlib import Path

import frappe
from werkzeug.wrappers import Response


@frappe.whitelist(methods=["GET"])
def download() -> Response:
    directory = Path(frappe.get_site_path("private", "dinext_msproject", "add-in"))
    headers = {"Cache-Control": "private, no-store", "X-Content-Type-Options": "nosniff"}
    try:
        release = json.loads((directory / "release.json").read_text(encoding="utf-8"))
        if not isinstance(release, dict):
            return Response(status=404, headers=headers)

        version = release.get("version")
        digest = release.get("sha256")
        if (not isinstance(version, str) or not re.fullmatch(r"[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,5}", version)
                or not isinstance(digest, str) or not re.fullmatch("[0-9a-f]{64}", digest)):
            return Response(status=404, headers=headers)

        filename = f"Dinext-Project-AddIn-{version}.exe"
        content = (directory / filename).read_bytes()
    except (OSError, ValueError):
        return Response(status=404, headers=headers)

    if not hmac.compare_digest(hashlib.sha256(content).hexdigest(), digest):
        return Response(status=404, headers=headers)

    headers["Content-Disposition"] = f'attachment; filename="{filename}"'
    return Response(content, mimetype="application/octet-stream", headers=headers)
