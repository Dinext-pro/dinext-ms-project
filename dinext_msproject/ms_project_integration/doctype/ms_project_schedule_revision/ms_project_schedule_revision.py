import frappe
from frappe.model.document import Document


class MSProjectScheduleRevision(Document):
    def validate(self):
        if not self.is_new():
            frappe.throw("An MS Project schedule revision is immutable.", frappe.ValidationError)
