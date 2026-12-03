"""Task field capabilities of the current site and user."""

import frappe
from frappe.model import get_permitted_fields

from dinext_msproject.profiles import TaskField

_TYPES = {
    "Data": "text", "Select": "text", "Link": "code", "Check": "flag",
    "Int": "number", "Float": "number", "Date": "date",
}


def task_fields() -> dict[str, TaskField]:
    readable = set(get_permitted_fields("Task", permission_type="read"))
    writable = set(get_permitted_fields("Task", permission_type="write"))
    return {
        field.fieldname: TaskField(
            kind=_TYPES[field.fieldtype],
            can_write=field.fieldname in writable and not field.read_only,
            external=field.fieldname == "subject" and not field.hidden,
        )
        for field in frappe.get_meta("Task").fields
        if field.fieldname in readable and field.fieldtype in _TYPES
    }
