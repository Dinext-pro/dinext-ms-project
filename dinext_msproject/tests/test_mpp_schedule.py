from copy import deepcopy
from unittest import TestCase

from dinext_msproject import mpp_import
from dinext_msproject.exchange import ExchangeError
from dinext_msproject.tests.test_mpp_import import effective_profile, extraction


def scheduled_plan():
    plan = extraction()
    snapshot = plan["onOpen"]
    snapshot["projectFinish"] = "2027-03-11T16:00:00"
    model = snapshot["model"]
    section = model["tasks"][0]
    section.update({"name": "Этап", "summary": True, "type": None, "manual": False})
    section["schedule"].update({"start": "2027-03-09T09:00:00", "finish": "2027-03-11T16:00:00", "durationMinutes": 900})
    for uid, name, start, finish in (
        (10, "Монтаж", "2027-03-09T09:00:00", "2027-03-10T11:00:00"),
        (11, "Проверка", "2027-03-10T14:00:00", "2027-03-11T16:00:00"),
    ):
        task = deepcopy(section)
        task.update({"uniqueId": uid, "name": name, "summary": False, "type": 0, "outlineLevel": 2, "wbs": f"2.{uid}"})
        task["schedule"].update({"start": start, "finish": finish, "durationMinutes": 480})
        model["tasks"].append(task)
        snapshot["positions"].append({"taskUniqueId": uid, "parentUniqueId": 9, "rowId": uid - 8})
    model["dependencies"] = [{"fromUniqueId": 10, "toUniqueId": 11, "type": 1, "lagMinutes": 120, "lagUnit": 3}]
    model["weekdays"] = [
        {"calendar": "Standard", "day": day, "working": day not in (1, 7),
         "start1": 480 if day not in (1, 7) else None, "finish1": 720 if day not in (1, 7) else None,
         "start2": 780 if day not in (1, 7) else None, "finish2": 1020 if day not in (1, 7) else None}
        for day in range(1, 8)
    ]
    model["exceptions"] = [{"calendar": "Standard", "name": "Короткий день", "start": "2027-03-10T00:00:00",
                            "finish": "2027-03-10T00:00:00", "type": 1, "occurrences": 1, "period": 0,
                            "shifts": [{"startMinute": 480, "finishMinute": 900}]}]
    plan["recalculated"] = deepcopy(snapshot)
    return plan


class TestMppSchedule(TestCase):
    def review(self, plan):
        return mpp_import.review(plan, effective_profile(), {}, compatibility_confirmed=True, schedule_projection=True)

    def test_projects_tree_and_retains_minute_lag_without_writing_a_day_lag(self):
        plan = scheduled_plan()
        report, tasks = self.review(plan)
        self.assertFalse(any(issue["severity"] == "block" for issue in report["issues"]), report)
        self.assertEqual(report["nativeRelations"], [])
        self.assertEqual(tasks[9], {"subject": "Этап", "start": "2027-03-09", "finish": "2027-03-11", "isGroup": True,
                                    "isMilestone": False, "parentUid": None})
        self.assertEqual(tasks[11]["parentUid"], 9)
        snapshot = mpp_import.revision_snapshot(plan, effective_profile(), {}, {"9": "Group", "10": "A", "11": "B"})
        self.assertEqual(snapshot["stored"]["model"]["dependencies"],
                         [{"fromUniqueId": 10, "toUniqueId": 11, "type": 1, "lagMinutes": 120, "lagUnit": 3}])
        exception = snapshot["recalculated"]["model"]["exceptions"][0]
        self.assertEqual(exception["period"], 0)
        self.assertEqual(exception["shifts"], [{"startMinute": 480, "finishMinute": 900}])
        self.assertEqual(snapshot["recalculated"]["model"]["tasks"][2]["schedule"]["start"], "2027-03-10T14:00:00")
        self.assertEqual(snapshot["taskIds"], {"9": "Group", "10": "A", "11": "B"})
        self.assertIn("native_minute_recalculation_unverified", {issue["code"] for issue in report["issues"]})

    def test_zero_day_edges_can_be_projected_without_changing_source_unit(self):
        plan = scheduled_plan()
        for phase in ("onOpen", "recalculated"):
            plan[phase]["model"]["dependencies"][0].update({"lagMinutes": 0, "lagUnit": 7})
        report, _ = self.review(plan)
        self.assertEqual(report["nativeRelations"], [{"fromUniqueId": 10, "toUniqueId": 11, "type": 1}])
        snapshot = mpp_import.revision_snapshot(plan, effective_profile(), {}, {"9": "Group", "10": "A", "11": "B"})
        self.assertEqual(snapshot["stored"]["model"]["dependencies"][0]["lagUnit"], 7)

    def test_keeps_negative_working_minutes_and_refuses_unknown_units(self):
        plan = scheduled_plan()
        for phase in ("onOpen", "recalculated"):
            plan[phase]["model"]["dependencies"][0]["lagMinutes"] = -120
        report, _ = self.review(plan)
        self.assertFalse(any(item["severity"] == "block" for item in report["issues"]), report)
        self.assertEqual(report["nativeRelations"], [])
        snapshot = mpp_import.revision_snapshot(plan, effective_profile(), {}, {"9": "Group", "10": "A", "11": "B"})
        self.assertEqual(snapshot["recalculated"]["model"]["dependencies"][0]["lagMinutes"], -120)
        for phase in ("onOpen", "recalculated"):
            plan[phase]["model"]["dependencies"][0]["lagUnit"] = 19
        report, _ = self.review(plan)
        self.assertIn(("unsupported_minute_lag", "block"), {(item["code"], item["severity"]) for item in report["issues"]})

    def test_retains_signed_elapsed_minute_edges_across_nonworking_time(self):
        cases = (
            (60, "2027-03-05T08:00:00", "2027-03-05T17:00:00", 480),
            (-60, "2027-03-08T08:00:00", "2027-03-08T08:30:00", 30),
        )
        for minutes, predecessor_start, predecessor_finish, predecessor_duration in cases:
            with self.subTest(minutes=minutes):
                plan = scheduled_plan()
                link = {"fromUniqueId": 10, "toUniqueId": 11, "type": 1, "lagMinutes": minutes, "lagUnit": 4}
                start, finish = "2027-03-05T08:00:00", "2027-03-08T09:00:00"
                for phase in ("onOpen", "recalculated"):
                    state = plan[phase]
                    state.update(projectStart=start, projectFinish=finish)
                    model = state["model"]
                    group, predecessor, successor = model["tasks"]
                    group["schedule"].update(start=start, finish=finish, durationMinutes=540)
                    predecessor["schedule"].update(start=predecessor_start, finish=predecessor_finish,
                                                   durationMinutes=predecessor_duration)
                    successor["schedule"].update(start="2027-03-08T08:00:00", finish=finish, durationMinutes=60)
                    model["dependencies"] = [link.copy()]

                report, _ = self.review(plan)
                self.assertFalse(any(item["severity"] == "block" for item in report["issues"]), report)
                self.assertEqual(report["nativeRelations"], [])
                snapshot = mpp_import.revision_snapshot(plan, effective_profile(), {}, {"9": "Group", "10": "A", "11": "B"})
                for phase in ("stored", "recalculated"):
                    self.assertEqual(snapshot[phase]["model"]["dependencies"], [link])

    def test_elapsed_hours_and_fractional_elapsed_minutes_remain_blocked(self):
        for minutes, unit in ((60, 6), (-0.5, 4), (2147483648, 4)):
            with self.subTest(minutes=minutes, unit=unit):
                plan = scheduled_plan()
                for phase in ("onOpen", "recalculated"):
                    plan[phase]["model"]["dependencies"][0].update(lagMinutes=minutes, lagUnit=unit)
                report, _ = self.review(plan)
                self.assertIn(("unsupported_minute_lag", "block"),
                              {(item["code"], item["severity"]) for item in report["issues"]})

    def test_cycle_and_invalid_parent_are_reported_before_snapshot_can_be_saved(self):
        plan = scheduled_plan()
        for phase in ("onOpen", "recalculated"):
            plan[phase]["model"]["dependencies"].append({"fromUniqueId": 11, "toUniqueId": 10, "type": 1,
                                                         "lagMinutes": 0, "lagUnit": 3})
            plan[phase]["positions"][2]["parentUniqueId"] = 10
        report, _ = self.review(plan)
        codes = {issue["code"] for issue in report["issues"] if issue["severity"] == "block"}
        self.assertTrue({"dependency_cycle", "invalid_outline_parent"} <= codes, report)

    def test_unknown_source_fields_cannot_enter_exportable_revision(self):
        plan = scheduled_plan()
        for phase in ("onOpen", "recalculated"):
            plan[phase]["model"]["resources"] = [{"uniqueId": 1, "name": "Синтетический участник", "baseCalendar": "Standard",
                                                  "privateRate": 9000}]
        with self.assertRaisesRegex(ExchangeError, "invalid_mpp_extraction"):
            self.review(plan)

    def test_changed_minutes_and_nonintegral_lags_block_projection(self):
        plan = scheduled_plan()
        for phase in ("onOpen", "recalculated"):
            plan[phase]["model"]["dependencies"][0]["lagMinutes"] = -0.5
        plan["recalculated"]["model"]["tasks"][2]["schedule"]["start"] = "2027-03-10T14:01:00"
        report, _ = self.review(plan)
        codes = {issue["code"] for issue in report["issues"] if issue["severity"] == "block"}
        self.assertTrue({"unsupported_minute_lag", "source_schedule_changed"} <= codes, report)

    def test_preserves_unassigned_unnamed_resources_and_blocks_anonymous_assignments(self):
        plan = scheduled_plan()
        for phase in ("onOpen", "recalculated"):
            plan[phase]["model"]["resources"] = [{"uniqueId": 1, "name": "", "baseCalendar": "Standard"}]
        report, _ = self.review(plan)
        self.assertFalse(any(item["severity"] == "block" for item in report["issues"]), report)
        frozen = mpp_import.revision_snapshot(plan, effective_profile(), {}, {"9": "Group", "10": "A", "11": "B"})
        self.assertEqual(frozen["stored"]["model"]["resources"][0]["name"], "")
        for phase in ("onOpen", "recalculated"):
            plan[phase]["model"]["assignments"] = [{"uniqueId": 12, "taskUniqueId": 10, "resourceUniqueId": 1,
                                                    "units": 1, "workMinutes": 60, "actualWorkMinutes": 0}]
        report, _ = self.review(plan)
        self.assertIn(("unnamed_assigned_resource", "block"), {(item["code"], item["severity"]) for item in report["issues"]})

    def test_preserves_source_parent_window_and_blocks_only_unrepresentable_native_end(self):
        plan = scheduled_plan()
        for phase in ("onOpen", "recalculated"):
            plan[phase]["model"]["tasks"][0]["schedule"]["start"] = "2027-03-09T09:30:00"
        report, _ = self.review(plan)
        self.assertIn(("task_outside_parent_schedule", "warning"), {(item["code"], item["severity"]) for item in report["issues"]})
        for phase in ("onOpen", "recalculated"):
            plan[phase]["model"]["tasks"][0]["schedule"]["finish"] = "2027-03-10T16:00:00"
        report, _ = self.review(plan)
        self.assertIn(("task_outside_native_parent_dates", "block"), {(item["code"], item["severity"]) for item in report["issues"]})
