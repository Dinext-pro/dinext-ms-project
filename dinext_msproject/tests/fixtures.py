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
    return frappe.get_doc({
        "doctype": "Project",
        "project_name": f"MS Project test {uuid4()}",
        "company": company.name,
    }).insert()
