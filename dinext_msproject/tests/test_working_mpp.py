"""A working copy can only start from the user's current verified internal issue."""

import hashlib
import json
import unittest
from unittest.mock import patch
from uuid import uuid4

try:
    import frappe
    from frappe.tests.utils import FrappeTestCase
except ImportError:
    frappe = None
    FrappeTestCase = unittest.TestCase


@unittest.skipUnless(frappe is not None, "requires a Frappe/ERPNext test site")
class TestWorkingMpp(FrappeTestCase):
    def test_personal_oauth_is_required_even_in_a_desk_session(self):
        from dinext_msproject.api.working_mpp import resolve

        with patch.object(frappe, "get_request_header", return_value=""):
            self.assertEqual(resolve("a" * 64), {"code": "journal_oauth_required"})

    def test_current_internal_issue_resolves_to_ordered_tasks_for_its_issuer(self):
        from dinext_msproject.api import journal_oauth, mpp_export, working_mpp
        from dinext_msproject.tests.test_mpp_export import SOURCE, TestFrappeContractorScheduleExport, signed_output

        helper = TestFrappeContractorScheduleExport()
        project, revision = helper.import_schedule()
        profile = helper.publish_profile("internal-export")
        contractor_profile = helper.publish_profile("contractor-export")
        verifier, key, config = helper.verifier(purpose="internal")
        contractor_verifier, contractor_key, contractor_config = helper.verifier()
        issuer = frappe.session.user
        request = {
            "project_id": project.name, "request_id": str(uuid4()), "source_revision": revision["sourceRevision"],
            "schedule_revision_id": revision["scheduleRevisionId"], "profile_id": profile,
        }
        with patch.dict(frappe.conf, config):
            started = mpp_export.start_internal_schedule_export(**request)
            self.assertIn("exportId", started, started)
            export_id = started["exportId"]
            try:
                frappe.set_user(verifier)
                frozen = mpp_export.load_internal_export_manifest(export_id)
                release_id = json.loads(frozen["manifest"])["revisionId"]
                artifact = SOURCE + uuid4().bytes
                completed = mpp_export.finish_internal_export(
                    export_id, **signed_output(frozen["manifest"], key, artifact, internal=True),
                )
                self.assertEqual(completed.get("state"), "ready", completed)
            finally:
                frappe.set_user(issuer)
            older = mpp_export.start_internal_schedule_export(**{**request, "request_id": str(uuid4())})
            self.assertIn("exportId", older, older)
            frappe.db.set_value(mpp_export._EXPORT, older["exportId"], "receipt_ciphertext", "unreadable-old-receipt")

        with patch.dict(frappe.conf, contractor_config), patch.object(mpp_export, "_contractor_role_assigned",
                                                                      side_effect=lambda actor: actor == issuer):
            contractor = mpp_export.start_contractor_schedule_export(
                **{**request, "request_id": str(uuid4()), "profile_id": contractor_profile},
                confirmed_draft=True, require_verified=True,
            )
            self.assertIn("exportId", contractor, contractor)
            try:
                frappe.set_user(contractor_verifier)
                frozen = mpp_export.load_contractor_export_manifest(contractor["exportId"])
                contractor_artifact = SOURCE + uuid4().bytes
                completed = mpp_export.finish_contractor_export(
                    contractor["exportId"], **signed_output(frozen["manifest"], contractor_key, contractor_artifact),
                )
                self.assertEqual(completed.get("state"), "ready", completed)
            finally:
                frappe.set_user(issuer)

        digest = hashlib.sha256(artifact).hexdigest()
        expected = {
            "projectId": project.name,
            "scheduleRevisionId": revision["scheduleRevisionId"],
            "sourceRevision": revision["sourceRevision"],
            "taskIds": [revision["taskIds"][uid] for uid in ("9", "10", "11")],
            "resourceUids": [],
            "artifactSha256": digest,
            "contentSha256": None,
        }
        with patch.dict(frappe.conf, config), patch.object(journal_oauth, "account", side_effect=lambda: {
            "userId": frappe.session.user, "siteId": frappe.local.site,
        }):
            self.assertEqual(frappe.db.get_value(mpp_export._EXPORT, export_id, "artifact_sha256"), digest)
            self.assertEqual(working_mpp.resolve(digest), expected)
            self.assertEqual(working_mpp.reference(digest).data, artifact)
            self.assertEqual(working_mpp.resolve("a" * 64, release_id=release_id), expected)
            self.assertEqual(working_mpp.resolve("a" * 64, content_sha256="b" * 64), {"code": "working_mpp_not_found"})
            row = frappe.db.get_value(mpp_export._EXPORT, export_id, ["policy_json", "receipt_ciphertext"], as_dict=True)
            binding = mpp_export.export_job_binding(export_id, issuer, project.name, revision["sourceRevision"],
                                                   json.loads(row.policy_json))
            key_material = frappe.conf.get("encryption_key")
            evidence = json.loads(mpp_export.open_export_value(key_material, binding, "receipt", row.receipt_ciphertext))
            evidence["workingContentSha256"] = "b" * 64
            updated = mpp_export.seal_export_value(key_material, binding, "receipt", json.dumps(evidence).encode())
            frappe.db.set_value(mpp_export._EXPORT, export_id, {
                "receipt_ciphertext": updated, "artifact_content_sha256": "b" * 64,
            })
            expected["contentSha256"] = "b" * 64
            self.assertEqual(working_mpp.resolve("a" * 64, content_sha256="b" * 64), expected)
            frappe.db.set_value(mpp_export._EXPORT, export_id, "artifact_content_sha256", "c" * 64)
            self.assertEqual(working_mpp.resolve("a" * 64, content_sha256="c" * 64), {"code": "working_mpp_not_found"})
            frappe.db.set_value(mpp_export._EXPORT, export_id, "artifact_content_sha256", "b" * 64)
            contractor_digest = hashlib.sha256(contractor_artifact).hexdigest()
            self.assertEqual(working_mpp.resolve(contractor_digest), {"code": "working_mpp_not_found"})

            frappe.db.set_value(mpp_export._EXPORT, export_id, "artifact_sha256", None)
            self.assertEqual(working_mpp.resolve(digest), expected)
            # Restoring the lookup column to different bytes must not authorize them.
            changed = hashlib.sha256(artifact + b"X").hexdigest()
            frappe.db.set_value(mpp_export._EXPORT, export_id, "artifact_sha256", changed)
            self.assertEqual(working_mpp.resolve(changed), {"code": "working_mpp_not_found"})
            frappe.db.set_value(mpp_export._EXPORT, export_id, "artifact_sha256", digest)

            try:
                frappe.set_user(verifier)
                self.assertEqual(working_mpp.resolve(digest), {"code": "working_mpp_not_found"})
                self.assertEqual(working_mpp.resolve("a" * 64, release_id=release_id), {"code": "working_mpp_not_found"})
                self.assertEqual(working_mpp.resolve("a" * 64, content_sha256="b" * 64), {"code": "working_mpp_not_found"})
                self.assertEqual(working_mpp.reference(digest), {"code": "working_mpp_not_found"})
            finally:
                frappe.set_user(issuer)

            task = frappe.get_doc("Task", revision["taskIds"]["10"])
            task.subject = "Changed after MPP release"
            task.save()
            self.assertEqual(working_mpp.resolve(digest), {"code": "working_mpp_stale"})
