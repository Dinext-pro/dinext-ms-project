"""Exercise the exchange API from two transactions on a disposable bench site."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from copy import deepcopy
from pathlib import Path
from threading import Barrier, Event
from uuid import uuid4

import frappe

from dinext_msproject.api import profiles
from dinext_msproject.api.v1 import apply_batch, snapshot
from dinext_msproject.profile_service import ACTIVATION, VERSION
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


def publish_concurrently(site, sites_path, pair):
    both_read = Barrier(2, timeout=20)

    def publish(profile_id, request_id):
        connect(site, sites_path)
        try:
            review = profiles.preview(profile_id)
            assert not review["issues"], review
            both_read.wait()
            result = profiles.publish(profile_id, request_id, review["previewToken"], review["activeRevision"])
            frappe.db.commit()
            return result, review
        finally:
            frappe.destroy()

    with ThreadPoolExecutor(2) as executor:
        jobs = [executor.submit(publish, *request) for request in pair]
        return [job.result(timeout=45) for job in jobs]


def test_profile_publication(site, sites_path):
    kind = frappe.get_doc({"doctype": "Project Type", "project_type": f"Concurrency {uuid4().hex}"}).insert()

    def new_profile(default=False):
        profile_id = uuid4().hex
        created = profiles.save_draft(profile_id, {
            "label": "Test profile", "projectType": kind.name, "isDefault": default,
            "profile": {"schemaVersion": 1, "template": {"id": "internal-export", "version": 1}, "mappings": []},
        })
        assert created.get("profileId") == profile_id, created
        return profile_id

    def history_count(profile_id):
        return tuple(frappe.db.count(doctype, {"profile_id": profile_id}) for doctype in (VERSION, ACTIVATION))

    for replay in (True, False):
        profile_id = new_profile()
        first_request = str(uuid4())
        second_request = first_request if replay else str(uuid4())
        frappe.db.commit()
        attempts = [(profile_id, first_request), (profile_id, second_request)]
        results = publish_concurrently(site, sites_path, attempts)
        responses = [result for result, _ in results]
        if replay:
            assert responses[0] == responses[1] and responses[0].get("profileVersion") == 1, responses
        else:
            assert sum(reply.get("profileVersion") == 1 for reply in responses) == 1, responses
            assert {"code": "active_profile_changed"} in responses, responses
        assert history_count(profile_id) == (1, 1), responses
        frappe.db.commit()
    print("Concurrent profile publishes produced one version, one event and an identical replay.")

    candidates = [new_profile(default=True), new_profile(default=True)]
    frappe.db.commit()
    attempts = [(profile_id, str(uuid4())) for profile_id in candidates]
    results = publish_concurrently(site, sites_path, attempts)
    assert sum(result.get("profileVersion") == 1 for result, _ in results) == 1, results
    for (profile_id, request_id), (result, review) in zip(attempts, results, strict=True):
        if result.get("profileVersion") == 1:
            assert history_count(profile_id) == (1, 1), result
        else:
            assert history_count(profile_id) == (0, 0), result
            if result.get("code") == "profile_busy":
                result = profiles.publish(profile_id, request_id, review["previewToken"], review["activeRevision"])
            assert result == {"code": "default_exists"}, result
    print("Two concurrent profiles could not claim the same default scope.")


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
        test_profile_publication(args.site, sites_path)
    finally:
        frappe.destroy()


if __name__ == "__main__":
    main()
