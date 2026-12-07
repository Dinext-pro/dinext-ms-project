"""Task field capabilities of the current site and user."""

from collections import Counter

import frappe
from frappe.model import get_permitted_fields

from dinext_msproject.exchange import ExchangeError, _digest, _valid_line
from dinext_msproject.profiles import CatalogBinding, TaskField
from dinext_msproject.rules import CatalogSnapshot, catalog_lookup, evaluate_rules

_TYPES = {
    "Data": "text", "Select": "text", "Link": "code", "Check": "flag",
    "Int": "number", "Float": "number", "Date": "date",
}
_CATALOG_LIMIT = 5000


def task_fields() -> dict[str, TaskField]:
    readable = set(get_permitted_fields("Task", permission_type="read"))
    writable = set(get_permitted_fields("Task", permission_type="write"))
    return {
        field.fieldname: TaskField(
            kind=_TYPES[field.fieldtype],
            can_write=field.fieldname in writable and not field.read_only,
            external=field.fieldname == "subject" and not field.hidden,
            link_to=field.options if field.fieldtype == "Link" else None,
        )
        for field in frappe.get_meta("Task").fields
        if field.fieldname in readable and field.fieldtype in _TYPES
    }


def catalog_code_fields(doctype: str) -> list[str]:
    try:
        meta = frappe.get_meta(doctype)
        if meta.istable or meta.issingle or meta.get("is_virtual") or not frappe.has_permission(doctype, "read"):
            return []
        readable = set(get_permitted_fields(doctype, permission_type="read"))
    except (frappe.DoesNotExistError, frappe.PermissionError):
        frappe.clear_last_message()
        return []
    return (["name"] if "name" in readable else []) + [
        field.fieldname for field in meta.fields
        if field.fieldname in readable and field.fieldtype in ("Data", "Select") and field.unique and not field.hidden
    ]


def catalog_snapshot(binding: CatalogBinding) -> CatalogSnapshot:
    doctype, code_field = binding["doctype"], binding["codeField"]
    if code_field not in catalog_code_fields(doctype):
        raise ExchangeError("catalog_binding_unavailable", 422)
    fields = ["name"] if code_field == "name" else ["name", code_field]
    meta = frappe.get_meta(doctype)
    filters = {}
    for fieldname, active_value in (("enabled", 1), ("disabled", 0)):
        activity = meta.get_field(fieldname)
        if activity and activity.fieldtype == "Check":
            filters[fieldname] = active_value
    try:
        rows = frappe.get_list(
            doctype, fields=fields, filters=filters, order_by="name asc", page_length=_CATALOG_LIMIT + 1,
        )
    except frappe.PermissionError as error:
        frappe.clear_last_message()
        raise ExchangeError("catalog_binding_unavailable", 422) from error
    if len(rows) > _CATALOG_LIMIT:
        raise ExchangeError("catalog_too_large", 422)
    entries = []
    codes = set()
    for row in rows:
        # Catalog listing and direct document access both limit the offline snapshot.
        if not frappe.has_permission(doctype, "read", doc=row.name):
            continue
        code = row.get(code_field)
        if code in (None, ""):
            continue
        if not _valid_line(row.name) or not _valid_line(code):
            raise ExchangeError("invalid_catalog_value", 422)
        if code in codes:
            raise ExchangeError("catalog_ambiguous", 422)
        codes.add(code)
        entries.append({"id": row.name, "code": code})
    return {"version": _digest(entries), "entries": entries}


def sample_checks(
    project_id: str, profile: dict, fields: dict[str, TaskField], catalogs: dict[str, CatalogSnapshot],
) -> list[dict]:
    """Evaluate a project's readable sample without putting field values in the review history."""
    mappings = profile["mappings"]
    checked = sorted({item["source"]["field"] for item in mappings})
    try:
        rows = frappe.get_list("Task", filters={"project": project_id}, fields=checked,
                               page_length=_CATALOG_LIMIT + 1)
    except frappe.PermissionError as error:
        frappe.clear_last_message()
        raise ExchangeError("sample_fields_unavailable", 403) from error
    if len(rows) > _CATALOG_LIMIT:
        raise ExchangeError("project_too_large", 422)
    diagnostics = Counter()
    for row in rows:
        values = {}
        for item in mappings:
            field = item["source"]["field"]
            key = item["key"]
            value = row.get(field)
            if fields[field].kind == "flag" and value is not None:
                value = bool(value)
            transform = item.get("transform")
            if transform:
                try:
                    value = catalog_lookup(catalogs[transform["catalog"]]["entries"], value, import_to_dinext=False)
                except ExchangeError as error:
                    diagnostics[key, "", error.code, "block"] += 1
                    continue
            values[key] = value
        for issue in evaluate_rules(profile.get("rules", []), values, online=True):
            diagnostics[issue["field"], issue["id"], issue["code"], issue["severity"]] += 1
    return [{"key": key, "ruleId": rule_id, "code": code, "severity": severity, "taskCount": count}
            for (key, rule_id, code, severity), count in sorted(diagnostics.items())]
