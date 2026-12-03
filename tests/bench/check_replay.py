"""Exercise the exchange API from two transactions on a disposable bench site."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from copy import deepcopy
from pathlib import Path
from threading import Event
from uuid import uuid4

import frappe

from dinext_msproject.api.v1 import apply_batch, snapshot
from dinext_msproject.tests.fixtures import make_project


def connect(site: str, sites_path: Path) -> None:
    frappe.init(site=site, sites_path=str(sites_path))
    if not frappe.conf.get("allow_tests"):
        raise RuntimeError("Use a disposable bench site with allow_tests enabled.")
    frappe.connect()
    frappe.set_user("Administrator")


def retry_from_earlier_snapshot(
    site: str, sites_path: Path, project: str, task: str, batch: dict, read: Event, committed: Event
) -> dict:
    connect(site, sites_path)
    try:
        assert frappe.db.get_value("Task", task, "subject") == "Before"
        read.set()
        if not committed.wait(30):
            raise TimeoutError("First transaction did not commit.")
        return apply_batch(project, batch)
    finally:
        frappe.db.rollback()
        frappe.destroy()


def change(current, task, title):
    return {
        "schemaVersion": 1,
        "batchId": str(uuid4()),
        "baseRevision": current["revision"],
        "operations": [{
            "taskId": task.name,
            "opId": str(uuid4()),
            "expectedVersion": next(row["version"] for row in current["tasks"] if row["taskId"] == task.name),
            "title": title,
        }],
    }


def overlap(site, sites_path, project, task, first_batch, second_batch):
    read, committed = Event(), Event()
    with ThreadPoolExecutor(1) as executor:
        retry = executor.submit(
            retry_from_earlier_snapshot, site, sites_path, project.name, task.name, second_batch, read, committed
        )
        try:
            if not read.wait(15):
                raise TimeoutError("Second connection did not establish its snapshot.")
            first = apply_batch(project.name, first_batch)
            assert first.get("applied") == 1, first
            frappe.db.commit()
        finally:
            committed.set()
        return first, retry.result(timeout=40)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--site", required=True)
    parser.add_argument("--sites-path", type=Path, default=Path.cwd())
    args = parser.parse_args()
    sites_path = args.sites_path.resolve()
    connect(args.site, sites_path)
    try:
        project = make_project()
        task = frappe.get_doc({"doctype": "Task", "project": project.name, "subject": "Before"}).insert()
        before = snapshot(project.name)
        frappe.db.commit()
        batch = change(before, task, "After")
        first, second = overlap(args.site, sites_path, project, task, batch, deepcopy(batch))
        assert first == second, (first, second)
        assert frappe.db.get_value("Task", task.name, "subject") == "After"
        print("Concurrent replay recovered the same receipt.")

        task.reload()
        task.subject = "Before"
        task.save()
        other = frappe.get_doc({"doctype": "Task", "project": project.name, "subject": "Other"}).insert()
        base = snapshot(project.name)
        frappe.db.commit()
        first, conflict = overlap(
            args.site, sites_path, project, task, change(base, task, "After"), change(base, other, "Other edit")
        )
        assert conflict == {"code": "stale_revision"}, (first, conflict)
        assert frappe.db.get_value("Task", other.name, "subject") == "Other"
        assert first["revision"] == snapshot(project.name)["revision"]
        print("Concurrent different batch was checked against the committed revision.")
    finally:
        frappe.destroy()


if __name__ == "__main__":
    main()
