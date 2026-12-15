"""Keep original MPP bytes in private, independently allocated File attachments."""

import re
from os import fsync
from pathlib import Path
from urllib.parse import unquote
from uuid import uuid4

import frappe
from frappe import _
from frappe.core.doctype.file.file import has_permission as has_file_permission
from frappe.utils import call_hook_method, get_files_path

from dinext_msproject.exchange import ExchangeError

_PRIVATE_URL = "/private/files/"
_STORED_NAME = re.compile(r"[^/\\]{1,40}-mpp-source-[0-9a-f]{32}\.mpp")
_STAGED_SOURCE = object()


def stage(project_id: str, original_name: str, content: bytes):
    stem = re.sub(r"[/\\%?#]", "_", original_name[:-4]).strip()[:40]
    name = f"{stem or 'Project'}-mpp-source-{uuid4().hex}.mpp"
    path = Path(get_files_path(name, is_private=True)).absolute()
    call_hook_method("before_write_file", file_size=len(content))
    try:
        with path.open("xb") as output:
            frappe.db.after_rollback.add(lambda: path.unlink(missing_ok=True))
            output.write(content)
            output.flush()
            fsync(output.fileno())
    except OSError as error:
        raise ExchangeError("source_attachment_failed", 422) from error
    attachment = frappe.get_doc({
        "doctype": "File", "file_name": name, "file_url": f"{_PRIVATE_URL}{name}",
        "file_size": len(content), "is_private": 1, "attached_to_doctype": "Project", "attached_to_name": project_id,
    })
    # Keep native File validations and hooks. This blob has its own URL and no native deduplication hash.
    attachment.flags.copy_from_existing_file = True
    attachment.flags.staged_mpp_source = _STAGED_SOURCE
    return attachment


def _source_path(file) -> Path | None:
    url = unquote(file.file_url or "")
    name = url.removeprefix(_PRIVATE_URL)
    if url.startswith(_PRIVATE_URL) and _STORED_NAME.fullmatch(name):
        return Path(get_files_path(name, is_private=True)).absolute()
    return None


def keep_source_private(file, _method=None):
    previous = file.get_doc_before_save()
    if previous is not None and _source_path(previous) is not None:
        if not file.is_private or file.content_hash or file.file_url != previous.file_url:
            raise frappe.PermissionError(_("An original Project attachment must retain its private file URL."))


def validate_source_alias(file, _method=None):
    if file.flags.staged_mpp_source is _STAGED_SOURCE:
        return
    if not file.is_new() and not file.has_value_changed("file_url"):
        return
    path = _source_path(file)
    if path is not None:
        if not file.is_new() or not file.is_private or file.content_hash:
            raise frappe.PermissionError(_("An original Project attachment must retain its private file URL."))
        # Hold an existing reference until this alias is saved.
        reference = frappe.db.get_value("File", {"file_url": file.file_url}, "name", for_update=True)
        if not reference or not path.is_file():
            raise frappe.DoesNotExistError(_("The original Project attachment no longer exists."))
        if not has_file_permission(frappe.get_doc("File", reference), "read"):
            raise frappe.PermissionError(_("You do not have permission to access this file"))


def discard_unlinked_source(file, _method=None):
    path = _source_path(file)
    if path is None:
        return
    url = file.file_url

    def discard():
        if not frappe.db.exists("File", {"file_url": url}):
            try:
                path.unlink(missing_ok=True)
            except OSError:
                frappe.logger("dinext_msproject").exception("Could not remove the unlinked Project source file %s", url)

    frappe.db.after_commit.add(discard)
