"""Provision the native Project journal as a first-party Frappe OAuth client."""

import re

import frappe
from frappe.oauth import get_url_delimiter
from frappe.utils import get_datetime, now_datetime

from dinext_msproject.api.v1 import _error
from dinext_msproject.exchange import ExchangeError

CLIENT_ID = "dinext-msproject-journal"
CALLBACK_URI = "http://127.0.0.1:57241/dinext-project/oauth"
SCOPE = "ms-project-journal"
_CLIENT_FIELDS = {
    "app_name": "Dinext for Microsoft Project",
    "scopes": SCOPE,
    "redirect_uris": CALLBACK_URI,
    "default_redirect_uri": CALLBACK_URI,
    "grant_type": "Authorization Code",
    "response_type": "Code",
}
_TOKEN_FIELDS = ("client", "user", "status", "expiration_time", "scopes")
_PATH_PREFIX = "/api/method/dinext_msproject.api."
_JOURNAL_METHODS = frozenset({
    "journal_oauth.account",
    "v1.snapshot",
    "profiles.resolve",
    "managed.bind",
    "managed.plan_snapshot",
    "managed.identity",
    "managed.apply_batch",
    "managed.receipt",
    "working_mpp.resolve",
    "working_mpp.reference",
    "managed_creation.preview_task_creation",
    "managed_creation.apply_task_creation",
    "managed_structure.preview_task_deletion",
    "managed_structure.apply_task_deletion",
    "managed_duration.apply_duration",
    "managed_move.preview_task_move",
    "managed_move.apply_task_move",
    "managed_duration_conflict.preview",
    "managed_duration_conflict.prepare",
    "managed_duration_conflict.status",
    "managed_assignment.assignment_options",
    "managed_assignment.assignment_conflict",
    "managed_assignment.apply_assignment",
    "assignment_capacity.daily_warning",
})


def ensure_client() -> None:
    """Register the product once when the app is installed or updated."""
    if not frappe.db.exists("OAuth Client", CLIENT_ID):
        client = frappe.get_doc({"doctype": "OAuth Client", **_CLIENT_FIELDS})
        client.insert(ignore_permissions=True, set_name=CLIENT_ID)


def _client_configured() -> bool:
    fields = ("scopes", "default_redirect_uri", "redirect_uris", "grant_type", "response_type")
    client = frappe.db.get_value("OAuth Client", CLIENT_ID, fields, as_dict=True)
    return bool(client and all(client[field] == _CLIENT_FIELDS[field] for field in fields))


@frappe.whitelist(allow_guest=True, methods=["GET"])
def configuration() -> dict[str, str]:
    """Expose the public OAuth parameters before browser sign-in."""
    if not _client_configured():
        return _error(ExchangeError("journal_oauth_unconfigured", 409))
    return {"clientId": CLIENT_ID, "redirectUri": CALLBACK_URI, "scope": SCOPE}


def require_pkce_on_code(code, method=None) -> None:
    if code.client != CLIENT_ID:
        return
    if (code.code_challenge_method != "s256"
            or not re.fullmatch(r"[A-Za-z0-9_-]{43}", code.code_challenge or "")
            or code.redirect_uri_bound_to_authorization_code != CALLBACK_URI):
        frappe.throw(frappe._("Project sign-in requires an S256 code challenge and the Project callback."))


def rotate_refresh_grant(replacement, method=None) -> None:
    request = getattr(frappe.local, "request", None)
    if request is None or request.method != "POST" or frappe.form_dict.get("grant_type") != "refresh_token":
        return

    refresh = frappe.form_dict.get("refresh_token")
    is_journal = replacement.client == CLIENT_ID
    previous = frappe.db.get_value(
        "OAuth Bearer Token", {"refresh_token": refresh}, ("name", "client", "user", "status", "scopes"),
        as_dict=True, for_update=is_journal,
    ) if isinstance(refresh, str) and refresh else None
    if not is_journal:
        if previous and previous.client == CLIENT_ID:
            raise frappe.AuthenticationError
        return

    if (not previous or previous.client != CLIENT_ID or previous.user != replacement.user
            or previous.status != "Active" or previous.scopes != SCOPE or replacement.scopes != SCOPE
            or not replacement.refresh_token or replacement.refresh_token == refresh):
        raise frappe.AuthenticationError

    # Frappe commits after inserting the replacement. Keep both writes in that transaction.
    frappe.db.set_value("OAuth Bearer Token", previous.name, "status", "Revoked")


def _request_bearer():
    header = frappe.get_request_header("Authorization", "").split()
    if len(header) != 2 or header[0].lower() != "bearer":
        return None
    return frappe.db.get_value("OAuth Bearer Token", header[1], _TOKEN_FIELDS, as_dict=True)


def _valid_journal_bearer(token) -> bool:
    return bool(
        token and token.client == CLIENT_ID and token.status == "Active"
        and token.user not in (None, "", "Guest") and token.user == frappe.session.user
        and token.expiration_time and get_datetime(token.expiration_time) > now_datetime()
        and set((token.scopes or "").split(get_url_delimiter())) == {SCOPE}
        and frappe.db.get_value("User", token.user, "enabled") and _client_configured()
    )


@frappe.whitelist(methods=["GET"])
def account() -> dict[str, str]:
    """Confirm the signed-in account before the add-in opens a journal."""
    if not _valid_journal_bearer(_request_bearer()):
        return _error(ExchangeError("journal_oauth_required", 401))
    return {"siteId": frappe.local.site, "userId": frappe.session.user}


def limit_journal_bearer() -> None:
    """Keep the Project OAuth grant within the journal endpoints."""
    token = _request_bearer()
    if not token or token.client != CLIENT_ID:
        return
    if not _valid_journal_bearer(token):
        raise frappe.AuthenticationError
    path = frappe.request.path
    if (not path.startswith(_PATH_PREFIX) or path[len(_PATH_PREFIX):] not in _JOURNAL_METHODS
            or "cmd" in frappe.form_dict):
        raise frappe.PermissionError
