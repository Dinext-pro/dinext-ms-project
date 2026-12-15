"""Keep profile transactions behind the profile API, including for Administrator."""

import frappe
from frappe.model.document import Document


class ProfileDocument(Document):
    def validate(self):
        if not frappe.flags.msproject_profile_write or (self.doctype != "MS Project Profile" and not self.is_new()):
            frappe.throw(frappe._("Use the MS Project Profiles page to change profiles."), frappe.PermissionError)

    def on_trash(self):
        frappe.throw(frappe._("MS Project profiles and their history are retained."), frappe.PermissionError)


def save_profile_document(document: ProfileDocument) -> None:
    previous = frappe.flags.msproject_profile_write
    frappe.flags.msproject_profile_write = True
    try:
        document.save(ignore_permissions=True)
    finally:
        frappe.flags.msproject_profile_write = previous
