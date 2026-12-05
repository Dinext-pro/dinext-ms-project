"""Synthetic managed-plan tests against the site's native Project permissions."""

import hashlib
import json
import unittest
from datetime import datetime
from unittest.mock import patch
from uuid import uuid4

from dinext_msproject.tests.test_profiles import draft, mapping

try:
    import frappe
    from frappe.tests.utils import FrappeTestCase
except ImportError:
    frappe = None
    FrappeTestCase = unittest.TestCase


def managed_batch(snapshot, updates):
    profile = snapshot["effectiveProfile"]
    base = snapshot["snapshot"]
    versions = {task["taskId"]: task["version"] for task in base["tasks"]}
    return {
        "planId": snapshot["planId"], "siteId": snapshot["siteId"], "userId": snapshot["userId"],
        "schemaVersion": 1, "baseRevision": base["revision"], "batchId": str(uuid4()),
        "profileId": profile["profileId"], "profileVersion": profile["profileVersion"],
        "templateVersion": profile["templateVersion"], "profileHash": profile["profileHash"],
        "rulesVersion": profile["rulesVersion"],
        "catalogVersions": {alias: catalog["version"] for alias, catalog in profile["catalogs"].items()},
        "operations": [{"opId": str(uuid4()), "taskId": task_id, "expectedVersion": versions[task_id], **changes}
                       for task_id, changes in updates.items()],
    }


def deletion_command(intent, preview):
    return {"intent": intent, "creation": preview["deletion"]["creation"],
            "validUntil": preview["validUntil"], "previewToken": preview["previewToken"]}


@unittest.skipUnless(frappe is not None, "requires a Frappe test site")
class TestManagedPlan(FrappeTestCase):
    def setUp(self):
        from dinext_msproject.tests.fixtures import make_project

        frappe.set_user("Administrator")
        self.project = make_project()

    def test_creates_one_binding_without_editing_the_native_project(self):
        from dinext_msproject.api.managed import bind

        modified = frappe.db.get_value("Project", self.project.name, "modified")
        first = bind(self.project.name)
        self.assertEqual(first["projectId"], self.project.name)
        self.assertEqual(bind(self.project.name), first)
        self.assertEqual(bind(self.project.name, first["planId"]), first)
        self.assertEqual(bind(self.project.name, str(uuid4())), {"code": "plan_binding_mismatch"})
        self.assertEqual(frappe.db.count("MS Project Plan Binding", {"project": self.project.name}), 1)
        self.assertEqual(frappe.db.get_value("Project", self.project.name, "modified"), modified)

    def test_does_not_disclose_binding_to_a_guest(self):
        from dinext_msproject.api.managed import bind, identity, plan_snapshot

        binding = bind(self.project.name)
        frappe.set_user("Guest")
        try:
            self.assertEqual(bind(self.project.name), {"code": "forbidden"})
            self.assertEqual(identity(self.project.name, binding["planId"]), {"code": "forbidden"})
            self.assertEqual(plan_snapshot(self.project.name, binding["planId"]), {"code": "forbidden"})
        finally:
            frappe.set_user("Administrator")

    def test_snapshot_needs_a_current_profile_and_the_bound_plan(self):
        from dinext_msproject.api.managed import bind, identity, plan_snapshot

        binding = bind(self.project.name)
        self.assertEqual(plan_snapshot(self.project.name, str(uuid4())), {"code": "plan_binding_mismatch"})
        self.assertEqual(plan_snapshot(self.project.name, binding["planId"], uuid4().hex),
                         {"code": "profile_not_available"})
        self.assertEqual(identity(self.project.name, str(uuid4())), {"code": "plan_binding_mismatch"})
        self.assertEqual(identity(self.project.name, binding["planId"]), {
            **binding, "siteId": frappe.local.site, "userId": frappe.session.user,
        })

    def publish_title_profile(self, profile_id=None, revision=None, only_title=None, *, allow_deletion=None):
        from dinext_msproject.api import profiles

        profile_id = profile_id or uuid4().hex
        profile = draft(mapping("task.title", "subject"))
        if allow_deletion is not None:
            profile["allowTaskDeletion"] = allow_deletion
        if only_title is not None:
            profile["rules"] = [{
                "id": "title-option", "field": "task.title", "operator": "oneOf", "version": 1,
                "severity": "block", "parameters": {"values": [only_title]},
            }]
        saved = profiles.save_draft(profile_id, {
            "label": "Managed title test", "projectType": None, "isDefault": False, "profile": profile,
        }, revision)
        self.assertIn("draftRevision", saved, saved)
        preview = profiles.preview(profile_id)
        self.assertEqual(preview["issues"], [])
        published = profiles.publish(profile_id, str(uuid4()), preview["previewToken"], preview["activeRevision"])
        self.assertIn("profileVersion", published, published)
        return profile_id, saved["draftRevision"]

    def test_snapshot_pins_identity_policy_and_server_time(self):
        from dinext_msproject.api.managed import bind, plan_snapshot

        plan_id = bind(self.project.name)["planId"]
        profile_id, _ = self.publish_title_profile()
        result = plan_snapshot(self.project.name, plan_id, profile_id)
        self.assertEqual((result["siteId"], result["userId"], result["planId"]),
                         (frappe.local.site, "Administrator", plan_id))
        self.assertEqual(result["snapshot"]["projectId"], self.project.name)
        self.assertEqual(result["effectiveProfile"]["profileId"], profile_id)
        self.assertTrue(result["canWriteProject"])
        self.assertEqual(result["editableTaskIds"], [])
        self.assertLess(datetime.fromisoformat(result["serverTime"]), datetime.fromisoformat(result["validUntil"]))

    def test_snapshot_only_lists_tasks_editable_by_the_current_user(self):
        import frappe.share

        from dinext_msproject.api.managed import bind, plan_snapshot

        editable_task = frappe.get_doc({
            "doctype": "Task", "project": self.project.name, "subject": "Editable",
        }).insert()
        read_only_task = frappe.get_doc({
            "doctype": "Task", "project": self.project.name, "subject": "Read only",
        }).insert()
        plan_id = bind(self.project.name)["planId"]
        profile_id, _ = self.publish_title_profile()
        user = frappe.get_doc({
            "doctype": "User",
            "email": f"managed-task-scope-{uuid4().hex}@example.invalid",
            "first_name": "Managed task scope",
            "send_welcome_email": 0,
            "roles": [{"role": "Projects User"}],
        }).insert()
        frappe.get_doc({
            "doctype": "User Permission",
            "user": user.name,
            "allow": "Task",
            "for_value": editable_task.name,
            "apply_to_all_doctypes": 0,
            "applicable_for": "Task",
        }).insert()
        frappe.share.add("Project", self.project.name, user=user.name, read=1, write=1)
        frappe.share.add("Task", editable_task.name, user=user.name, read=1, write=1)
        frappe.share.add("Task", read_only_task.name, user=user.name, read=1)
        frappe.set_user(user.name)
        try:
            result = plan_snapshot(self.project.name, plan_id, profile_id)
            self.assertTrue(result["canWriteProject"])
            self.assertEqual(
                {task["taskId"] for task in result["snapshot"]["tasks"]},
                {editable_task.name, read_only_task.name},
            )
            self.assertEqual(result["editableTaskIds"], [editable_task.name])
        finally:
            frappe.set_user("Administrator")

    def start_title_exchange(self, only_title=None):
        from dinext_msproject.api.managed import bind, plan_snapshot

        task = frappe.get_doc({"doctype": "Task", "project": self.project.name, "subject": "Before"}).insert()
        plan_id = bind(self.project.name)["planId"]
        profile_id, revision = self.publish_title_profile(only_title=only_title)
        result = plan_snapshot(self.project.name, plan_id, profile_id)
        return task.name, managed_batch(result, {task.name: {"title": "After"}}), revision

    def start_deletion(self, *, allow_deletion=True):
        from dinext_msproject.api.managed import bind, plan_snapshot

        task = frappe.get_doc({"doctype": "Task", "project": self.project.name, "subject": "Removable leaf"}).insert()
        plan_id = bind(self.project.name)["planId"]
        profile_id, draft_revision = self.publish_title_profile(allow_deletion=allow_deletion)
        plan = plan_snapshot(self.project.name, plan_id, profile_id)
        return task, {
            "batchId": str(uuid4()), "planId": plan_id, "profileId": profile_id,
            "profileVersion": plan["effectiveProfile"]["profileVersion"],
            "profileHash": plan["effectiveProfile"]["profileHash"], "baseRevision": plan["snapshot"]["revision"],
            "taskId": task.name, "expectedVersion": str(task.modified),
        }, draft_revision

    def test_task_deletion_receipt_survives_expiry_and_reused_task_name(self):
        from dinext_msproject.api import managed_structure
        from dinext_msproject.api.managed import receipt

        task, intent, _ = self.start_deletion()
        project_id = self.project.name
        grant = managed_structure.preview_task_deletion(project_id, intent)
        self.assertIn("previewToken", grant, grant)
        self.assertTrue(frappe.db.exists("Task", task.name))
        self.assertEqual(receipt(project_id, intent["planId"], intent["batchId"]), {"code": "receipt_missing"})

        command = deletion_command(intent, grant)
        frozen = json.dumps(command)
        confirmed = managed_structure.apply_task_deletion(project_id, frozen)
        self.assertEqual(confirmed["deletion"], {
            "taskId": task.name, "creation": str(task.creation), "previousVersion": str(task.modified),
        })
        self.assertEqual((confirmed["batchId"], confirmed["applied"]), (intent["batchId"], 1))
        self.assertEqual(confirmed["requestSha256"], hashlib.sha256(frozen.encode("utf-8")).hexdigest())
        self.assertNotEqual(confirmed["revision"], intent["baseRevision"])
        self.assertFalse(frappe.db.exists("Task", task.name))
        self.assertTrue(frappe.db.exists("Deleted Document", {"deleted_doctype": "Task", "deleted_name": task.name}))

        next_task = frappe.get_doc({
            "doctype": "Task", "project": project_id, "subject": "Next native task",
        }).insert()
        self.assertNotEqual(next_task.name, task.name)
        replacement = frappe.get_doc({
            "doctype": "Task", "project": project_id, "subject": "Replacement generation",
        }).insert(set_name=task.name)
        self.assertEqual(replacement.name, task.name)
        self.assertNotEqual(replacement.creation, task.creation)
        with patch.object(managed_structure, "time", return_value=grant["validUntil"] + 1):
            self.assertEqual(managed_structure.apply_task_deletion(project_id, frozen), confirmed)
        self.assertEqual(receipt(project_id, intent["planId"], intent["batchId"]), confirmed)
        self.assertEqual(managed_structure.apply_task_deletion(
            project_id, json.dumps({**command, "validUntil": grant["validUntil"] + 1}),
        ), {"code": "batch_id_reused"})
        self.assertEqual(frappe.db.get_value("Task", replacement.name, "subject"), "Replacement generation")

    def test_task_deletion_requires_opt_in_and_live_access(self):
        from dinext_msproject.api import managed_structure

        task, intent, revision = self.start_deletion(allow_deletion=None)
        project_id = self.project.name
        self.assertEqual(managed_structure.preview_task_deletion(project_id, intent), {"code": "task_deletion_disabled"})
        self.publish_title_profile(intent["profileId"], revision, allow_deletion=True)
        self.assertEqual(managed_structure.preview_task_deletion(project_id, intent), {"code": "policy_changed"})
        frappe.set_user("Guest")
        try:
            self.assertEqual(managed_structure.preview_task_deletion(project_id, intent), {"code": "forbidden"})
        finally:
            frappe.set_user("Administrator")
        self.assertTrue(frappe.db.exists("Task", task.name))

    def test_task_deletion_blocks_a_native_edit_after_preview(self):
        from dinext_msproject.api import managed_structure

        task, intent, _ = self.start_deletion()
        project_id = self.project.name
        grant = managed_structure.preview_task_deletion(project_id, intent)
        task.subject = "Concurrent native edit"
        task.save()
        self.assertEqual(managed_structure.apply_task_deletion(project_id, json.dumps(deletion_command(intent, grant))),
                         {"code": "stale_revision"})
        self.assertEqual(frappe.db.get_value("Task", task.name, "subject"), "Concurrent native edit")

    def test_task_deletion_blocks_a_confirmation_after_policy_revocation(self):
        from dinext_msproject.api import managed_structure

        task, intent, revision = self.start_deletion()
        project_id = self.project.name
        grant = managed_structure.preview_task_deletion(project_id, intent)
        self.publish_title_profile(intent["profileId"], revision, allow_deletion=False)
        self.assertEqual(managed_structure.apply_task_deletion(project_id, json.dumps(deletion_command(intent, grant))),
                         {"code": "policy_changed"})
        self.assertTrue(frappe.db.exists("Task", task.name))

    def test_task_deletion_blocks_an_assignment_added_after_preview(self):
        from dinext_msproject.api import managed_structure

        task, intent, _ = self.start_deletion()
        project_id = self.project.name
        grant = managed_structure.preview_task_deletion(project_id, intent)
        assignment = frappe.get_doc({
            "doctype": "ToDo", "reference_type": "Task", "reference_name": task.name,
            "allocated_to": frappe.session.user, "description": "Test assignment",
        }).insert()
        self.assertEqual(frappe.db.get_value("Task", task.name, "modified"), task.modified)
        self.assertEqual(managed_structure.apply_task_deletion(project_id, json.dumps(deletion_command(intent, grant))),
                         {"code": "task_deletion_protected"})
        self.assertTrue(frappe.db.exists("Task", task.name))
        self.assertTrue(frappe.db.exists("ToDo", assignment.name))

    def test_task_deletion_preserves_a_comment_added_after_preview(self):
        from dinext_msproject.api import managed_structure

        task, intent, _ = self.start_deletion()
        project_id = self.project.name
        grant = managed_structure.preview_task_deletion(project_id, intent)
        comment = task.add_comment("Comment", "A discussion on this leaf")
        self.assertEqual(managed_structure.apply_task_deletion(project_id, json.dumps(deletion_command(intent, grant))),
                         {"code": "task_deletion_protected"})
        self.assertTrue(frappe.db.exists("Task", task.name))
        self.assertTrue(frappe.db.exists("Comment", comment.name))
        with patch.object(managed_structure, "time", return_value=grant["validUntil"]):
            self.assertEqual(managed_structure.apply_task_deletion(project_id, json.dumps(deletion_command(intent, grant))),
                             {"code": "preview_expired"})
        self.assertTrue(frappe.db.exists("Task", task.name))

    def test_task_deletion_preserves_the_project_when_the_initial_read_is_stale(self):
        from dinext_msproject.api import managed_structure
        from dinext_msproject.frappe_store import FrappeExchangeStore

        task, intent, _ = self.start_deletion()
        project_id = self.project.name
        grant = managed_structure.preview_task_deletion(project_id, intent)
        earlier_project = frappe.get_doc("Project", project_id)
        frappe.db.set_value("Project", project_id, "project_name", "Concurrent project name", update_modified=False)
        native_read = FrappeExchangeStore.read_project

        def read_project(store, name, *, for_update=False):
            return native_read(store, name, for_update=True) if for_update else earlier_project

        with patch.object(FrappeExchangeStore, "read_project", read_project):
            self.assertEqual(managed_structure.apply_task_deletion(project_id, json.dumps(deletion_command(intent, grant))),
                             {"code": "stale_project"})
        self.assertEqual(frappe.db.get_value("Project", project_id, "project_name"), "Concurrent project name")
        self.assertTrue(frappe.db.exists("Task", task.name))

    def test_task_deletion_rejects_a_preview_reused_for_a_new_request(self):
        from dinext_msproject.api import managed_structure

        task, intent, _ = self.start_deletion()
        project_id = self.project.name
        grant = managed_structure.preview_task_deletion(project_id, intent)
        new_request = deletion_command({**intent, "batchId": str(uuid4())}, grant)
        self.assertEqual(managed_structure.apply_task_deletion(project_id, json.dumps(new_request)), {"code": "preview_changed"})
        with patch.object(managed_structure, "time", return_value=grant["validUntil"]):
            self.assertEqual(managed_structure.apply_task_deletion(project_id, json.dumps(deletion_command(intent, grant))),
                             {"code": "preview_expired"})
        self.assertTrue(frappe.db.exists("Task", task.name))

    def start_type_exchange(self, *, restrict_types=False):
        from dinext_msproject.api import profiles
        from dinext_msproject.api.managed import bind, plan_snapshot

        prefix = uuid4().hex
        type_ids = tuple(frappe.get_doc({"doctype": "Task Type", "name": f"MSP-{prefix}-{label}"}).insert().name
                         for label in ("Initial", "Allowed", "Restricted"))
        tasks = tuple(frappe.get_doc({
            "doctype": "Task", "project": self.project.name, "subject": title, "type": type_id,
        }).insert().name for title, type_id in (("First", type_ids[0]), ("Second", type_ids[0] if restrict_types else None)))
        type_mapping = mapping("task.workType", "type", "pjTaskText12")
        type_mapping["transform"] = {"id": "lookupByCode", "version": 1, "catalog": "catalog.workType"}
        profile = draft(mapping("task.title", "subject"), type_mapping)
        if restrict_types:
            profile["rules"] = [{
                "id": "work-type", "field": "task.workType", "operator": "oneOf", "version": 1,
                "severity": "block", "parameters": {"values": list(type_ids[:2])},
            }]
        saved = profiles.save_draft(prefix, {
            "label": "Managed task type test", "projectType": None, "isDefault": False, "profile": profile,
            "catalogBindings": {"catalog.workType": {"doctype": "Task Type", "codeField": "name"}},
        })
        self.assertIn("draftRevision", saved, saved)
        preview = profiles.preview(prefix)
        self.assertEqual(preview["issues"], [])
        published = profiles.publish(prefix, str(uuid4()), preview["previewToken"], preview["activeRevision"])
        self.assertIn("profileVersion", published, published)
        plan_id = bind(self.project.name)["planId"]
        return tasks, type_ids, plan_snapshot(self.project.name, plan_id, prefix)

    def test_managed_type_snapshot_and_update_keep_native_id_and_receipt(self):
        from dinext_msproject.api.managed import apply_batch, plan_snapshot, receipt

        (first, second), (initial, allowed, _), snapshot = self.start_type_exchange()
        self.assertEqual(snapshot["taskTypes"], {
            "field": "pjTaskText12", "catalog": "catalog.workType",
            "values": {first: initial, second: None}, "editableTaskIds": sorted((first, second)),
        })
        batch = managed_batch(snapshot, {first: {"title": "Changed", "typeId": allowed}})
        frozen = json.dumps(batch, ensure_ascii=False, indent=2)
        result = apply_batch(self.project.name, frozen)
        self.assertEqual(result.get("applied"), 1, result)
        self.assertEqual(result["requestSha256"], hashlib.sha256(frozen.encode()).hexdigest())
        self.assertEqual(frappe.db.get_value("Task", first, ("subject", "type")), ("Changed", allowed))
        self.assertEqual(receipt(self.project.name, batch["planId"], batch["batchId"]), result)
        self.assertEqual(apply_batch(self.project.name, frozen), result)

        refreshed = plan_snapshot(self.project.name, batch["planId"], batch["profileId"])
        cleared = apply_batch(self.project.name, managed_batch(refreshed, {first: {"typeId": None}}))
        self.assertEqual(cleared.get("applied"), 1, cleared)
        self.assertEqual(frappe.db.get_value("Task", first, "subject"), "Changed")
        self.assertFalse(frappe.db.get_value("Task", first, "type"))

    def test_rejected_type_preserves_the_entire_batch(self):
        from dinext_msproject.api.managed import apply_batch, receipt

        (first, second), (initial, allowed, restricted), snapshot = self.start_type_exchange(restrict_types=True)
        for type_id, error in ((restricted, "profile_rule_blocked"), ("Missing task type", "unknown_catalog_value")):
            with self.subTest(type_id=type_id):
                batch = managed_batch(snapshot, {first: {"title": "Changed", "typeId": allowed},
                                                 second: {"typeId": type_id}})
                self.assertEqual(apply_batch(self.project.name, batch), {"code": error})
                self.assertEqual(frappe.db.get_value("Task", first, ("subject", "type")), ("First", initial))
                self.assertEqual(frappe.db.get_value("Task", second, "type"), initial)
                self.assertEqual(receipt(self.project.name, batch["planId"], batch["batchId"]), {"code": "receipt_missing"})

    def test_managed_type_update_detects_a_concurrent_native_edit(self):
        from dinext_msproject.api.managed import apply_batch, receipt

        (first, _), (_, allowed, concurrent), snapshot = self.start_type_exchange()
        batch = managed_batch(snapshot, {first: {"typeId": allowed}})
        task = frappe.get_doc("Task", first)
        task.type = concurrent
        task.save()
        self.assertEqual(apply_batch(self.project.name, batch), {"code": "stale_revision"})
        self.assertEqual(frappe.db.get_value("Task", first, "type"), concurrent)
        self.assertEqual(receipt(self.project.name, batch["planId"], batch["batchId"]), {"code": "receipt_missing"})

    def test_managed_batch_replays_with_immutable_scope_after_policy_changes(self):
        from dinext_msproject.api.managed import apply_batch, receipt

        task_id, batch, revision = self.start_title_exchange()
        frozen = json.dumps(batch, ensure_ascii=False, indent=2)
        first = apply_batch(self.project.name, frozen)
        self.assertEqual(first["applied"], 1)
        self.assertEqual(first["requestSha256"], hashlib.sha256(frozen.encode("utf-8")).hexdigest())
        self.assertEqual(frappe.db.get_value("Task", task_id, "subject"), "After")
        self.publish_title_profile(batch["profileId"], revision, only_title="Different")
        self.assertEqual(apply_batch(self.project.name, frozen), first)
        self.assertEqual(receipt(self.project.name, batch["planId"], batch["batchId"]), first)
        self.assertEqual(apply_batch(self.project.name, batch), {"code": "batch_id_reused"})
        revised_request = {**batch, "rulesVersion": "0" * 64}
        self.assertEqual(apply_batch(self.project.name, revised_request), {"code": "batch_id_reused"})
        self.assertEqual(apply_batch(self.project.name, {**batch, "userId": "Other"}), {"code": "forbidden"})
        version = str(frappe.db.get_value("Task", task_id, "modified"))
        fresh = {**batch, "batchId": str(uuid4()), "baseRevision": first["revision"],
                 "operations": [{**batch["operations"][0], "opId": str(uuid4()), "expectedVersion": version}]}
        self.assertEqual(apply_batch(self.project.name, fresh), {"code": "policy_changed"})

    def test_managed_batch_checks_published_title_rules_before_saving(self):
        from dinext_msproject.api.managed import apply_batch, receipt
        from dinext_msproject.api.v1 import apply_batch as apply_legacy_batch

        task_id, batch, _ = self.start_title_exchange(only_title="Allowed")
        unscoped = {key: batch[key] for key in ("schemaVersion", "baseRevision", "batchId", "operations")}
        self.assertEqual(apply_legacy_batch(self.project.name, unscoped), {"code": "managed_context_required"})
        self.assertEqual(frappe.response["http_status_code"], 409)
        self.assertEqual(apply_batch(self.project.name, batch), {"code": "profile_rule_blocked"})
        self.assertEqual(frappe.db.get_value("Task", task_id, "subject"), "Before")
        self.assertEqual(receipt(self.project.name, batch["planId"], batch["batchId"]), {"code": "receipt_missing"})
