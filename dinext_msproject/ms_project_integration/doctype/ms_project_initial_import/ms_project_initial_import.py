from frappe.model.document import Document


class MSProjectInitialImport(Document):
    def autoname(self):
        self.name = self.project
