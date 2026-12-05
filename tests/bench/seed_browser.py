"""Create a disposable Project form, browser account and private exchange receipt."""

import argparse
import json
import os
from pathlib import Path
from uuid import uuid4

import frappe

from dinext_msproject.api.v1 import apply_batch, snapshot
from dinext_msproject.exchange import _digest
from dinext_msproject.tests.fixtures import make_project


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--site", required=True)
    arguments = parser.parse_args()
    frappe.init(site=arguments.site, sites_path=str(Path.cwd()))
    if not frappe.conf.allow_tests:
        raise RuntimeError("Use a disposable bench site with allow_tests enabled.")
    frappe.connect()
    frappe.set_user("Administrator")
    try:
        for app in ("frappe", "erpnext"):
            name = frappe.db.get_value("Installed Application", {"app_name": app})
            frappe.db.set_value("Installed Application", name, "is_setup_complete", 1)
        frappe.get_doc({
            "doctype": "Custom Field", "dt": "Task", "fieldname": "custom_msp_work_zone",
            "label": "MS Project Work Zone", "fieldtype": "Data", "insert_after": "subject",
        }).insert()
        project = make_project()
        task = frappe.get_doc({"doctype": "Task", "project": project.name, "subject": "Before exchange"}).insert()
        user = frappe.get_doc({
            "doctype": "User",
            "email": "msp-browser@example.test",
            "first_name": "Project Browser",
            "new_password": os.environ["DINEXT_MSP_BROWSER_PASSWORD"],
            "send_welcome_email": 0,
            "language": "en",
            "roles": [{"role": "Projects Manager"}, {"role": "Projects User"}],
        })
        user.insert()
        for name, roles in (
            ("msp-profile-editor", ["MS Project Profile Editor"]),
            ("msp-profile-publisher", ["MS Project Profile Publisher"]),
            ("msp-profile-admin", ["MS Project Profile Editor", "MS Project Profile Publisher"]),
        ):
            frappe.get_doc({
                "doctype": "User", "email": f"{name}@example.test", "first_name": name,
                "new_password": os.environ["DINEXT_MSP_BROWSER_PASSWORD"], "send_welcome_email": 0,
                "language": "en", "roles": [{"role": role} for role in ["Projects User", *roles]],
            }).insert()
        batch_id = str(uuid4())
        base = snapshot(project.name)
        result = apply_batch(project.name, {
            "schemaVersion": 1, "batchId": batch_id, "baseRevision": base["revision"],
            "operations": [{
                "taskId": task.name, "opId": str(uuid4()),
                "expectedVersion": base["tasks"][0]["version"], "title": "After exchange",
            }],
        })
        if result.get("applied") != 1:
            raise RuntimeError("Fixture write did not succeed.")
        receipt = _digest(["Administrator", project.name, batch_id])
        if not frappe.db.exists("MS Project Exchange Receipt", receipt):
            raise RuntimeError("Fixture receipt was not persisted.")
        frappe.db.commit()
        print(json.dumps({"project": project.name, "receipt": receipt}))
    finally:
        frappe.destroy()


if __name__ == "__main__":
    main()
