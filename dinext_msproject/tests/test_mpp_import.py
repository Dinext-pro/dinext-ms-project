import base64
import unittest
from copy import deepcopy
from hashlib import sha256

from dinext_msproject import mpp_import
from dinext_msproject.exchange import ExchangeError

SOURCE = bytes.fromhex("d0cf11e0a1b11ae1") + bytes(504)


def extraction():
    task = {
        "uniqueId": 9, "name": "Подготовка", "wbs": "1", "outlineLevel": 1,
        "manual": True, "summary": False, "milestone": False, "type": 0,
        "effortDriven": False, "calendar": None,
        "schedule": {"start": None, "finish": None, "durationMinutes": None, "critical": None,
                     "totalSlackMinutes": None, "freeSlackMinutes": None},
        "baseline": {"start": None, "finish": None, "workMinutes": 0},
        "progress": {"workMinutes": 0, "actualWorkMinutes": 0, "percentComplete": 0, "percentWorkComplete": 0},
        "constraint": {"type": 0, "date": None, "deadline": None},
    }
    snapshot = {
        "title": "Демонстрационный график", "projectStart": "2027-03-09T09:00:00", "projectFinish": None,
        "scheduleFromStart": True, "projectCalendar": "Standard",
        "positions": [{"taskUniqueId": 9, "rowId": 1, "parentUniqueId": None}],
        "model": {"tasks": [task], "dependencies": [], "resources": [], "assignments": [], "statusDate": None,
                  "weekdays": [
                      {"calendar": "Standard", "day": day, "working": day not in (1, 7), "start1": 480,
                       "finish1": 720, "start2": 780, "finish2": 1020} for day in range(1, 8)
                  ], "exceptions": []},
    }
    return {
        "schemaVersion": 1, "status": "compatibility_review_required", "sourceSha256": sha256(SOURCE).hexdigest(),
        "format": "MSProject.MPP14", "nativeFormat": "MSProject.MPP", "authorVersion": None, "readOnly": True,
        "inspectionCopyUnchanged": True, "calculationBeforeOpen": "manual", "calculationAfterOpen": "explicit",
        "failure": None, "hResult": None,
        "reader": {"edition": None, "version": "16.0", "build": "19426", "architecture": "x64",
                   "editionConfirmed": False},
        "onOpen": snapshot, "recalculated": deepcopy(snapshot), "issues": [], "scheduleDifferences": [],
    }


def effective_profile():
    return {"profileId": "import-test", "profileVersion": 1, "templateVersion": 1, "profileHash": "1" * 64,
            "rulesVersion": "2" * 64, "catalogs": {}, "profile": {"mappings": []}}


class TestMppImport(unittest.TestCase):
    def test_source_digest_is_calculated_from_original_bytes(self):
        content = base64.b64encode(SOURCE).decode()
        expected = extraction()["sourceSha256"]
        self.assertEqual(mpp_import.decode_source(content, "График.mpp", expected, max_bytes=512), SOURCE)
        modified = base64.b64encode(SOURCE[:-1] + b"1").decode()
        with self.assertRaisesRegex(ExchangeError, "source_digest_mismatch"):
            mpp_import.decode_source(modified, "График.mpp", expected, max_bytes=512)
        with self.assertRaisesRegex(ExchangeError, "source_too_large"):
            mpp_import.decode_source(content, "График.mpp", expected, max_bytes=511)
        with self.assertRaisesRegex(ExchangeError, "invalid_source_name"):
            mpp_import.decode_source(content, "../График.mpp", expected, max_bytes=512)
        self.assertTrue(mpp_import.has_native_header(SOURCE))
        self.assertFalse(mpp_import.has_native_header(b"<Project>Renamed XML</Project>" * 24))

    def test_preserves_native_uid_and_reports_an_unscheduled_draft(self):
        report, tasks = mpp_import.review(extraction(), effective_profile(), {}, compatibility_confirmed=True)
        self.assertEqual(report["counts"], {"sections": 0, "tasks": 1, "milestones": 0, "dependencies": 0,
                                          "calendars": 1, "resources": 0, "assignments": 0})
        self.assertEqual(report["issues"], [])
        self.assertEqual(tasks, {9: {"subject": "Подготовка"}})
        self.assertEqual(report["title"], "Демонстрационный график")
        self.assertEqual(report["tasks"], [{"taskUniqueId": 9, "name": "Подготовка", "kind": "task",
                                           "wbs": "1", "rowId": 1, "parentUniqueId": None,
                                           "stored": {"start": None, "finish": None},
                                           "recalculated": {"start": None, "finish": None},
                                           "baseline": {"start": None, "finish": None, "workMinutes": 0},
                                           "progress": {"workMinutes": 0, "actualWorkMinutes": 0,
                                                        "percentComplete": 0, "percentWorkComplete": 0},
                                           "recalculatedProgress": {"workMinutes": 0, "actualWorkMinutes": 0,
                                                                    "percentComplete": 0, "percentWorkComplete": 0}}])

    def test_empty_actual_dates_do_not_make_an_unscheduled_draft_unsupported(self):
        plan = extraction()
        for phase in ("onOpen", "recalculated"):
            plan[phase]["model"]["tasks"][0]["progress"]["actualDates"] = {"start": None, "finish": None}
        report, tasks = mpp_import.review(plan, effective_profile(), {}, compatibility_confirmed=True)
        self.assertEqual(report["issues"], [])
        self.assertEqual(tasks, {9: {"subject": "Подготовка"}})
        self.assertEqual(report["tasks"][0]["progress"]["actualDates"], {"start": None, "finish": None})

    def test_rejects_malformed_actual_date_data(self):
        for actual_dates in (
            None,
            [],
            {"start": None},
            {"start": None, "finish": None, "notes": "Not in the contract"},
            {"start": True, "finish": None},
            {"start": "2027-02-29T09:00:00", "finish": None},
            {"start": None, "finish": "2027-03-09T09:00:00+03:00"},
            {"start": "2027-03-09T09:00:00.000000١", "finish": None},
            {"start": "2027-03-09", "finish": None},
        ):
            with self.subTest(actual_dates=actual_dates), self.assertRaisesRegex(ExchangeError, "invalid_mpp_extraction"):
                plan = extraction()
                for phase in ("onOpen", "recalculated"):
                    plan[phase]["model"]["tasks"][0]["progress"]["actualDates"] = actual_dates
                mpp_import.review(plan, effective_profile(), {}, compatibility_confirmed=True)

    def test_recalculates_comparison_from_both_snapshots_and_blocks_shift(self):
        plan = extraction()
        plan["onOpen"]["model"]["tasks"][0]["schedule"]["start"] = "2027-03-09T09:00:00"
        plan["recalculated"]["model"]["tasks"][0]["schedule"]["start"] = "2027-03-09T10:35:00"
        report, _tasks = mpp_import.review(plan, effective_profile(), {}, compatibility_confirmed=True)
        issue = next(issue for issue in report["issues"] if issue["code"] == "source_schedule_changed")
        self.assertEqual(issue["object"], {"type": "task", "id": 9})
        self.assertEqual(issue["severity"], "block")
        self.assertEqual(issue["field"], "start")
        self.assertEqual(issue["source"], "2027-03-09T09:00:00")
        self.assertEqual(issue["expected"], "2027-03-09T10:35:00")
        self.assertEqual(issue["minutesDelta"], 95)

    def test_native_missing_schedule_is_only_a_warning_for_an_unscheduled_task(self):
        plan = extraction()
        plan["status"] = "unsupported_model"
        plan["issues"] = [{"code": "incomplete_task_schedule", "taskUniqueId": 9, "resourceUniqueId": None,
                           "assignmentUniqueId": None, "calendar": None}]
        report, _tasks = mpp_import.review(plan, effective_profile(), {}, compatibility_confirmed=True)
        self.assertEqual([(item["code"], item["severity"]) for item in report["issues"]],
                         [("source_task_unscheduled", "warning")])
        plan["onOpen"]["model"]["tasks"][0]["schedule"]["start"] = "2027-03-09T09:00:00"
        report, _tasks = mpp_import.review(plan, effective_profile(), {}, compatibility_confirmed=True)
        self.assertIn(("incomplete_task_schedule", "block"),
                      [(item["code"], item["severity"]) for item in report["issues"]])

    def test_duplicate_uids_are_never_coalesced_by_name_or_position(self):
        plan = extraction()
        plan["onOpen"]["model"]["tasks"].append(deepcopy(plan["onOpen"]["model"]["tasks"][0]))
        with self.assertRaisesRegex(ExchangeError, "duplicate_mpp_task_id"):
            mpp_import.review(plan, effective_profile(), {}, compatibility_confirmed=True)

    def test_blocker_distinguishes_broken_dependency_and_unverified_projection(self):
        plan = extraction()
        for saved in ("onOpen", "recalculated"):
            plan[saved]["model"]["dependencies"] = [
                {"fromUniqueId": 9, "toUniqueId": 99, "type": 1, "lagMinutes": 0, "lagUnit": 0}
            ]
        report, _tasks = mpp_import.review(plan, effective_profile(), {}, compatibility_confirmed=True)
        self.assertEqual(report["counts"]["dependencies"], 1)
        self.assertIn("broken_dependency", {issue["code"] for issue in report["issues"]})

    def test_missing_calendar_data_blocks_even_after_unchanged_recalculation(self):
        plan = extraction()
        for saved in ("onOpen", "recalculated"):
            plan[saved]["model"]["weekdays"].pop()
        report, _tasks = mpp_import.review(plan, effective_profile(), {}, compatibility_confirmed=True)
        self.assertIn("calendar_data_incomplete", {item["code"] for item in report["issues"]})

    def test_token_covers_actor_source_snapshot_worker_choice_and_profile(self):
        secret = b"test-only independent key"
        scope = ["site", "manager", "project", "before"]
        plan = extraction()
        profile = effective_profile()
        first = mpp_import.request_hash(plan, "График.mpp", "import-test", {}, True)
        token = mpp_import.preview_token(secret, scope, first, profile)
        modified = deepcopy(plan)
        modified["onOpen"]["model"]["tasks"][0]["name"] = "Иное имя"
        second = mpp_import.request_hash(modified, "График.mpp", "import-test", {}, True)
        self.assertNotEqual(token, mpp_import.preview_token(secret, scope, second, profile))
        second = mpp_import.request_hash(plan, "График.mpp", "import-test", {"2": {"kind": "external"}}, True)
        self.assertNotEqual(token, mpp_import.preview_token(secret, scope, second, profile))
        self.assertNotEqual(token, mpp_import.preview_token(secret, ["site", "other", "project", "before"], first, profile))
        profile["rulesVersion"] = "a" * 64
        self.assertNotEqual(token, mpp_import.preview_token(secret, scope, first, profile))

    def test_token_binds_explicit_acceptance_and_native_dates(self):
        plan = extraction()
        profile = effective_profile()
        without_acceptance = mpp_import.request_hash(plan, "График.mpp", "import-test", {}, True)
        request = mpp_import.request_hash(plan, "График.mpp", "import-test", {}, True, accept_default_dates=True)
        self.assertNotEqual(request, without_acceptance)
        scope = ["site", "manager", "project", "before"]
        secret = b"independent test key"
        before = mpp_import.preview_token(secret, scope, request, profile, {"start": "2027-03-09", "finish": "2027-03-10"})
        after = mpp_import.preview_token(secret, scope, request, profile, {"start": "2027-03-10", "finish": "2027-03-11"})
        self.assertNotEqual(before, after)

    def test_preview_token_binds_acknowledgement_of_additional_baseline_loss(self):
        plan = extraction()
        profile = effective_profile()
        scope = ["site", "manager", "project", "before"]
        secret = b"independent test key"
        original = mpp_import.request_hash(plan, "График.mpp", "import-test", {}, True, schedule_projection=True)
        accepted = mpp_import.request_hash(plan, "График.mpp", "import-test", {}, True, schedule_projection=True,
                                           accept_additional_baseline_loss=True)
        self.assertNotEqual(mpp_import.preview_token(secret, scope, original, profile),
                            mpp_import.preview_token(secret, scope, accepted, profile))

    def test_unextracted_profile_field_blocks_instead_of_writing_a_blank_value(self):
        profile = effective_profile()
        profile["profile"]["mappings"] = [{"key": "task.zone"}]
        report, _tasks = mpp_import.review(extraction(), profile, {}, compatibility_confirmed=True)
        self.assertIn("profile_fields_not_extracted", {issue["code"] for issue in report["issues"]})
