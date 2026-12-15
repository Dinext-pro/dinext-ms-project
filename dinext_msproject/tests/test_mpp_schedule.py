from copy import deepcopy
from unittest import TestCase

from dinext_msproject import mpp_import, mpp_move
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


def plan_with_additional_baseline():
    plan = scheduled_plan()
    plan["status"] = "unsupported_model"
    plan["issues"] = [{"code": "additional_baseline", "taskUniqueId": 10}]
    for phase in ("onOpen", "recalculated"):
        plan[phase]["model"]["tasks"][1]["baseline"] = {
            "start": "2027-03-09T09:00:00", "finish": "2027-03-10T11:00:00", "workMinutes": 480,
        }
    return plan


def plan_with_zero_duration_summary():
    plan = scheduled_plan()
    instant = plan["onOpen"]["projectStart"]
    for phase in ("onOpen", "recalculated"):
        snapshot = plan[phase]
        snapshot["projectFinish"] = instant
        snapshot["model"]["dependencies"] = []
        for task in snapshot["model"]["tasks"]:
            task["milestone"] = True
            task["schedule"].update(start=instant, finish=instant, durationMinutes=0)
    return plan


class TestMppSchedule(TestCase):
    def review(self, plan, **options):
        return mpp_import.review(plan, effective_profile(), {}, compatibility_confirmed=True,
                                 schedule_projection=True, **options)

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

    def test_projects_zero_duration_automatic_summary_as_group(self):
        plan = plan_with_zero_duration_summary()
        report, tasks = self.review(plan)
        self.assertFalse(any(issue["severity"] == "block" for issue in report["issues"]), report["issues"])
        self.assertTrue(tasks[9]["isGroup"])
        self.assertFalse(tasks[9]["isMilestone"])
        self.assertTrue(tasks[10]["isMilestone"])
        snapshot = mpp_import.revision_snapshot(plan, effective_profile(), {}, {"9": "Group", "10": "A", "11": "B"})
        self.assertTrue(snapshot["recalculated"]["model"]["tasks"][0]["milestone"])

    def test_moves_a_task_into_a_zero_duration_automatic_summary(self):
        plan = plan_with_zero_duration_summary()
        for phase in ("onOpen", "recalculated"):
            snapshot = plan[phase]
            snapshot["model"]["tasks"][2].update(outlineLevel=1, wbs="2")
            snapshot["positions"][2]["parentUniqueId"] = None
        ids = {"9": "Group", "10": "Milestone", "11": "Other"}
        _, projected = self.review(plan)
        schedule = mpp_import.revision_snapshot(plan, effective_profile(), {}, ids)
        schedule["nativeProjection"] = {"tasks": {str(uid): row for uid, row in projected.items()}}
        move = mpp_move.prepare(schedule, "Other", "Group", "Milestone")
        self.assertEqual(move.after[11].parent, 9)
        self.assertEqual(list(move.after), [9, 11, 10])

    def test_zero_day_edges_can_be_projected_without_changing_source_unit(self):
        plan = scheduled_plan()
        for phase in ("onOpen", "recalculated"):
            plan[phase]["model"]["dependencies"][0].update({"lagMinutes": 0, "lagUnit": 7})
        report, _ = self.review(plan)
        self.assertEqual(report["nativeRelations"], [{"fromUniqueId": 10, "toUniqueId": 11, "type": 1}])
        snapshot = mpp_import.revision_snapshot(plan, effective_profile(), {}, {"9": "Group", "10": "A", "11": "B"})
        self.assertEqual(snapshot["stored"]["model"]["dependencies"][0]["lagUnit"], 7)

    def test_working_minutes_are_retained_when_project_displays_the_lag_in_days(self):
        plan = scheduled_plan()
        link = {"fromUniqueId": 10, "toUniqueId": 11, "type": 1, "lagMinutes": 120, "lagUnit": 7}
        for phase in ("onOpen", "recalculated"):
            plan[phase]["model"]["dependencies"] = [link.copy()]
        report, _ = self.review(plan)
        self.assertFalse(any(item["severity"] == "block" for item in report["issues"]), report)
        self.assertEqual(report["nativeRelations"], [])
        snapshot = mpp_import.revision_snapshot(plan, effective_profile(), {}, {"9": "Group", "10": "A", "11": "B"})
        for phase in ("stored", "recalculated"):
            self.assertEqual(snapshot[phase]["model"]["dependencies"], [link])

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

    def test_actual_minutes_are_visible_in_preview_and_retained_in_both_revision_snapshots(self):
        plan = scheduled_plan()
        baseline = {"start": "2027-03-09T08:00:00", "finish": "2027-03-10T10:00:00", "workMinutes": 510}
        actual_dates = {"start": "2027-03-09T09:17:00", "finish": "2027-03-10T10:43:00"}
        progress = {"workMinutes": 480, "actualWorkMinutes": 480, "percentComplete": 100,
                    "percentWorkComplete": 100, "actualDates": actual_dates}
        for phase in ("onOpen", "recalculated"):
            task = plan[phase]["model"]["tasks"][1]
            task.update(baseline=deepcopy(baseline), progress=deepcopy(progress))

        report, tasks = self.review(plan)
        self.assertFalse(any(item["severity"] == "block" for item in report["issues"]), report)
        row = next(row for row in report["tasks"] if row["taskUniqueId"] == 10)
        self.assertEqual(row["baseline"], baseline)
        self.assertEqual(row["stored"], {"start": "2027-03-09T09:00:00", "finish": "2027-03-10T11:00:00"})
        self.assertEqual(row["progress"], progress)
        self.assertEqual(row["recalculatedProgress"], progress)
        self.assertEqual(tasks[10], {"subject": "Монтаж", "start": "2027-03-09", "finish": "2027-03-10",
                                     "isGroup": False, "isMilestone": False, "parentUid": 9})

        snapshot = mpp_import.revision_snapshot(plan, effective_profile(), {}, {"9": "Group", "10": "A", "11": "B"})
        plan["onOpen"]["model"]["tasks"][1]["progress"]["actualDates"]["start"] = None
        for phase in ("stored", "recalculated"):
            self.assertEqual(snapshot[phase]["model"]["tasks"][1]["progress"], progress)

    def test_actual_date_changes_report_values_and_signed_minute_difference(self):
        plan = scheduled_plan()
        plan["onOpen"]["model"]["tasks"][1]["progress"]["actualDates"] = {
            "start": "2027-03-09T09:17:00", "finish": "2027-03-10T10:43:00",
        }
        plan["recalculated"]["model"]["tasks"][1]["progress"]["actualDates"] = {
            "start": "2027-03-09T09:11:00", "finish": None,
        }

        report, _ = self.review(plan)
        issues = [item for item in report["issues"] if item["severity"] == "block"]
        self.assertEqual(issues, [
            {"code": "source_task_actual_date_changed", "severity": "block", "object": {"type": "task", "id": 10},
             "field": "progress.actualDates.start", "source": "2027-03-09T09:17:00", "expected": "2027-03-09T09:11:00",
             "minutesDelta": -6},
            {"code": "source_task_actual_date_changed", "severity": "block", "object": {"type": "task", "id": 10},
             "field": "progress.actualDates.finish", "source": "2027-03-10T10:43:00", "expected": None,
             "minutesDelta": None},
        ])

    def test_progress_changes_report_each_field_and_only_deltas_in_minutes(self):
        plan = scheduled_plan()
        plan["onOpen"]["model"]["tasks"][1]["progress"].update(
            workMinutes=480, actualWorkMinutes=120, percentComplete=25, percentWorkComplete=25,
        )
        recalculated = plan["recalculated"]["model"]["tasks"]
        recalculated[1]["progress"].update(
            workMinutes=465, actualWorkMinutes=129, percentComplete=30, percentWorkComplete=28,
        )
        recalculated[2]["progress"]["workMinutes"] = None

        report, _ = self.review(plan)
        self.assertEqual([item for item in report["issues"] if item["severity"] == "block"], [
            {"code": "source_task_progress_changed", "severity": "block", "object": {"type": "task", "id": uid},
             "field": field, "source": source, "expected": expected, "minutesDelta": delta}
            for uid, field, source, expected, delta in (
                (10, "progress.workMinutes", 480, 465, -15),
                (10, "progress.actualWorkMinutes", 120, 129, 9),
                (10, "progress.percentComplete", 25, 30, None),
                (10, "progress.percentWorkComplete", 25, 28, None),
                (11, "progress.workMinutes", 0, None, None),
            )
        ])

    def test_missing_recalculated_actual_dates_are_not_treated_as_captured_empty_dates(self):
        plan = scheduled_plan()
        plan["onOpen"]["model"]["tasks"][1]["progress"]["actualDates"] = {"start": None, "finish": None}

        report, _ = self.review(plan)
        self.assertEqual([item for item in report["issues"] if item["severity"] == "block"], [
            {"code": "source_task_actual_date_changed", "severity": "block", "object": {"type": "task", "id": 10},
             "field": "progress.actualDates", "source": {"start": None, "finish": None}, "expected": None,
             "minutesDelta": None},
        ])

    def test_actual_date_comparison_preserves_fractional_precision(self):
        plan = scheduled_plan()
        plan["onOpen"]["model"]["tasks"][1]["progress"]["actualDates"] = {"start": "2027-03-09T09:17:00", "finish": None}
        progress = plan["recalculated"]["model"]["tasks"][1]["progress"]
        progress["actualDates"] = {"start": "2027-03-09T09:17:00.0000000", "finish": None}
        report, _ = self.review(plan)
        self.assertFalse(any(item["severity"] == "block" for item in report["issues"]), report)

        progress["actualDates"]["start"] = "2027-03-09T09:17:00.0000001"
        report, _ = self.review(plan)
        difference = next(item for item in report["issues"] if item["code"] == "source_task_actual_date_changed")
        self.assertAlmostEqual(difference["minutesDelta"], 1e-7 / 60, places=15)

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
            plan[phase]["model"]["tasks"][0]["manual"] = True
            plan[phase]["model"]["tasks"][0]["schedule"]["start"] = "2027-03-09T09:30:00"
        report, _ = self.review(plan)
        self.assertIn(("task_outside_parent_schedule", "warning"), {(item["code"], item["severity"]) for item in report["issues"]})
        for phase in ("onOpen", "recalculated"):
            plan[phase]["model"]["tasks"][0]["schedule"]["finish"] = "2027-03-10T16:00:00"
        report, tasks = self.review(plan)
        conflict = next(item for item in report["issues"] if item["code"] == "task_outside_native_parent_dates")
        self.assertEqual(conflict["severity"], "block")
        self.assertEqual(conflict["object"], {"type": "task", "id": 11})
        self.assertEqual(conflict["source"], "2027-03-11T16:00:00")
        self.assertEqual(conflict["expected"], "2027-03-10")
        self.assertEqual(conflict["parentTask"], {"id": 9, "manual": True, "finish": "2027-03-10T16:00:00"})
        self.assertEqual(conflict["minutesDelta"], 1440)
        self.assertEqual(tasks[9]["finish"], "2027-03-10")
        self.assertEqual(tasks[11]["finish"], "2027-03-11")

    def test_confirmed_manual_summary_keeps_source_finish_and_projects_child_boundary(self):
        plan = scheduled_plan()
        for phase in ("onOpen", "recalculated"):
            summary = plan[phase]["model"]["tasks"][0]
            summary["manual"] = True
            summary["schedule"]["finish"] = "2027-03-10T16:00:00"

        report, tasks = self.review(plan, accept_manual_summary_projection=True)
        self.assertFalse(any(issue["severity"] == "block" for issue in report["issues"]), report)
        adjustment = next(item for item in report["issues"] if item["code"] == "manual_summary_finish_projected")
        self.assertEqual(adjustment["object"], {"type": "task", "id": 9})
        self.assertEqual(adjustment["source"], "2027-03-10T16:00:00")
        self.assertEqual(adjustment["expected"], "2027-03-11")
        self.assertEqual(tasks[9]["finish"], "2027-03-11")
        self.assertEqual(tasks[11]["finish"], "2027-03-11")
        self.assertEqual(tasks[11]["parentUid"], 9)

        task_ids = {"9": "Group", "10": "A", "11": "B"}
        revision = mpp_import.revision_snapshot(plan, effective_profile(), {}, task_ids,
                                                accept_manual_summary_projection=True)
        self.assertTrue(revision["manualSummaryProjection"])
        self.assertEqual(revision["stored"], plan["onOpen"])
        self.assertEqual(revision["recalculated"], plan["recalculated"])
        self.assertEqual(revision["stored"]["model"]["tasks"][0]["schedule"]["finish"], "2027-03-10T16:00:00")

    def test_manual_summary_confirmation_does_not_extend_automatic_summary(self):
        plan = scheduled_plan()
        for phase in ("onOpen", "recalculated"):
            plan[phase]["model"]["tasks"][0]["schedule"]["finish"] = "2027-03-10T16:00:00"
        report, tasks = self.review(plan, accept_manual_summary_projection=True)
        self.assertIn(("task_outside_native_parent_dates", "block"),
                      {(issue["code"], issue["severity"]) for issue in report["issues"]})
        self.assertEqual(tasks[9]["finish"], "2027-03-10")

    def test_manual_summary_reports_latest_minute_when_children_finish_on_the_same_day(self):
        plan = scheduled_plan()
        for phase in ("onOpen", "recalculated"):
            summary, first, _ = plan[phase]["model"]["tasks"]
            summary["manual"] = True
            summary["schedule"]["finish"] = "2027-03-10T16:00:00"
            first["schedule"]["finish"] = "2027-03-11T18:00:00"

        report, _ = self.review(plan, accept_manual_summary_projection=True)
        adjustment = next(item for item in report["issues"] if item["code"] == "manual_summary_finish_projected")
        self.assertEqual(adjustment["expected"], "2027-03-11")
        self.assertEqual(adjustment["minutesDelta"], 1560)

    def test_projected_finish_reaches_nested_manual_ancestors_and_stops_at_automatic_ones(self):
        plan = scheduled_plan()
        for phase in ("onOpen", "recalculated"):
            snapshot = plan[phase]
            tasks = snapshot["model"]["tasks"]
            tasks[0]["manual"] = True
            tasks[0]["schedule"]["finish"] = "2027-03-10T16:00:00"
            for task in tasks:
                task["outlineLevel"] += 1
            ancestor = deepcopy(tasks[0])
            ancestor.update(uniqueId=8, outlineLevel=1, wbs="1")
            ancestor["schedule"]["finish"] = "2027-03-10T17:00:00"
            tasks.insert(0, ancestor)
            for position in snapshot["positions"]:
                position["rowId"] += 1
                if position["taskUniqueId"] == 9:
                    position["parentUniqueId"] = 8
            snapshot["positions"].insert(0, {"taskUniqueId": 8, "rowId": 1, "parentUniqueId": None})

        accepted, tasks = self.review(plan, accept_manual_summary_projection=True)
        self.assertFalse(any(issue["severity"] == "block" for issue in accepted["issues"]), accepted)
        self.assertEqual((tasks[8]["finish"], tasks[9]["finish"]), ("2027-03-11", "2027-03-11"))
        for phase in ("onOpen", "recalculated"):
            plan[phase]["model"]["tasks"][0]["manual"] = False
        rejected, tasks = self.review(plan, accept_manual_summary_projection=True)
        conflict = next(issue for issue in rejected["issues"] if issue["severity"] == "block")
        self.assertEqual(conflict["parentTask"]["id"], 8)
        self.assertEqual(tasks[8]["finish"], "2027-03-10")

    def test_native_manual_text_diagnostic_blocks_a_task_with_fallback_dates(self):
        plan = scheduled_plan()
        for phase in ("onOpen", "recalculated"):
            plan[phase]["model"]["tasks"][1]["manual"] = True
        plan["issues"] = [{"code": "unsupported_manual_schedule_text", "taskUniqueId": 10, "field": "start"}]
        report, _ = self.review(plan)
        issue = next(item for item in report["issues"] if item["code"] == "unsupported_manual_schedule_text")
        self.assertEqual(issue["severity"], "block")
        self.assertEqual(issue["object"], {"type": "task", "id": 10})
        self.assertEqual(issue["field"], "start")

    def test_additional_baseline_is_classified_as_requiring_confirmation(self):
        report, _ = self.review(plan_with_additional_baseline())
        issue = next(item for item in report["issues"] if item["code"] == "additional_baseline")
        self.assertEqual(issue["severity"], "block")
        self.assertEqual(issue["object"], {"type": "task", "id": 10})
        self.assertEqual(issue["expected"], {"retainedIn": "sourceMpp"})

    def test_explicitly_confirmed_additional_baseline_remains_in_source_and_preserves_primary_baseline(self):
        plan = plan_with_additional_baseline()
        report, _ = self.review(plan, accept_additional_baseline_loss=True)
        issue = next(item for item in report["issues"] if item["code"] == "additional_baseline_in_source_only")
        self.assertEqual(issue["object"], {"type": "task", "id": 10})
        self.assertEqual(issue["severity"], "warning")
        self.assertFalse(any(item["severity"] == "block" for item in report["issues"]), report)
        profile = effective_profile()
        snapshot = mpp_import.revision_snapshot(plan, profile, {}, {"9": "Group", "10": "A", "11": "B"})
        for phase in ("stored", "recalculated"):
            baseline = snapshot[phase]["model"]["tasks"][1]["baseline"]
            self.assertEqual(baseline,
                             {"start": "2027-03-09T09:00:00", "finish": "2027-03-10T11:00:00", "workMinutes": 480})

    def test_confirming_additional_baseline_does_not_resolve_an_outside_child(self):
        plan = plan_with_additional_baseline()
        for phase in ("onOpen", "recalculated"):
            summary = plan[phase]["model"]["tasks"][0]
            summary["manual"] = True
            summary["schedule"]["finish"] = "2027-03-10T16:00:00"
        report, _ = self.review(plan, accept_additional_baseline_loss=True)
        self.assertEqual({item["code"] for item in report["issues"] if item["severity"] == "block"},
                         {"task_outside_native_parent_dates"})
