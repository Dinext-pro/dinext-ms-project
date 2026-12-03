from uuid import uuid4

import frappe


def make_project():
    if not frappe.db.exists("Warehouse Type", "Transit"):
        frappe.get_doc({"doctype": "Warehouse Type", "name": "Transit"}).insert()
    code = uuid4().hex[:5].upper()
    company = frappe.get_doc({
        "doctype": "Company",
        "company_name": f"MS Project test {code}",
        "abbr": code,
        "country": "United States",
        "default_currency": "USD",
        "chart_of_accounts": "Standard",
    }).insert()
    project_name = f"MS Project test {uuid4()}"
    project = frappe.get_doc({
        "doctype": "Project",
        "name": project_name,
        "project_name": project_name,
        "company": company.name,
    })
    if project.meta.get_field("project_type").reqd:
        project.project_type = frappe.get_doc({
            "doctype": "Project Type", "project_type": f"MS Project test {code}",
        }).insert().name
    payment_scheme = project.meta.get_field("custom_payment_scheme")
    if payment_scheme and payment_scheme.reqd:
        project.custom_payment_scheme = frappe.get_doc({
            "doctype": "Project Payment Scheme", "payment_scheme": f"MS Project test {code}",
        }).insert().name
    return project.insert()
