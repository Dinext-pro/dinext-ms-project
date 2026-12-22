import base64
import hashlib
import json
import unittest
from copy import deepcopy
from unittest.mock import patch
from uuid import uuid4

from cryptography.fernet import Fernet
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import padding, rsa

from dinext_msproject.exchange import ExchangeError
from dinext_msproject.tests.test_mpp_import import SOURCE, extraction
from dinext_msproject.tests.test_mpp_schedule import plan_with_additional_baseline, scheduled_plan
from dinext_msproject.tests.test_profiles import draft, mapping

try:
    import frappe
    from frappe.tests.utils import FrappeTestCase
except ImportError:
    frappe = None
    FrappeTestCase = unittest.TestCase


def signed_current_output(manifest, key, artifact=SOURCE, *, return_reference=None):
    report = signed_output(manifest, key, artifact, internal=True)["report"]
    if return_reference is not None:
        report["returnBaseline"] = json.loads(manifest)["snapshot"]
    return report, artifact, public_key(key)


class TestDraftManifest(unittest.TestCase):
    def test_manifest_contains_only_opaque_task_ids_and_unicode_titles(self):
        from dinext_msproject.mpp_export import draft_manifest

        edition = str(uuid4())
        manifest = json.loads(draft_manifest(edition, [("TASK-SITE-01", "Монтаж"), ("TASK-SITE-02", "Проверка")]))
        self.assertEqual(set(manifest), {"schemaVersion", "kind", "revisionId", "tasks"})
        self.assertEqual(manifest["revisionId"], edition)
        self.assertEqual(manifest["kind"], "draft")
        self.assertEqual([row["name"] for row in manifest["tasks"]], ["Монтаж", "Проверка"])
        self.assertNotIn("TASK-SITE-01", json.dumps(manifest))
        self.assertNotEqual(manifest["tasks"][0]["taskId"], manifest["tasks"][1]["taskId"])

    def test_manifest_rejects_non_exportable_titles_and_duplicate_identity(self):
        from dinext_msproject.mpp_export import draft_manifest

        for rows in ([], [("T-1", "line\nbreak")], [("T-1", "First"), ("T-1", "Second")]):
            with self.subTest(rows=rows), self.assertRaisesRegex(ExchangeError, "unsupported_draft_tasks"):
                draft_manifest(str(uuid4()), rows)


class TestScheduleManifest(unittest.TestCase):
    @staticmethod
    def snapshot():
        snapshot = scheduled_plan()["recalculated"]
        section = snapshot["model"]["tasks"][0]
        section["effortDriven"] = None
        section["constraint"]["type"] = None
        return snapshot

    @classmethod
    def mixed_snapshot(cls):
        snapshot = cls.snapshot()
        task = extraction()["recalculated"]["model"]["tasks"][0]
        task.update(uniqueId=19, name="Вне графика", wbs="2", type=2, effortDriven=True)
        task["progress"].update(workMinutes=None, actualDates={"start": None, "finish": None})
        snapshot["model"]["tasks"].append(task)
        snapshot["positions"].append({"taskUniqueId": 19, "parentUniqueId": None, "rowId": 4})
        return snapshot, task

    def test_mixed_schedule_keeps_the_blank_root_task_in_both_manifests(self):
        from dinext_msproject.mpp_export import contractor_schedule_manifest, schedule_manifest

        snapshot, task = self.mixed_snapshot()
        revision = str(uuid4())
        manifest = json.loads(schedule_manifest(revision, snapshot))
        self.assertEqual(manifest["snapshot"], snapshot)

        contractor = json.loads(contractor_schedule_manifest(revision, snapshot))["snapshot"]
        self.assertEqual(contractor["positions"][-1], {"taskUniqueId": 4, "parentUniqueId": None, "rowId": 4})
        expected = {**task, "uniqueId": 4, "name": "Task 4"}
        expected["progress"] = {"workMinutes": None, "actualWorkMinutes": 0, "percentComplete": 0, "percentWorkComplete": 0}
        self.assertEqual(contractor["model"]["tasks"][-1], expected)
        self.assertEqual(contractor["model"]["dependencies"], [
            {"fromUniqueId": 2, "toUniqueId": 3, "type": 1, "lagMinutes": 120, "lagUnit": 3},
        ])

    def test_rejects_blank_rows_with_nondefault_schedule_fields(self):
        from dinext_msproject.mpp_export import schedule_manifest

        for field, value in (
            ("manual", False), ("summary", True), ("milestone", True), ("type", 3), ("effortDriven", None),
            ("calendar", "Standard"), ("schedule.start", "2027-03-09T09:00:00"), ("schedule.durationMinutes", 0),
            ("schedule.critical", False), ("schedule.totalSlackMinutes", 0), ("schedule.freeSlackMinutes", 0),
            ("constraint.type", 1), ("constraint.date", "2027-03-09T09:00:00"),
            ("constraint.deadline", "2027-03-11T16:00:00"), ("baseline.start", "2027-03-09T09:00:00"),
            ("baseline.workMinutes", 1), ("progress.workMinutes", 1), ("progress.actualWorkMinutes", 1),
            ("progress.percentComplete", 1), ("progress.percentWorkComplete", None),
            ("progress.actualDates", {"start": "2027-03-09T09:00:00", "finish": None}),
        ):
            with self.subTest(field=field, value=value), self.assertRaisesRegex(ExchangeError, "unsupported_export_schedule"):
                snapshot, task = self.mixed_snapshot()
                section, _, key = field.rpartition(".")
                (task[section] if section else task)[key] = value
                schedule_manifest(str(uuid4()), snapshot)

    def test_rejects_blank_rows_in_outline_dependency_or_assignment(self):
        from dinext_msproject.mpp_export import schedule_manifest

        for relation in ("parent", "predecessor", "successor", "assignment"):
            with self.subTest(relation=relation), self.assertRaisesRegex(ExchangeError, "unsupported_export_schedule"):
                snapshot, task = self.mixed_snapshot()
                model = snapshot["model"]
                if relation == "parent":
                    task["outlineLevel"] = 2
                    snapshot["positions"][-1]["parentUniqueId"] = 9
                elif relation == "assignment":
                    model["resources"].append({"uniqueId": 1, "name": "Worker", "baseCalendar": "Standard"})
                    model["assignments"].append({"uniqueId": 1, "taskUniqueId": 19, "resourceUniqueId": 1,
                                                 "units": 1, "workMinutes": 0, "actualWorkMinutes": 0})
                else:
                    predecessor, successor = (19, 10) if relation == "predecessor" else (10, 19)
                    model["dependencies"].append({"fromUniqueId": predecessor, "toUniqueId": successor, "type": 1,
                                                  "lagMinutes": 0, "lagUnit": 3})
                schedule_manifest(str(uuid4()), snapshot)

    def test_rejects_a_schedule_with_only_blank_rows_even_with_project_dates(self):
        from dinext_msproject.mpp_export import schedule_manifest

        snapshot, task = self.mixed_snapshot()
        snapshot["model"].update(tasks=[task], dependencies=[])
        snapshot["positions"] = [snapshot["positions"][-1]]
        with self.assertRaisesRegex(ExchangeError, "unsupported_export_schedule"):
            schedule_manifest(str(uuid4()), snapshot)

    def test_frozen_schedule_uses_the_recalculated_native_snapshot(self):
        from dinext_msproject.mpp_export import schedule_manifest

        revision_id = str(uuid4())
        expected = self.snapshot()
        manifest = schedule_manifest(revision_id, expected)
        self.assertEqual(json.loads(manifest), {
            "schemaVersion": 1, "kind": "schedule", "revisionId": revision_id, "snapshot": expected,
        })
        self.assertIn("Монтаж", manifest)

    def test_internal_manifest_preserves_captured_actual_dates(self):
        from dinext_msproject.mpp_export import schedule_manifest

        snapshot = self.snapshot()
        snapshot["model"]["tasks"][1]["progress"].update(
            percentComplete=100, actualDates={"start": "2027-03-09T09:17:00", "finish": "2027-03-10T10:43:00"},
        )
        model = json.loads(schedule_manifest(str(uuid4()), snapshot))["snapshot"]["model"]
        self.assertEqual(model["tasks"][1]["progress"]["actualDates"],
                         {"start": "2027-03-09T09:17:00", "finish": "2027-03-10T10:43:00"})
        self.assertNotIn("actualDates", model["tasks"][2]["progress"])

    def test_manifests_use_the_source_manual_summary_finish_after_confirmed_projection(self):
        from dinext_msproject.mpp_export import contractor_schedule_manifest, schedule_manifest

        snapshot = self.snapshot()
        section = snapshot["model"]["tasks"][0]
        section["manual"] = True
        section["schedule"]["start"] = "2027-03-09T09:30:00"
        section["schedule"]["finish"] = "2027-03-10T16:00:00"
        for create_manifest in (schedule_manifest, contractor_schedule_manifest):
            revision = str(uuid4())
            with self.subTest(create_manifest=create_manifest):
                with self.assertRaisesRegex(ExchangeError, "unsupported_export_schedule"):
                    create_manifest(revision, snapshot)
                manifest = json.loads(create_manifest(revision, snapshot, accept_manual_summary_projection=True))
                self.assertEqual(manifest["snapshot"]["model"]["tasks"][0]["schedule"]["start"], section["schedule"]["start"])
                self.assertEqual(manifest["snapshot"]["model"]["tasks"][0]["schedule"]["finish"], section["schedule"]["finish"])
                self.assertEqual(manifest["snapshot"]["model"]["dependencies"][0]["lagMinutes"], 120)

    def test_manual_summary_confirmation_does_not_clear_unrelated_minute_boundary(self):
        from dinext_msproject.mpp_export import contractor_schedule_manifest, schedule_manifest

        snapshot = self.snapshot()
        tasks = snapshot["model"]["tasks"]
        tasks[0]["manual"] = True
        tasks[0]["schedule"]["finish"] = "2027-03-10T16:00:00"
        other_summary = deepcopy(tasks[0])
        other_summary.update(uniqueId=19, wbs="3")
        other_summary["schedule"]["start"] = "2027-03-09T09:30:00"
        other_child = deepcopy(tasks[1])
        other_child.update(uniqueId=20, wbs="3.1")
        tasks.extend((other_summary, other_child))
        snapshot["positions"].extend((
            {"taskUniqueId": 19, "parentUniqueId": None, "rowId": 4},
            {"taskUniqueId": 20, "parentUniqueId": 19, "rowId": 5},
        ))

        for create_manifest in (schedule_manifest, contractor_schedule_manifest):
            with self.subTest(create_manifest=create_manifest), self.assertRaisesRegex(
                ExchangeError, "unsupported_export_schedule",
            ):
                create_manifest(str(uuid4()), snapshot, accept_manual_summary_projection=True)

    def test_manual_summary_confirmation_does_not_clear_earlier_calendar_start(self):
        from dinext_msproject.mpp_export import contractor_schedule_manifest, schedule_manifest

        snapshot = self.snapshot()
        section = snapshot["model"]["tasks"][0]
        section["manual"] = True
        section["schedule"].update(start="2027-03-11T09:00:00", finish="2027-03-11T16:00:00")
        extending_child = snapshot["model"]["tasks"][2]
        extending_child["schedule"]["finish"] = "2027-03-12T16:00:00"
        snapshot["projectFinish"] = extending_child["schedule"]["finish"]

        for create_manifest in (schedule_manifest, contractor_schedule_manifest):
            with self.subTest(create_manifest=create_manifest), self.assertRaisesRegex(
                ExchangeError, "unsupported_export_schedule",
            ):
                create_manifest(str(uuid4()), snapshot, accept_manual_summary_projection=True)

    def test_internal_manifest_rejects_actual_dates_outside_minute_precision(self):
        from dinext_msproject.mpp_export import schedule_manifest

        for actual_dates in (
            {"start": "2027-03-09T09:17:01", "finish": None},
            {"start": "2027-03-09T09:17:00", "finish": "2027-03-10T10:43:00.0000001"},
        ):
            with self.subTest(actual_dates=actual_dates), self.assertRaisesRegex(ExchangeError, "unsupported_export_schedule"):
                snapshot = self.snapshot()
                snapshot["model"]["tasks"][1]["progress"]["actualDates"] = actual_dates
                schedule_manifest(str(uuid4()), snapshot)

    def test_schedule_manifest_blocks_mixed_or_nonfinite_input(self):
        from dinext_msproject.mpp_export import schedule_manifest

        revision_id = str(uuid4())
        snapshot = self.snapshot()
        snapshot["projectId"] = "PRIVATE-TASK-01"
        with self.assertRaisesRegex(ExchangeError, "invalid_mpp_extraction"):
            schedule_manifest(revision_id, snapshot)
        del snapshot["projectId"]
        snapshot["model"]["dependencies"].append({
            "fromUniqueId": 9, "toUniqueId": 11, "type": 1, "lagMinutes": float("nan"), "lagUnit": 3,
        })
        with self.assertRaises(ExchangeError):
            schedule_manifest(revision_id, snapshot)

    def test_rejects_unscheduled_and_non_native_summary_fields_before_freezing(self):
        from dinext_msproject.mpp_export import schedule_manifest

        revision_id = str(uuid4())
        snapshot = self.snapshot()
        snapshot["model"]["tasks"][0]["effortDriven"] = False
        for invalid in (snapshot, extraction()["recalculated"]):
            with self.subTest(invalid=invalid["title"]), self.assertRaisesRegex(ExchangeError, "unsupported_export_schedule"):
                schedule_manifest(revision_id, invalid)

    def test_rejects_duplicate_link_endpoints_and_unverified_midnight_shifts(self):
        from dinext_msproject.mpp_export import schedule_manifest

        revision_id = str(uuid4())
        duplicate = self.snapshot()
        edges = duplicate["model"]["dependencies"]
        edges.append({**edges[0], "type": 3})
        midnight = self.snapshot()
        midnight["model"]["exceptions"][0]["shifts"][0]["finishMinute"] = 1440
        for invalid in (duplicate, midnight):
            with self.assertRaisesRegex(ExchangeError, "unsupported_export_schedule"):
                schedule_manifest(revision_id, invalid)


class TestContractorScheduleManifest(unittest.TestCase):
    def test_reproducible_actual_dates_are_kept_out_of_the_contractor_manifest(self):
        from dinext_msproject.mpp_export import contractor_schedule_manifest

        for percent, start, finish in (
            (0, None, None),
            (50, "2027-03-09T09:00:00", None),
            (100, "2027-03-09T09:00:00.0000000", "2027-03-10T11:00:00"),
        ):
            with self.subTest(percent=percent):
                snapshot = TestScheduleManifest.snapshot()
                snapshot["model"]["tasks"][1]["progress"].update(
                    percentComplete=percent, actualDates={"start": start, "finish": finish},
                )
                manifest = json.loads(contractor_schedule_manifest(str(uuid4()), snapshot))
                task = manifest["snapshot"]["model"]["tasks"][1]
                self.assertEqual(task["progress"], {"workMinutes": 0, "actualWorkMinutes": 0,
                                                    "percentComplete": percent, "percentWorkComplete": 0})

    def test_contractor_manifest_rejects_actual_dates_its_projection_cannot_reproduce(self):
        from dinext_msproject.mpp_export import contractor_schedule_manifest

        for percent, start, finish in (
            (0, "2027-03-09T09:00:00", None),
            (50, "2027-03-09T09:01:00", None),
            (50, "2027-03-09T09:00:00", "2027-03-10T11:00:00"),
            (100, "2027-03-09T09:00:00", "2027-03-10T10:59:00"),
            (100, "2027-03-09T09:00:00", None),
        ):
            with self.subTest(percent=percent, start=start, finish=finish), self.assertRaisesRegex(
                ExchangeError, "unsupported_export_schedule",
            ):
                snapshot = TestScheduleManifest.snapshot()
                snapshot["model"]["tasks"][1]["progress"].update(
                    percentComplete=percent, actualDates={"start": start, "finish": finish},
                )
                contractor_schedule_manifest(str(uuid4()), snapshot)

    def test_rejects_dates_and_lags_outside_native_writer_limits(self):
        from dinext_msproject.mpp_export import contractor_schedule_manifest

        for change in ("project-start", "status-date", "task-deadline", "lag-overflow"):
            with self.subTest(change=change):
                snapshot = TestScheduleManifest.snapshot()
                if change == "project-start":
                    snapshot["projectStart"] = "2027-03-05T09:00:01"
                elif change == "status-date":
                    snapshot["model"]["statusDate"] = "2027-03-05T09:00:00.0000001"
                elif change == "task-deadline":
                    snapshot["model"]["tasks"][1]["constraint"]["deadline"] = "2027-03-05T09:00:01"
                else:
                    snapshot["model"]["dependencies"][0].update(lagMinutes=-(2**31), lagUnit=3)
                with self.assertRaisesRegex(ExchangeError, "unsupported_export_schedule"):
                    contractor_schedule_manifest(str(uuid4()), snapshot)

    def test_aliases_text_and_native_ids_without_losing_schedule_or_references(self):
        from dinext_msproject.mpp_export import contractor_schedule_manifest

        source = TestScheduleManifest.snapshot()
        source.update(title="PRIVATE Project Title", projectCalendar="PRIVATE Primary Calendar")
        model = source["model"]
        for task in model["tasks"]:
            task.update(name="PRIVATE Task Name", wbs="PRIVATE WBS")
        model["tasks"][1]["calendar"] = "PRIVATE Resource Calendar"
        model["weekdays"] = [
            {**weekday, "calendar": calendar}
            for weekday in model["weekdays"]
            for calendar in (source["projectCalendar"], "PRIVATE Resource Calendar")
        ]
        for exception in model["exceptions"]:
            exception.update(calendar=source["projectCalendar"], name="PRIVATE Exception Name")
        model["resources"] = [{"uniqueId": 70, "name": "PRIVATE Worker", "baseCalendar": "PRIVATE Resource Calendar"}]
        model["assignments"] = [{"uniqueId": 80, "taskUniqueId": 10, "resourceUniqueId": 70,
                                 "units": 0.5, "workMinutes": 240, "actualWorkMinutes": 60}]
        source["positions"][2]["rowId"] = 30
        model["tasks"].reverse()
        unchanged = deepcopy(source)

        revision_id = str(uuid4())
        result = contractor_schedule_manifest(revision_id, source)
        self.assertEqual(source, unchanged)
        self.assertNotIn("PRIVATE", result)
        manifest = json.loads(result)
        self.assertEqual(set(manifest), {"schemaVersion", "kind", "revisionId", "snapshot"})
        self.assertEqual(manifest["kind"], "contractor-schedule")
        self.assertEqual(manifest["revisionId"], revision_id)
        snapshot = manifest["snapshot"]
        self.assertEqual(snapshot["title"], "Contractor schedule (draft)")
        self.assertEqual(snapshot["projectCalendar"], "Calendar 1")
        self.assertEqual(snapshot["positions"], [
            {"taskUniqueId": uid, "rowId": uid, "parentUniqueId": parent} for uid, parent in ((1, None), (2, 1), (3, 1))
        ])
        self.assertEqual(snapshot["projectStart"], source["projectStart"])
        self.assertEqual(snapshot["projectFinish"], source["projectFinish"])
        external = snapshot["model"]
        self.assertEqual([(row["uniqueId"], row["name"], row["wbs"]) for row in external["tasks"]],
                         [(1, "Task 1", "1"), (2, "Task 2", "1.1"), (3, "Task 3", "1.2")])
        self.assertEqual(external["tasks"][1]["calendar"], "Calendar 2")
        for task, original in zip(external["tasks"], reversed(model["tasks"])):
            for key in ("schedule", "constraint", "progress", "baseline", "manual", "summary", "milestone"):
                self.assertEqual(task[key], original[key])
        self.assertEqual(external["dependencies"], [{**model["dependencies"][0], "fromUniqueId": 2, "toUniqueId": 3}])
        self.assertEqual(external["resources"], [{"uniqueId": 1, "name": "Resource 1", "baseCalendar": "Calendar 2"}])
        self.assertEqual(external["assignments"], [{**model["assignments"][0], "uniqueId": 1,
                                                  "taskUniqueId": 2, "resourceUniqueId": 1}])
        self.assertEqual(external["weekdays"], [
            {**weekday, "calendar": f"Calendar {index}"}
            for index in (1, 2) for weekday in model["weekdays"] if weekday["calendar"] == source["projectCalendar"]
        ])
        self.assertEqual(external["exceptions"], [{**model["exceptions"][0], "calendar": "Calendar 1", "name": "Exception 1"}])

    def test_rejects_metadata_or_schedule_with_missing_dependency_data(self):
        from dinext_msproject.mpp_export import contractor_schedule_manifest

        unauthorized = TestScheduleManifest.snapshot()
        unauthorized["model"]["tasks"][0]["schedule"]["notes"] = "PRIVATE Internal Scheduling Field"
        with self.assertRaisesRegex(ExchangeError, "invalid_mpp_extraction"):
            contractor_schedule_manifest(str(uuid4()), unauthorized)

        broken = TestScheduleManifest.snapshot()
        broken["model"]["dependencies"][0]["toUniqueId"] = 99
        with self.assertRaisesRegex(ExchangeError, "unsupported_export_schedule"):
            contractor_schedule_manifest(str(uuid4()), broken)


def signed_output(manifest, key, artifact=SOURCE, *, internal=False, **writer_changes):
    writer = {"edition": 2019, "version": "16.0", "build": "16.0.14334.21048", "architecture": "x64",
              "editionConfirmed": True, **writer_changes}
    report = {"schemaVersion": 1, "kind": "schedule" if internal else "contractor-schedule",
              "revisionId": json.loads(manifest)["revisionId"],
              "manifestSha256": hashlib.sha256(manifest.encode()).hexdigest(),
              "artifactSha256": hashlib.sha256(artifact).hexdigest(), "writer": writer, "passed": True,
              "verifiedReadOnly": True, "contractorFieldsVerified": not internal, "nativeFormat": "MSProject.MPP.14"}
    purpose = "internal" if internal else "contractor"
    message = (f"Dinext {purpose} MPP v1\n"
               f"{report['revisionId']}\n{report['manifestSha256']}\n{report['artifactSha256']}\n"
               f"MSProject.MPP.14\n{writer['edition']}\n{writer['version']}\n{writer['build']}\n{writer['architecture']}\n"
               f"{str(writer['editionConfirmed']).lower()}").encode()
    report["signature"] = base64.b64encode(key.sign(message, padding.PKCS1v15(), hashes.SHA256())).decode()
    return {"report": report, "artifact_base64": base64.b64encode(artifact).decode()}


def public_key(key):
    return key.public_key().public_bytes(serialization.Encoding.PEM, serialization.PublicFormat.SubjectPublicKeyInfo).decode()


class TestContractorOutput(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.key = rsa.generate_private_key(public_exponent=65537, key_size=2048)

    def setUp(self):
        from dinext_msproject.mpp_export import contractor_schedule_manifest

        self.manifest = contractor_schedule_manifest(str(uuid4()), TestScheduleManifest.snapshot())
        self.output = signed_output(self.manifest, self.key)

    def verify(self, output, *, key=None, max_bytes=1024):
        from dinext_msproject.mpp_export import verify_contractor_output

        return verify_contractor_output(self.manifest, **output, public_key=key or public_key(self.key), max_bytes=max_bytes)

    def test_accepts_native_report_for_the_exact_frozen_manifest_and_bytes(self):
        self.assertEqual(self.verify(self.output), SOURCE)

    def test_internal_output_requires_a_signature_for_the_internal_purpose(self):
        from dinext_msproject.mpp_export import schedule_manifest, verify_schedule_output

        manifest = schedule_manifest(str(uuid4()), TestScheduleManifest.snapshot())
        output = signed_output(manifest, self.key, internal=True)
        options = {"public_key": public_key(self.key), "max_bytes": 1024}
        self.assertEqual(verify_schedule_output(manifest, **output, **options), SOURCE)
        external = signed_output(manifest, self.key)["report"]
        wrong_signature = {**output["report"], "signature": external["signature"]}
        for report in (external, wrong_signature, {**output["report"], "verifiedReadOnly": False}):
            with self.subTest(report=report), self.assertRaisesRegex(ExchangeError, "invalid_export_verification"):
                verify_schedule_output(manifest, report, output["artifact_base64"], **options)
        with self.assertRaisesRegex(ExchangeError, "invalid_export_verification"):
            self.verify(output)

    def test_rejects_unsigned_modified_or_unconfirmed_native_verification(self):
        report = self.output["report"]
        unsigned = {key: value for key, value in report.items() if key != "signature"}
        for rejected in (unsigned, {**report, "contractorFieldsVerified": False},
                         {**report, "writer": {**report["writer"], "architecture": "x86"}},
                         signed_output(self.manifest, self.key, edition=2024)["report"],
                         signed_output(self.manifest, self.key, editionConfirmed=False)["report"]):
            with self.subTest(report=rejected), self.assertRaises(ExchangeError):
                self.verify({**self.output, "report": rejected})

    def test_verified_report_cannot_be_reused_for_another_manifest_or_mpp(self):
        from dinext_msproject.mpp_export import contractor_schedule_manifest

        original = self.output
        self.manifest = contractor_schedule_manifest(str(uuid4()), TestScheduleManifest.snapshot())
        with self.assertRaisesRegex(ExchangeError, "export_manifest_mismatch"):
            self.verify(original)
        with self.assertRaisesRegex(ExchangeError, "source_digest_mismatch"):
            self.verify({**signed_output(self.manifest, self.key), "artifact_base64": base64.b64encode(SOURCE + b"X").decode()})

    def test_rejects_oversized_and_non_native_artifacts_even_with_a_valid_signature(self):
        with self.assertRaisesRegex(ExchangeError, "source_too_large"):
            self.verify(self.output, max_bytes=len(SOURCE) - 1)
        with self.assertRaisesRegex(ExchangeError, "wrong_format"):
            self.verify(signed_output(self.manifest, self.key, b"synthetic document"))

    def test_stored_value_cannot_be_read_or_moved_between_exports_with_generic_access(self):
        from dinext_msproject.mpp_export import open_export_value, seal_export_value

        key = Fernet.generate_key().decode("ascii")
        export_id = "a" * 64
        encrypted = seal_export_value(key, export_id, "artifact", SOURCE)
        self.assertNotEqual(encrypted, base64.b64encode(SOURCE).decode("ascii"))
        self.assertEqual(open_export_value(key, export_id, "artifact", encrypted), SOURCE)
        for other_id, component in (("b" * 64, "artifact"), (export_id, "receipt")):
            with self.subTest(export_id=other_id, component=component), self.assertRaisesRegex(ExchangeError, "export_artifact_corrupt"):
                open_export_value(key, other_id, component, encrypted)

    def test_ciphertext_authenticates_issuer_project_revision_and_the_frozen_policy(self):
        from dinext_msproject.mpp_export import export_job_binding, open_export_value, seal_export_value

        key = Fernet.generate_key().decode("ascii")
        job = {"export_id": "a" * 64, "issuer": "original", "project": "P-1", "source_revision": "R-1",
               "policy": {"verifierPin": "key-id", "profileVersion": 1}}
        binding = export_job_binding(**job)
        encrypted = seal_export_value(key, binding, "manifest", b"frozen manifest")
        self.assertEqual(open_export_value(key, binding, "manifest", encrypted), b"frozen manifest")
        changes = {"export_id": "b" * 64, "issuer": "replacement", "project": "P-2", "source_revision": "R-2",
                   "policy": {"verifierPin": "key-id", "profileVersion": 2}}
        for attribute, value in changes.items():
            with self.subTest(attribute=attribute), self.assertRaisesRegex(ExchangeError, "export_artifact_corrupt"):
                open_export_value(key, export_job_binding(**{**job, attribute: value}), "manifest", encrypted)


@unittest.skipUnless(frappe is not None, "requires a Frappe test site")
class TestFrappeDraftExport(FrappeTestCase):
    def test_freezes_draft_only_when_the_native_task_has_no_schedule(self):
        from dinext_msproject.api import profiles
        from dinext_msproject.api.mpp_export import start_draft_export
        from dinext_msproject.api.v1 import snapshot
        from dinext_msproject.tests.fixtures import make_project

        frappe.set_user("Administrator")
        project = make_project()
        task = frappe.get_doc({"doctype": "Task", "project": project.name, "subject": "Подготовка"}).insert()
        profile_id = uuid4().hex
        profiles.save_draft(profile_id, {
            "label": "Draft export test", "projectType": None, "isDefault": False,
            "profile": draft(template="internal-export"),
        })
        review = profiles.preview(profile_id)
        self.assertEqual(review["issues"], [])
        result = profiles.publish(profile_id, str(uuid4()), review["previewToken"], review["activeRevision"])
        self.assertIn("profileVersion", result, result)

        request_id = str(uuid4())
        revision = snapshot(project.name)["revision"]
        self.assertEqual(start_draft_export(project.name, request_id, revision, False, profile_id),
                         {"code": "draft_confirmation_required"})
        frozen = start_draft_export(project.name, request_id, revision, True, profile_id)
        if task.exp_start_date or task.exp_end_date:
            self.assertEqual(frozen, {"code": "unsupported_draft_tasks"})
            self.assertFalse(frappe.db.exists("MS Project Export Snapshot", {"project": project.name}))
            return
        self.assertIn("manifest", frozen, frozen)
        self.assertEqual(frozen, start_draft_export(project.name, request_id, revision, True, profile_id))
        self.assertEqual(frozen["manifestSha256"], hashlib.sha256(frozen["manifest"].encode("utf-8")).hexdigest())
        self.assertEqual(json.loads(frozen["manifest"])["tasks"][0]["name"], task.subject)
        self.assertNotIn(task.name, frozen["manifest"])
        task.subject = "New name"
        task.save()
        self.assertEqual(start_draft_export(project.name, request_id, revision, True, profile_id),
                         {"code": "stale_revision"})


@unittest.skipUnless(frappe is not None, "requires a Frappe test site")
class TestFrappeContractorScheduleExport(FrappeTestCase):
    def export_context(self, project_id):
        from dinext_msproject.api.mpp_export import project_schedule_exports

        response = project_schedule_exports(project_id)
        self.assertEqual(response.headers["Cache-Control"], "private, no-store")
        self.assertEqual(response.status_code, 200)
        return response.json["message"]

    def verifier(self, purpose="contractor"):
        user = frappe.get_doc({"doctype": "User", "email": f"msp-verifier-{uuid4().hex}@example.invalid",
                               "first_name": "Synthetic MPP verifier", "send_welcome_email": 0}).insert().name
        key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
        config = {f"ms_project_{purpose}_verifier_user": user, f"ms_project_{purpose}_verifier_public_key": public_key(key)}
        return user, key, config

    def publish_profile(self, purpose, *mappings):
        from dinext_msproject.api import profiles

        profile_id = uuid4().hex
        profiles.save_draft(profile_id, {
            "label": "Synthetic schedule export", "projectType": None, "isDefault": False,
            "profile": draft(*mappings, template=purpose),
        })
        check = profiles.preview(profile_id)
        version = profiles.publish(profile_id, str(uuid4()), check["previewToken"], check["activeRevision"])
        self.assertIn("profileVersion", version, version)
        return profile_id

    def import_schedule(self, *, additional_baseline=False):
        from dinext_msproject.api import mpp
        from dinext_msproject.tests.fixtures import make_project
        from dinext_msproject.tests.test_frappe_mpp_import import _existing_project_fixture

        frappe.set_user("Administrator")
        project = _existing_project_fixture(make_project)
        initial = self.publish_profile("initial-import")
        plan = plan_with_additional_baseline() if additional_baseline else scheduled_plan()
        for state in (plan["onOpen"], plan["recalculated"]):
            section = state["model"]["tasks"][0]
            section["constraint"]["type"] = section["effortDriven"] = None
        import_args = {"project_id": project.name, "source_name": "synthetic-contractor.mpp",
                       "source_base64": base64.b64encode(SOURCE).decode(), "extraction": plan,
                       "profile_id": initial, "compatibility_confirmed": True, "schedule_projection": True,
                       "accept_additional_baseline_loss": additional_baseline}
        checked = mpp.preview_import(**import_args)
        self.assertTrue(checked.get("canCommit"), checked)
        revision = mpp.commit_import(**import_args, preview_token=checked["previewToken"], request_id=str(uuid4()))
        self.assertIn("scheduleRevisionId", revision, revision)
        return project, revision

    def create_dinext_f02(self):
        from dinext_msproject.frappe_schedule import _relation_fields
        from dinext_msproject.tests.fixtures import make_project
        from dinext_msproject.tests.test_frappe_mpp_import import _existing_project_fixture

        frappe.set_user("Administrator")
        relation_fields = _relation_fields()
        if not relation_fields:
            self.skipTest("requires the native Task Relation table")
        project = _existing_project_fixture(make_project)
        calendar = frappe.get_doc({
            "doctype": "Holiday List", "holiday_list_name": f"M15 synthetic holidays {uuid4()}",
            "from_date": "2027-03-01", "to_date": "2027-03-31",
            "holidays": [{"holiday_date": "2027-03-08", "description": "Private holiday description"}],
        }).insert()
        project.holiday_list = calendar.name
        project.expected_start_date = "2027-03-05"
        project.expected_end_date = "2027-03-09"
        project.save()
        first = frappe.get_doc({
            "doctype": "Task", "project": project.name, "subject": "Private first task title",
            "exp_start_date": "2027-03-05", "exp_end_date": "2027-03-05", "expected_time": 4,
        }).insert()
        second = frappe.get_doc({
            "doctype": "Task", "project": project.name, "subject": "Private second task title",
            "exp_start_date": "2027-03-09", "exp_end_date": "2027-03-09", "expected_time": 8,
            relation_fields[0]: [{"predecessor": first.name, "type": "FS (Finish → Start)",
                                  "buffer_days": 0, "is_active": 1}],
        }).insert()
        return project, first, second, calendar

    def test_protected_dinext_f02_freezes_unchanged_native_tasks_and_rechecks_calendar_access(self):
        import frappe.share
        from frappe.permissions import add_user_permission

        from dinext_msproject.api import mpp_export
        from dinext_msproject.exchange import _digest
        from dinext_msproject.frappe_store import FrappeExchangeStore
        from dinext_msproject.tests.test_mpp_native_export import F02_WEEK

        project, first, second, calendar = self.create_dinext_f02()
        profile = self.publish_profile("contractor-export")
        verifier, key, config = self.verifier()
        config["encryption_key"] = Fernet.generate_key().decode()
        roles = [{"role": "Projects User"}, {"role": "MS Project Contractor Exporter"}]
        team_role = None
        if project.meta.has_field("custom_ts_details") and frappe.db.exists("Role", "Dinext_User"):
            roles.append({"role": "Dinext_User"})
            team_role = frappe.get_doc({"doctype": "Project Role", "role_name": f"M15 synthetic role {uuid4()}",
                                        "enabled": 1}).insert().name
        issuer = frappe.get_doc({"doctype": "User", "email": f"msp-m15-issuer-{uuid4().hex}@example.invalid",
                                 "first_name": "Synthetic M15 issuer", "send_welcome_email": 0, "roles": roles}).insert().name
        if team_role:
            project.append("custom_ts_details", {"pt_role": team_role, "pt_participant": issuer,
                                                 "pt_participant_type": "User"}).insert(ignore_permissions=True)
        frappe.share.add("Project", project.name, user=issuer, read=1)
        for task in (first, second):
            frappe.share.add("Task", task.name, user=issuer, read=1)
            add_user_permission("Task", task.name, issuer, applicable_for="Task", hide_descendants=1)

        def current_native_source():
            return [FrappeExchangeStore().revision(project.name),
                    *(frappe.get_doc(doc.doctype, doc.name).as_dict() for doc in (project, first, second, calendar))]

        baseline = current_native_source()
        request = {"project_id": project.name, "request_id": str(uuid4()), "working_week": F02_WEEK,
                   "confirmed_draft": True, "profile_id": profile}
        try:
            with patch.dict(frappe.conf, config):
                frappe.set_user(issuer)
                self.assertEqual(mpp_export.start_dinext_contractor_schedule_export(**{**request, "confirmed_draft": False}),
                                 {"code": "draft_confirmation_required"})
                self.assertEqual(mpp_export.start_dinext_contractor_schedule_export(**request),
                                 {"code": "native_schedule_calendar_forbidden"})
                frappe.set_user("Administrator")
                frappe.share.add("Holiday List", calendar.name, user=issuer, read=1)
                frappe.set_user(issuer)
                frozen = mpp_export.start_dinext_contractor_schedule_export(**request)
                self.assertEqual(frozen.get("status"), "draft", frozen)
                self.assertNotIn("manifest", frozen)
                export_id = frozen["exportId"]
                self.assertEqual(mpp_export.start_dinext_contractor_schedule_export(**request), frozen)
                self.assertEqual(mpp_export.load_contractor_export_manifest(export_id), {"code": "forbidden"})
                frappe.set_user("Administrator")
                self.assertEqual(current_native_source(), baseline)
                stored = frappe.db.get_value("MS Project Export Snapshot", export_id, "manifest_json")
                self.assertNotIn(calendar.name, stored)
                self.assertNotIn(first.name, stored)
                self.assertFalse(frappe.db.exists("MS Project Schedule Revision", {"project": project.name}))
                first.subject = "Native task edited after freeze"
                first.save()
                self.assertNotEqual(FrappeExchangeStore().revision(project.name), baseline[0])

                frappe.set_user(issuer)
                self.assertEqual(mpp_export.start_dinext_contractor_schedule_export(**request), frozen)
                changed_week = deepcopy(F02_WEEK)
                changed_week[4] = [[600, 840]]
                self.assertEqual(
                    mpp_export.start_dinext_contractor_schedule_export(**{**request, "working_week": changed_week}),
                    {"code": "request_id_reused"},
                )

                frappe.set_user(verifier)
                worker = mpp_export.load_contractor_export_manifest(export_id)
                manifest = worker["manifest"]
                self.assertEqual(frozen["manifestSha256"], worker["manifestSha256"])
                self.assertNotIn("Private", manifest)
                snapshot = json.loads(manifest)["snapshot"]
                self.assertEqual([task["schedule"]["start"] for task in snapshot["model"]["tasks"]],
                                 ["2027-03-05T09:00:00", "2027-03-09T09:00:00"])
                signed = signed_output(manifest, key)
                completed = mpp_export.finish_contractor_export(export_id, **signed)
                self.assertEqual(completed.get("source"), {"origin": "dinext", "revision": frozen["sourceRevision"],
                    "calendarSha256": _digest([snapshot["projectCalendar"], snapshot["model"]["weekdays"],
                                               snapshot["model"]["exceptions"]])}, completed)
                frappe.set_user(issuer)
                self.assertEqual(mpp_export.download_contractor_export(export_id).data,
                                 base64.b64decode(signed["artifact_base64"]))
                self.assertEqual(json.loads(mpp_export.download_contractor_export(export_id, "report").data), completed)

                queued = mpp_export.start_dinext_contractor_schedule_export(**{**request, "request_id": str(uuid4())})
                queued_id = queued["exportId"]
                frappe.set_user(verifier)
                queued_manifest = mpp_export.load_contractor_export_manifest(queued_id)["manifest"]
                queued_output = signed_output(queued_manifest, key)

                frappe.set_user("Administrator")
                frappe.share.remove("Holiday List", calendar.name, issuer)
                frappe.set_user(verifier)
                self.assertEqual(mpp_export.load_contractor_export_manifest(queued_id),
                                 {"code": "native_schedule_calendar_forbidden"})
                self.assertEqual(mpp_export.finish_contractor_export(queued_id, **queued_output),
                                 {"code": "native_schedule_calendar_forbidden"})
                frappe.set_user(issuer)
                self.assertEqual(mpp_export.download_contractor_export(export_id),
                                 {"code": "native_schedule_calendar_forbidden"})
                self.assertEqual(mpp_export.start_dinext_contractor_schedule_export(**request),
                                 {"code": "native_schedule_calendar_forbidden"})
        finally:
            frappe.set_user("Administrator")

    def test_automatic_export_rejects_a_desk_session_without_oauth(self):
        from dinext_msproject.api import automatic_mpp_export

        with patch.object(frappe, "get_request_header", return_value=""):
            self.assertEqual(automatic_mpp_export.download(str(uuid4()), "internal-export"),
                             {"code": "mpp_oauth_required"})

    def test_current_download_returns_verified_mpp_without_enqueuing(self):
        from dinext_msproject.api import automatic_mpp_export, mpp_export

        project, _ = self.import_schedule()
        profile = self.publish_profile("internal-export")
        policy = mpp_export._schedule_export_policy(project.name, "internal-export", profile)

        def native(manifest, *, contractor, max_bytes, deadline, return_reference=None):
            self.assertFalse(contractor)
            key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
            return signed_current_output(manifest, key, return_reference=return_reference)

        with (patch.object(automatic_mpp_export, "_require_oauth"),
              patch.object(automatic_mpp_export, "require_probe"),
              patch.object(mpp_export, "_schedule_export_policy", return_value=policy),
              patch.object(automatic_mpp_export, "render_native_mpp", side_effect=native) as render,
              patch.object(frappe.db, "commit"), patch.object(frappe, "enqueue") as enqueue):
            for _ in range(2):
                response = automatic_mpp_export.download_current(project.name)
                self.assertEqual(response.data, SOURCE)
                self.assertIn("attachment;", response.headers["Content-Disposition"])
        enqueue.assert_not_called()
        render.assert_called_once()

    def test_current_download_contains_only_authorized_rows(self):
        from dinext_msproject.api import automatic_mpp_export, mpp_export
        from dinext_msproject.frappe_store import FrappeExchangeStore

        plan = scheduled_plan()
        for phase in ("onOpen", "recalculated"):
            plan[phase]["model"]["dependencies"] = []
        with patch(f"{__name__}.scheduled_plan", return_value=plan):
            project, revision = self.import_schedule()
        profile = self.publish_profile("internal-export")
        policy = mpp_export._schedule_export_policy(project.name, "internal-export", profile)
        excluded = revision["taskIds"]["11"]
        original = FrappeExchangeStore.visible_tasks
        manifests = []
        restricted = False

        def limited(store, project_id, **kwargs):
            rows = original(store, project_id, **kwargs)
            return [row for row in rows if row.task_id != excluded] if restricted else rows

        def native(manifest, *, contractor, max_bytes, deadline, return_reference=None):
            manifests.append(json.loads(manifest))
            key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
            artifact = SOURCE + (b"restricted" if restricted else b"full")
            return signed_current_output(manifest, key, artifact, return_reference=return_reference)

        with (patch.object(automatic_mpp_export, "_require_oauth"), patch.object(automatic_mpp_export, "require_probe"),
              patch.object(automatic_mpp_export, "probe_build", return_value=["fixture-build"]),
              patch.object(FrappeExchangeStore, "visible_tasks", limited),
              patch.object(mpp_export, "_schedule_export_policy", return_value=policy),
              patch.object(automatic_mpp_export, "render_native_mpp", side_effect=native), patch.object(frappe.db, "commit")):
            self.assertEqual(automatic_mpp_export.download_current(project.name).data, SOURCE + b"full")
            restricted = True
            response = automatic_mpp_export.download_current(project.name)
        self.assertEqual(response.data, SOURCE + b"restricted")
        task_ids = [[row["uniqueId"] for row in manifest["snapshot"]["model"]["tasks"]] for manifest in manifests]
        self.assertEqual(task_ids, [[9, 10, 11], [10]])

    def test_current_download_reads_a_supported_native_dinext_graph(self):
        from dinext_msproject.api import automatic_mpp_export, mpp_export

        project, first, second, _ = self.create_dinext_f02()
        frappe.db.set_value("Task", first.name, "expected_time", 8)
        profile = self.publish_profile("internal-export")
        policy = mpp_export._schedule_export_policy(project.name, "internal-export", profile)
        names = []

        def native(manifest, *, contractor, max_bytes, deadline, return_reference=None):
            names.extend(row["name"] for row in json.loads(manifest)["snapshot"]["model"]["tasks"])
            key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
            return signed_current_output(manifest, key, return_reference=return_reference)

        with (patch.object(automatic_mpp_export, "_require_oauth"), patch.object(automatic_mpp_export, "require_probe"),
              patch.object(automatic_mpp_export, "probe_build", return_value=["fixture-build"]),
              patch.object(mpp_export, "_schedule_export_policy", return_value=policy),
              patch.object(automatic_mpp_export, "render_native_mpp", side_effect=native), patch.object(frappe.db, "commit")):
            response = automatic_mpp_export.download_current(project.name)
        self.assertEqual(response.data, SOURCE)
        self.assertEqual(names, [first.subject, second.subject])

    def test_current_download_preserves_the_native_task_tree_and_weekend_dates(self):
        from dinext_msproject.api import automatic_mpp_export, mpp_export

        project, first, second, _ = self.create_dinext_f02()
        group = frappe.get_doc({
            "doctype": "Task", "project": project.name, "subject": "Deployment stage", "is_group": 1,
            "exp_start_date": "2027-03-05", "exp_end_date": "2027-03-09",
        }).insert()
        frappe.db.set_value("Task", first.name, {
            "parent_task": group.name, "exp_start_date": "2027-03-06", "exp_end_date": "2027-03-06",
        })
        frappe.db.set_value("Task", second.name, "parent_task", group.name)
        frappe.db.set_value("Project", project.name, {"expected_end_date": "2027-04-04", "holiday_list": None})
        profile = self.publish_profile("internal-export")
        policy = mpp_export._schedule_export_policy(project.name, "internal-export", profile)
        manifests = []

        def native(manifest, *, contractor, max_bytes, deadline, return_reference=None):
            manifests.append(json.loads(manifest))
            key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
            return signed_current_output(manifest, key, return_reference=return_reference)

        with (patch.object(automatic_mpp_export, "_require_oauth"), patch.object(automatic_mpp_export, "require_probe"),
              patch.object(automatic_mpp_export, "probe_build", return_value=["fixture-build"]),
              patch.object(mpp_export, "_schedule_export_policy", return_value=policy),
              patch.object(automatic_mpp_export, "render_native_mpp", side_effect=native), patch.object(frappe.db, "commit")):
            response = automatic_mpp_export.download_current(project.name)
            repeat = automatic_mpp_export.download_current(project.name)
            self.assertEqual(repeat.data, SOURCE)
        self.assertNotIsInstance(response, dict, response)
        self.assertEqual(response.data, SOURCE)
        manifest, = manifests
        self.assertTrue(manifest["dateOnly"])
        snapshot = manifest["snapshot"]
        rows = {task["name"]: task for task in snapshot["model"]["tasks"]}
        self.assertEqual(set(rows), {group.subject, first.subject, second.subject})
        parent = {row["taskUniqueId"]: row["parentUniqueId"] for row in snapshot["positions"]}
        self.assertEqual(parent[rows[first.subject]["uniqueId"]], rows[group.subject]["uniqueId"])
        self.assertTrue(rows[group.subject]["summary"])
        self.assertEqual(rows[first.subject]["schedule"]["start"][:10], "2027-03-06")
        self.assertEqual(rows[first.subject]["schedule"]["finish"][:10], "2027-03-06")
        self.assertEqual(snapshot["projectFinish"][:10], "2027-03-09")
        self.assertEqual(snapshot["model"]["dependencies"][0]["fromUniqueId"], rows[first.subject]["uniqueId"])

    def test_current_download_rebuilds_if_the_graph_changes_during_verification(self):
        from dinext_msproject.api import automatic_mpp_export, mpp_export

        project, first, _, _ = self.create_dinext_f02()
        frappe.db.set_value("Task", first.name, "expected_time", 8)
        profile = self.publish_profile("internal-export")
        policy = mpp_export._schedule_export_policy(project.name, "internal-export", profile)
        current = automatic_mpp_export.current_schedule_without_matching_revision(project.name)
        updated = deepcopy(current.snapshot)
        updated["model"]["tasks"][0]["name"] = "Changed while Project was verifying"
        rendered_names = []

        def read_snapshot(project_id):
            self.assertEqual(project_id, project.name)
            if rendered_names:
                return current._replace(snapshot=updated, fingerprint="changed")
            return current

        def native(manifest, *, contractor, max_bytes, deadline, return_reference=None):
            name = json.loads(manifest)["snapshot"]["model"]["tasks"][0]["name"]
            rendered_names.append(name)
            artifact = SOURCE + name.encode()
            key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
            return signed_current_output(manifest, key, artifact, return_reference=return_reference)

        with (patch.object(automatic_mpp_export, "_require_oauth"), patch.object(automatic_mpp_export, "require_probe"),
              patch.object(automatic_mpp_export, "probe_build", return_value=["fixture-build"]),
              patch.object(mpp_export, "_schedule_export_policy", return_value=policy),
              patch.object(automatic_mpp_export, "current_schedule_without_matching_revision", side_effect=read_snapshot),
              patch.object(automatic_mpp_export, "render_native_mpp", side_effect=native),
              patch.object(frappe.db, "commit"), patch.object(frappe.db, "rollback")):
            response = automatic_mpp_export.download_current(project.name)
        self.assertEqual(rendered_names, [current.snapshot["model"]["tasks"][0]["name"], "Changed while Project was verifying"])
        self.assertEqual(response.data, SOURCE + b"Changed while Project was verifying")

    def test_conflict_export_can_wait_for_the_project_session_to_close(self):
        from dinext_msproject.api import automatic_mpp_export

        export_id = str(uuid4())
        rendered = ({}, b"MPP", "public key")
        with (patch.object(automatic_mpp_export, "get_job_status", return_value=automatic_mpp_export.JobStatus.STARTED),
              patch.object(automatic_mpp_export, "sleep") as sleep,
              patch.object(automatic_mpp_export, "render_native_mpp",
                           side_effect=[ExchangeError("export_project_busy", 409), rendered]) as render):
            sleep.side_effect = lambda _delay: self.assertEqual(
                automatic_mpp_export._verification_state(export_id, report_busy=True), "waiting_project")
            self.assertEqual(automatic_mpp_export._render_verified_job(export_id, "manifest", contractor=False,
                                                                      max_bytes=20, wait_for_project=True), rendered)
        self.assertEqual(render.call_count, 2)
        sleep.assert_called_once()
        self.assertFalse(frappe.cache.get_value(automatic_mpp_export._busy_key(export_id)))

    def test_automatic_export_queues_one_owned_frozen_job_and_publishes_verified_bytes(self):
        from dinext_msproject.api import automatic_mpp_export

        project, revision = self.import_schedule()
        profile = self.publish_profile("internal-export")
        request = {"project_id": project.name, "request_id": str(uuid4()), "purpose": "internal-export",
                   "source_revision": revision["sourceRevision"], "schedule_revision_id": revision["scheduleRevisionId"],
                   "profile_id": profile}
        owner = frappe.session.user
        seen_manifests = []

        def native(manifest, *, contractor, max_bytes):
            self.assertEqual(frappe.session.user, owner)
            self.assertFalse(contractor)
            self.assertGreaterEqual(max_bytes, len(SOURCE))
            seen_manifests.append(manifest)
            key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
            return signed_output(manifest, key, internal=True)["report"], SOURCE, public_key(key)

        with (patch.object(automatic_mpp_export, "_require_oauth"),
              patch.object(automatic_mpp_export, "require_probe"),
              patch.object(automatic_mpp_export, "render_native_mpp", side_effect=native),
              patch.object(frappe, "enqueue") as enqueue):
            issued = automatic_mpp_export.start(**request)
            export_id = issued["exportId"]
            self.assertNotIn("manifest", issued)
            self.assertTrue(enqueue.call_args.kwargs["enqueue_after_commit"])
            first_enqueue = enqueue.call_args
            self.assertEqual(automatic_mpp_export.download(export_id, "internal-export"), {"code": "export_not_ready"})
            self.assertEqual(automatic_mpp_export.retry(export_id, "internal-export")["exportId"], export_id)
            self.assertEqual(enqueue.call_args, first_enqueue)
            # The runner's transaction release is a no-op in this fixture to preserve test data.
            with patch.object(frappe.db, "commit"):
                with patch.object(automatic_mpp_export, "render_native_mpp",
                                  side_effect=ExchangeError("export_project_busy", 409)):
                    automatic_mpp_export.verify_job(export_id, "internal-export")
                self.assertEqual(automatic_mpp_export.status(export_id, "internal-export"), {"state": "waiting_project"})
                automatic_mpp_export.verify_job(export_id, "internal-export")
                automatic_mpp_export.verify_job(export_id, "internal-export")
            self.assertEqual(automatic_mpp_export.status(export_id, "internal-export"), {"state": "ready"})
            payload = automatic_mpp_export.download(export_id, "internal-export")
            receipt = automatic_mpp_export.download(export_id, "internal-export", "report").json
            self.assertEqual(payload.data, SOURCE)
            self.assertEqual(receipt["scheduleRevisionId"], revision["scheduleRevisionId"])
            self.assertEqual(len(seen_manifests), 1)
            self.assertEqual(automatic_mpp_export.start(**request)["exportId"], export_id)
            self.assertEqual(enqueue.call_count, 2)

            current_request = {key: value for key, value in request.items()
                               if key not in ("source_revision", "schedule_revision_id", "request_id")}
            ready = automatic_mpp_export.start(**current_request, request_id=str(uuid4()), download_if_ready=True)
            self.assertEqual(ready.status_code, 200)
            self.assertEqual(ready.data, SOURCE)
            self.assertIn("attachment;", ready.headers["Content-Disposition"])
            self.assertEqual(enqueue.call_count, 2)

            other_profile = self.publish_profile("internal-export")
            pending_request = {**current_request, "profile_id": other_profile, "download_if_ready": True}
            pending = automatic_mpp_export.start(**pending_request, request_id=str(uuid4()))
            self.assertNotEqual(pending["exportId"], export_id)
            resumed = automatic_mpp_export.start(**pending_request, request_id=str(uuid4()))
            self.assertEqual(resumed["exportId"], pending["exportId"])
            self.assertEqual(len(seen_manifests), 1)

    def test_current_export_delivers_the_already_authorized_artifact(self):
        from dinext_msproject.api import automatic_mpp_export, mpp_export

        project, _ = self.import_schedule()
        profile = self.publish_profile("internal-export")
        policy = mpp_export._schedule_export_policy(project.name, "internal-export", profile)
        key = rsa.generate_private_key(public_exponent=65537, key_size=2048)

        def native(manifest, *, contractor, max_bytes, deadline, return_reference=None):
            self.assertFalse(contractor)
            self.assertGreaterEqual(max_bytes, len(SOURCE))
            return signed_current_output(manifest, key, return_reference=return_reference)

        with (patch.object(automatic_mpp_export, "_require_oauth"),
              patch.object(automatic_mpp_export, "require_probe"),
              patch.object(mpp_export, "_schedule_export_policy", return_value=policy),
              patch.object(automatic_mpp_export, "render_native_mpp", side_effect=native) as render,
              patch.object(mpp_export, "_verified_job", wraps=mpp_export._verified_job) as authorize,
              patch.object(frappe.db, "commit")):
            first = automatic_mpp_export.download_current(project.name)
            self.assertNotIsInstance(first, dict, first)
            self.assertEqual(first.status_code, 200)
            self.assertEqual(first.data, SOURCE)
            self.assertEqual(authorize.call_count, 2)

            authorize.reset_mock()
            repeat = automatic_mpp_export.download_current(project.name)
            self.assertEqual(repeat.status_code, 200)
            self.assertEqual(repeat.data, SOURCE)
            self.assertEqual(authorize.call_count, 1)
        render.assert_called_once()

    def test_protected_internal_export_keeps_frozen_schedule_and_rechecks_download_access(self):
        from dinext_msproject.api import mpp_export

        project, revision = self.import_schedule(additional_baseline=True)
        profile = self.publish_profile("internal-export")
        verifier, key, config = self.verifier(purpose="internal")
        external_verifier, _, external_config = self.verifier()
        request = {"project_id": project.name, "request_id": str(uuid4()), "source_revision": revision["sourceRevision"],
                   "schedule_revision_id": revision["scheduleRevisionId"], "profile_id": profile}
        start = mpp_export.start_internal_schedule_export

        with patch.dict(frappe.conf, {**config, **external_config}):
            context = self.export_context(project.name)
            self.assertEqual(context["purposes"], ["internal-export"])
            self.assertEqual(context["revision"]["id"], request["schedule_revision_id"])
            self.assertEqual(context["revision"]["sourceRevision"], request["source_revision"])
            self.assertEqual(context["recentJobs"], [])
            started = start(**request)
            self.assertIn("exportId", started, started)
            self.assertNotIn("manifest", started)
            self.assertEqual(started, start(**request))
            job = started["exportId"]
            self.assertEqual(self.export_context(project.name)["recentJobs"][0]["state"], "pending")
            self.assertEqual(mpp_export.download_internal_export(job), {"code": "export_not_ready"})
            self.assertEqual(mpp_export.load_internal_export_manifest(job), {"code": "forbidden"})
            task = frappe.get_doc("Task", revision["taskIds"]["10"])
            task.subject = "Updated following the export request"
            task.save()
            self.assertEqual(started, start(**request))
            self.assertEqual(start(**{**request, "schedule_revision_id": str(uuid4())}), {"code": "request_id_reused"})

            try:
                frappe.set_user(external_verifier)
                self.assertEqual(mpp_export.load_internal_export_manifest(job), {"code": "forbidden"})
                self.assertEqual(mpp_export.load_contractor_export_manifest(job), {"code": "export_not_found"})
                frappe.set_user(verifier)
                worker = mpp_export.load_internal_export_manifest(job)
                self.assertEqual(worker.get("manifestSha256"), started["manifestSha256"], worker)
                self.assertNotIn(task.subject, worker["manifest"])
                output = signed_output(worker["manifest"], key, internal=True)
                self.assertEqual(mpp_export.download_internal_export(job), {"code": "forbidden"})
                self.assertEqual(mpp_export.finish_internal_export(job, **signed_output(worker["manifest"], key)),
                                 {"code": "invalid_export_verification"})
                completed = mpp_export.finish_internal_export(job, **output)
                self.assertEqual(completed, {"exportId": job, "state": "ready", "artifactSha256": hashlib.sha256(SOURCE).hexdigest()})
                self.assertEqual(completed, mpp_export.finish_internal_export(job, **output))
                replacement = signed_output(worker["manifest"], key, SOURCE + b"X", internal=True)
                self.assertEqual(mpp_export.finish_internal_export(job, **replacement), {"code": "export_already_finalized"})
            finally:
                frappe.set_user("Administrator")

            download = mpp_export.download_internal_export(job)
            self.assertEqual(download.data, SOURCE)
            self.assertEqual(download.headers["Cache-Control"], "private, no-store")
            receipt = mpp_export.download_internal_export(job, part="report").json
            context = self.export_context(project.name)
            self.assertIsNone(context["revision"])
            self.assertEqual(context["recentJobs"][0]["exportId"], job)
            self.assertEqual(context["recentJobs"][0]["state"], "ready")
            self.assertEqual(receipt["artifactSha256"], completed["artifactSha256"])
            self.assertEqual(receipt["scheduleRevisionId"], revision["scheduleRevisionId"])
            self.assertEqual(receipt["profile"]["profileId"], profile)
            self.assertIn("additionalBaselines", receipt["omittedFields"])
            self.assertEqual(receipt["warnings"], ["additional_baseline_in_source_only"])
            row = frappe.db.get_value("MS Project Export Snapshot", job, ["manifest_json", "receipt_ciphertext"], as_dict=True)
            self.assertNotEqual(row.manifest_json, worker["manifest"])
            self.assertNotIn(receipt["artifactSha256"], row.receipt_ciphertext)
            frappe.db.set_value("File", revision["sourceFileId"], "is_private", 0)
            self.assertEqual(mpp_export.download_internal_export(job), {"code": "schedule_source_forbidden"})
            unavailable, = self.export_context(project.name)["recentJobs"]
            self.assertEqual((unavailable["state"], unavailable["code"]), ("unavailable", "schedule_source_forbidden"))

    def test_current_role_and_published_profile_guard_frozen_retry(self):
        from dinext_msproject.api.mpp_export import start_contractor_schedule_export, start_schedule_export

        project, revision = self.import_schedule()
        role = "MS Project Contractor Exporter"
        admin = frappe.get_doc("User", "Administrator")
        admin.remove_roles(role)
        external = self.publish_profile("contractor-export")
        internal = self.publish_profile("internal-export")
        mapped = self.publish_profile("contractor-export", mapping(field="subject", direction="export"))

        args = {"project_id": project.name, "request_id": str(uuid4()), "source_revision": revision["sourceRevision"],
                "schedule_revision_id": revision["scheduleRevisionId"], "profile_id": external}
        forbidden = {"code": "forbidden"}
        self.assertEqual(start_contractor_schedule_export(**args, confirmed_draft=True), forbidden)
        admin.add_roles(role)
        self.assertEqual(start_contractor_schedule_export(**args), {"code": "draft_confirmation_required"})
        with patch.dict(frappe.conf, {"ms_project_contractor_verifier_public_key": "incomplete"}):
            self.assertEqual(start_contractor_schedule_export(**args, confirmed_draft=True), {"code": "export_verifier_unconfigured"})
        with patch.dict(frappe.conf, {"ms_project_contractor_verifier_user": "msp-verifier@example.invalid"}):
            self.assertEqual(start_contractor_schedule_export(**args, confirmed_draft=True), {"code": "export_verifier_unconfigured"})
        self.assertEqual(start_contractor_schedule_export(**{**args, "profile_id": internal}, confirmed_draft=True),
                         {"code": "profile_not_available"})
        self.assertEqual(start_contractor_schedule_export(**{**args, "profile_id": mapped}, confirmed_draft=True),
                         {"code": "unsupported_schedule_profile"})
        self.assertEqual(start_contractor_schedule_export(**{**args, "schedule_revision_id": str(uuid4())}, confirmed_draft=True),
                         {"code": "schedule_revision_not_found"})
        self.assertFalse(frappe.db.exists("MS Project Export Snapshot", {"project": project.name}))

        frozen = start_contractor_schedule_export(**args, confirmed_draft=True)
        self.assertIn("manifest", frozen, frozen)
        self.assertEqual(frozen["manifestSha256"], hashlib.sha256(frozen["manifest"].encode()).hexdigest())
        self.assertEqual(frozen["policy"]["profileId"], external)
        self.assertEqual(json.loads(frozen["manifest"])["kind"], "contractor-schedule")
        from dinext_msproject.api.mpp_export import download_contractor_export, load_contractor_export_manifest

        self.assertEqual(load_contractor_export_manifest(frozen["exportId"]), {"code": "export_verifier_unconfigured"})
        self.assertEqual(download_contractor_export(frozen["exportId"]), {"code": "export_verifier_unconfigured"})
        self.assertEqual(start_contractor_schedule_export(**args, confirmed_draft=True), frozen)
        self.assertEqual(start_schedule_export(**{**args, "profile_id": internal}), {"code": "request_id_reused"})
        self.assertEqual(frappe.db.count("MS Project Export Snapshot", {"project": project.name}), 1)
        admin.remove_roles(role)
        self.assertEqual(start_contractor_schedule_export(**args, confirmed_draft=True), forbidden)

    def test_saved_export_checks_the_current_task_of_a_bound_assignment(self):
        from datetime import date

        from dinext_msproject import frappe_schedule
        from dinext_msproject.api import mpp_export
        from dinext_msproject.frappe_store import FrappeExchangeStore
        from dinext_msproject.tests.test_assignment_capacity import TestAssignmentCapacity
        from dinext_msproject.tests.test_managed_assignment import TestManagedAssignment

        if "project_workload_assignment" not in frappe.get_installed_apps():
            self.skipTest("requires the Dinext assignment app")

        fixture = TestAssignmentCapacity()
        day = date(2030, 6, 10)
        project_id, manager, tasks, role = fixture._fixture(day)
        profile = self.publish_profile("internal-export")
        initial_id = TestManagedAssignment()._minute_revision(project_id, tasks, manager, day, profile)
        schedule, source_file = frappe_schedule._read_revision(project_id, initial_id, lock=False)
        assignment = fixture._save(tasks[0], manager, role, day, 2)
        doctype = frappe_schedule.WORKLOAD_ASSIGNMENT
        version = str(frappe.db.get_value(doctype, assignment, "modified"))
        bindings = {"1": {"assignmentId": assignment, "taskUid": 1, "version": version}}
        schedule["assignmentBindings"] = bindings
        for phase in ("stored", "recalculated"):
            model = schedule[phase]["model"]
            model["assignments"] = [{"uniqueId": 1, "taskUniqueId": 1, "resourceUniqueId": 1,
                                     "units": 2 / 7, "workMinutes": 120, "actualWorkMinutes": 0}]
            model["tasks"][0]["progress"]["workMinutes"] = 120
        store = FrappeExchangeStore()
        native = frappe_schedule._check_scope(
            store, store.read_project(project_id), schedule["taskIds"], lock=False, assignment_bindings=bindings,
        )
        revision = frappe_schedule._insert_revision(project_id, source_file, store.revision(project_id), native, schedule)
        verifier, key, config = self.verifier(purpose="internal")
        request = {"project_id": project_id, "request_id": str(uuid4()), "profile_id": profile,
                   "schedule_revision_id": revision["scheduleRevisionId"], "source_revision": revision["sourceRevision"],
                   "use_saved_revision": True}

        frappe.db.set_value(doctype, assignment, "wl_value", 3)
        self.assertNotEqual(str(frappe.db.get_value(doctype, assignment, "modified")), version)
        with patch.dict(frappe.conf, config):
            job = mpp_export.start_internal_schedule_export(**request)
            self.assertIn("exportId", job, job)
            export_id = job["exportId"]
            try:
                frappe.set_user(verifier)
                worker = mpp_export.load_internal_export_manifest(export_id)
                self.assertIn("manifest", worker, worker)
                assignments = json.loads(worker["manifest"])["snapshot"]["model"]["assignments"]
                self.assertEqual([row["workMinutes"] for row in assignments], [120])
                self.assertEqual(mpp_export.finish_internal_export(
                    export_id, **signed_output(worker["manifest"], key, internal=True))["state"], "ready")
            finally:
                frappe.set_user("Administrator")
            self.assertEqual(mpp_export.download_internal_export(export_id).data, SOURCE)

            get_fields = frappe_schedule.get_permitted_fields

            def without_assignment_hours(record_type, **kwargs):
                fields = get_fields(record_type, **kwargs)
                return [field for field in fields if record_type != doctype or field != "wl_value"]

            denied = {"code": "assignment_not_accessible"}
            with patch.object(frappe_schedule, "get_permitted_fields", side_effect=without_assignment_hours):
                self.assertEqual(mpp_export.download_internal_export(export_id), denied)
                with self.assertRaisesRegex(ExchangeError, "assignment_not_accessible"):
                    frappe_schedule.revision_schedule(project_id, revision["scheduleRevisionId"], frozen_export=True)

            frappe.db.set_value(doctype, assignment, "task", tasks[1])
            context = self.export_context(project_id)
            self.assertNotIn(revision["scheduleRevisionId"], [row["id"] for row in context.get("savedRevisions", [])])
            self.assertEqual(mpp_export.start_internal_schedule_export(**request), denied)
            self.assertEqual(mpp_export.download_internal_export(export_id), denied)
            self.assertEqual(mpp_export.download_internal_export(export_id, "report"), denied)
            try:
                frappe.set_user(verifier)
                self.assertEqual(mpp_export.load_internal_export_manifest(export_id), denied)
            finally:
                frappe.set_user("Administrator")

    def test_verified_worker_seals_manifest_and_result_and_rechecks_issuer_revocation(self):
        from frappe.client import get as get_document
        from frappe.client import set_value as set_document_value

        from dinext_msproject.api import mpp_export, profiles
        from dinext_msproject.mpp_export import export_job_binding, open_export_value

        project, revision = self.import_schedule()
        role = "MS Project Contractor Exporter"
        admin = frappe.get_doc("User", "Administrator")
        admin.add_roles(role)
        profile_id = self.publish_profile("contractor-export")
        verifier, key, config = self.verifier()
        with patch.dict(frappe.conf, config):
            frozen = mpp_export.start_contractor_schedule_export(project.name, str(uuid4()), revision["scheduleRevisionId"],
                                                                 revision["sourceRevision"], True, profile_id)
            self.assertIn("exportId", frozen, frozen)
            self.assertNotIn("manifest", frozen)
            args = {"export_id": frozen["exportId"]}
            self.assertEqual(mpp_export.download_contractor_export(**args), {"code": "export_not_ready"})
            self.assertEqual(mpp_export.load_contractor_export_manifest(**args), {"code": "forbidden"})

            task = frappe.get_doc("Task", revision["taskIds"]["10"])
            task.subject = "Updated synthetic work"
            task.save()
            profile = profiles.get_profile(profile_id)
            changed = profiles.save_draft(profile_id, {"label": "Updated label", "isDefault": False, "projectType": None,
                                                       "profile": profile["profile"]}, profile["draftRevision"])
            self.assertEqual(changed["label"], "Updated label")
            check = profiles.preview(profile_id)
            published = profiles.publish(profile_id, str(uuid4()), check["previewToken"], check["activeRevision"])
            self.assertEqual(published["profileVersion"], 2)

            admin.remove_roles(role)
            frappe.set_user(verifier)
            self.assertEqual(mpp_export.load_contractor_export_manifest(**args), {"code": "forbidden"})
            frappe.set_user("Administrator")
            admin.add_roles(role)
            frappe.set_user(verifier)
            self.assertFalse(frappe.has_permission("Project", "read", doc=project.name))
            self.assertEqual(mpp_export.load_contractor_export_manifest(export_id="0" * 64), {"code": "export_not_found"})
            received = mpp_export.load_contractor_export_manifest(**args)
            self.assertEqual(received.get("manifestSha256"), frozen["manifestSha256"], received)
            self.assertEqual(frappe.session.user, verifier)
            output = signed_output(received["manifest"], key)
            frappe.set_user("Administrator")
            self.assertEqual(mpp_export.finish_contractor_export(**args, **output), {"code": "forbidden"})
            admin.remove_roles(role)
            frappe.set_user(verifier)
            self.assertEqual(mpp_export.finish_contractor_export(**args, **output), {"code": "forbidden"})
            frappe.set_user("Administrator")
            admin.add_roles(role)
            frappe.set_user(verifier)
            unsigned = {name: value for name, value in output["report"].items() if name != "signature"}
            self.assertEqual(mpp_export.finish_contractor_export(**args, **{**output, "report": unsigned}),
                             {"code": "invalid_export_verification"})
            completed = mpp_export.finish_contractor_export(**args, **output)
            self.assertIn("artifactSha256", completed, completed)
            self.assertEqual(completed, mpp_export.finish_contractor_export(**args, **output))
            replacement = signed_output(received["manifest"], key, SOURCE + b"X")
            self.assertEqual(mpp_export.finish_contractor_export(**args, **replacement), {"code": "export_already_finalized"})
            self.assertEqual(mpp_export.download_contractor_export(**args), {"code": "forbidden"})
            frappe.set_user("Administrator")
            download = mpp_export.download_contractor_export(**args)
            report = mpp_export.download_contractor_export(**args, part="report")
            self.assertEqual(download.data, SOURCE)
            self.assertEqual(download.headers["Cache-Control"], "private, no-store")
            receipt = report.json
            self.assertEqual(receipt["profile"]["profileVersion"], 1)
            self.assertEqual(receipt["status"], "draft")
            self.assertEqual(receipt["composition"]["tasks"], 3)
            row = frappe.db.get_value("MS Project Export Snapshot", args["export_id"], ["receipt_ciphertext", "policy_json"], as_dict=True)
            binding = export_job_binding(args["export_id"], "Administrator", project.name, revision["sourceRevision"],
                                         json.loads(row.policy_json))
            stored = json.loads(open_export_value(frappe.conf.encryption_key, binding, "receipt", row.receipt_ciphertext))
            self.assertEqual(stored["aliases"]["tasks"], {"1": 9, "2": 10, "3": 11})
            self.assertNotIn(task.subject, report.get_data(as_text=True))
            self.assertNotIn(project.name, report.get_data(as_text=True))
            self.assertNotIn(revision["scheduleRevisionId"], report.get_data(as_text=True))
            self.assertFalse(frappe.db.exists("File", {"attached_to_doctype": "MS Project Export Snapshot", "attached_to_name": args["export_id"]}))

            admin.remove_roles(role)
            self.assertEqual(mpp_export.download_contractor_export(**args), {"code": "forbidden"})
            generic = get_document("MS Project Export Snapshot", args["export_id"])
            self.assertNotEqual(generic["artifact_ciphertext"], base64.b64encode(SOURCE).decode())
            self.assertNotIn(completed["artifactSha256"], generic["receipt_ciphertext"])
            self.assertNotIn("contractor-schedule", generic["manifest_json"])
            admin.add_roles(role)
            forged_policy = {**json.loads(generic["policy_json"]), "profileVersion": 2}
            set_document_value("MS Project Export Snapshot", args["export_id"], "policy_json", json.dumps(forged_policy))
            self.assertEqual(mpp_export.download_contractor_export(**args), {"code": "export_artifact_corrupt"})
            set_document_value("MS Project Export Snapshot", args["export_id"], "policy_json", generic["policy_json"])
            different_type = frappe.get_doc({"doctype": "Project Type", "project_type": f"Synthetic F14 {uuid4()}"}).insert()
            current = profiles.get_profile(profile_id)
            profiles.save_draft(profile_id, {"label": "Restricted project type", "isDefault": False, "projectType": different_type.name,
                                             "profile": current["profile"]}, current["draftRevision"])
            narrowed_check = profiles.preview(profile_id)
            narrowed = profiles.publish(profile_id, str(uuid4()), narrowed_check["previewToken"], narrowed_check["activeRevision"])
            self.assertEqual(narrowed.get("profileVersion"), 3, narrowed)
            self.assertEqual(mpp_export.download_contractor_export(**args), {"code": "export_profile_changed"})
            admin.remove_roles(role)

    def test_external_only_exporter_cannot_use_internal_export_or_another_actors_result(self):
        import frappe.share
        from frappe.permissions import add_user_permission

        from dinext_msproject.api import mpp_export
        from dinext_msproject.frappe_store import FrappeExchangeStore

        project, revision = self.import_schedule()
        external = self.publish_profile("contractor-export")
        internal = self.publish_profile("internal-export")
        role = "MS Project Contractor Exporter"
        actors = []
        predecessor = revision["taskIds"]["10"]
        team_role = None
        if project.meta.has_field("custom_ts_details") and frappe.db.exists("Role", "Dinext_User"):
            team_role = frappe.get_doc({"doctype": "Project Role", "role_name": f"Synthetic MPP participant {uuid4()}",
                                        "enabled": 1}).insert().name
        for _ in range(2):
            roles = [{"role": role}, {"role": "Projects User"}]
            if team_role:
                roles.append({"role": "Dinext_User"})
            user = frappe.get_doc({"doctype": "User", "email": f"msp-export-{uuid4().hex}@example.invalid",
                                   "first_name": "Synthetic MPP exporter", "send_welcome_email": 0,
                                   "roles": roles}).insert()
            if team_role:
                project.append("custom_ts_details", {"pt_role": team_role, "pt_participant": user.name,
                                                      "pt_participant_type": "User"}).insert(ignore_permissions=True)
            frappe.share.add("Project", project.name, user=user.name, read=1)
            frappe.share.add("File", revision["sourceFileId"], user=user.name, read=1)
            for task_id in revision["taskIds"].values():
                if actors or task_id != predecessor:
                    frappe.share.add("Task", task_id, user=user.name, read=1)
                    if not actors:
                        add_user_permission("Task", task_id, user.name, applicable_for="Task", hide_descendants=1)
            actors.append(user.name)

        request = {"project_id": project.name, "request_id": str(uuid4()), "source_revision": revision["sourceRevision"],
                   "schedule_revision_id": revision["scheduleRevisionId"]}
        try:
            frappe.set_user(actors[0])
            self.assertEqual(mpp_export.start_schedule_export(**request, profile_id=internal), {"code": "forbidden"})
            self.assertEqual({row.task_id for row in FrappeExchangeStore().visible_tasks(project.name)},
                             set(revision["taskIds"].values()) - {predecessor})
            self.assertEqual(mpp_export.start_contractor_schedule_export(**request, profile_id=external, confirmed_draft=True),
                             {"code": "schedule_scope_incomplete"})
            frappe.set_user("Administrator")
            frappe.share.add("Task", predecessor, user=actors[0], read=1)
            add_user_permission("Task", predecessor, actors[0], applicable_for="Task", hide_descendants=1)
            frappe.set_user(actors[0])
            self.assertEqual({row.task_id for row in FrappeExchangeStore().visible_tasks(project.name)}, set(revision["taskIds"].values()))
            self.assertEqual(mpp_export.start_schedule_export(**request, profile_id=internal), {"code": "forbidden"})
            with patch.dict(frappe.conf, {"ms_project_contractor_verifier_user": None,
                                         "ms_project_contractor_verifier_public_key": None}):
                result = mpp_export.start_contractor_schedule_export(**request, profile_id=external,
                                                                    confirmed_draft=True, require_verified=True)
                self.assertEqual(result, {"code": "export_verifier_unconfigured"})
                result = mpp_export.start_contractor_schedule_export(**request, profile_id=external,
                                                                    confirmed_draft=True, use_saved_revision=True)
                self.assertEqual(result, {"code": "export_verifier_unconfigured"})
            frappe.set_user("Administrator")
            verifier, key, config = self.verifier()
            with patch.dict(frappe.conf, config):
                frappe.set_user(actors[0])
                self.assertEqual(self.export_context(project.name)["purposes"], ["contractor-export"])
                frozen = mpp_export.start_contractor_schedule_export(**request, profile_id=external, confirmed_draft=True,
                                                                    require_verified=True)
                self.assertIn("exportId", frozen, frozen)
                self.assertNotIn("manifest", frozen)
                frappe.set_user("Administrator")
                frappe.db.set_value("Task", predecessor, "subject", "Changed after the protected export request")
                frappe.set_user(actors[0])
                self.assertEqual(mpp_export.start_contractor_schedule_export(**request, profile_id=external,
                                                                             confirmed_draft=True, require_verified=True), frozen)
                context = self.export_context(project.name)
                self.assertIsNone(context["revision"])
                saved, = context["savedRevisions"]
                self.assertEqual((saved["id"], saved["purposes"]), (revision["scheduleRevisionId"], ["contractor-export"]))
                selected = mpp_export.start_contractor_schedule_export(
                    **{**request, "request_id": str(uuid4())}, profile_id=external, confirmed_draft=True, use_saved_revision=True,
                )
                self.assertEqual(selected.get("scheduleRevisionId"), saved["id"], selected)
                self.assertNotIn("manifest", selected)
                frappe.set_user(verifier)
                manifest = mpp_export.load_contractor_export_manifest(frozen["exportId"])
                self.assertIn("manifest", manifest, manifest)
                completed = mpp_export.finish_contractor_export(frozen["exportId"], **signed_output(manifest["manifest"], key))
                self.assertIn("artifactSha256", completed, completed)
                saved_manifest = mpp_export.load_contractor_export_manifest(selected["exportId"])
                self.assertEqual(saved_manifest.get("manifestSha256"), selected["manifestSha256"], saved_manifest)
                frappe.set_user(actors[1])
                self.assertEqual(self.export_context(project.name)["recentJobs"], [])
                self.assertEqual(mpp_export.download_contractor_export(frozen["exportId"]), {"code": "export_not_found"})
        finally:
            frappe.set_user("Administrator")
