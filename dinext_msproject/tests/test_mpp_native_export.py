import json
import unittest
from copy import deepcopy
from datetime import date
from uuid import uuid4

from dinext_msproject.exchange import ExchangeError
from dinext_msproject.mpp_export import contractor_schedule_manifest
from dinext_msproject.mpp_native_export import native_schedule


F02_WEEK = [[[540, 780], [840, 1080]] for _ in range(4)] + [[[540, 780]], [], []]
F02_HOLIDAY = date(2027, 3, 8)
F02_PERIOD = (date(2027, 3, 1), date(2027, 3, 31))


def f02_tasks():
    def task(task_id, day, hours, relations):
        return {
            "taskId": task_id, "subject": f"restricted title {task_id}", "status": "Open",
            "start": day, "finish": day, "parentTaskId": None, "isGroup": False, "isMilestone": False,
            "planning": {"expected_time": hours, "actual_time": 0, "act_start_date": None,
                         "act_end_date": None, "progress": 0},
            "dependsOn": [], "relations": relations,
        }

    return [
        task("second", "2027-03-09", 8, [{"predecessor": "first", "type": "FS (Finish → Start)",
                                         "bufferDays": 0, "active": True}]),
        task("first", "2027-03-05", 4, []),
    ]


class TestNativeScheduleExport(unittest.TestCase):
    def test_freezes_the_short_friday_and_monday_holiday_from_dinext(self):
        snapshot, task_ids = native_schedule(f02_tasks(), F02_WEEK, F02_PERIOD, {F02_HOLIDAY})
        manifest = contractor_schedule_manifest(str(uuid4()), snapshot)
        self.assertNotIn("restricted title", manifest)
        result = json.loads(manifest)["snapshot"]
        self.assertEqual(task_ids, {"1": "first", "2": "second"})
        self.assertEqual(result["projectStart"], "2027-03-05T09:00:00")
        self.assertEqual(result["projectFinish"], "2027-03-09T18:00:00")
        model = result["model"]
        self.assertEqual([task["schedule"] for task in model["tasks"]], [
            {"start": "2027-03-05T09:00:00", "finish": "2027-03-05T13:00:00", "durationMinutes": 240,
             "critical": True, "totalSlackMinutes": 0, "freeSlackMinutes": 0},
            {"start": "2027-03-09T09:00:00", "finish": "2027-03-09T18:00:00", "durationMinutes": 480,
             "critical": True, "totalSlackMinutes": 0, "freeSlackMinutes": 0},
        ])
        self.assertEqual(model["dependencies"], [
            {"fromUniqueId": 1, "toUniqueId": 2, "type": 1, "lagMinutes": 0, "lagUnit": 3},
        ])
        self.assertEqual([(day["start1"], day["finish1"], day["start2"], day["finish2"])
                          for day in (model["weekdays"][1], model["weekdays"][5])],
                         [(540, 780, 840, 1080), (540, 780, None, None)])
        self.assertEqual(model["exceptions"], [{
            "calendar": "Calendar 1", "name": "Exception 1", "start": "2027-03-08T00:00:00",
            "finish": "2027-03-08T00:00:00", "type": 1, "occurrences": 1, "period": 0, "shifts": [],
        }])

    def test_refuses_to_recalculate_or_approximate_a_native_schedule(self):
        starting_on_holiday, duration_mismatch, nonzero_lag, summary, unlinked = (
            f02_tasks() for _ in range(5))
        starting_on_holiday[0]["start"] = "2027-03-08"
        duration_mismatch[1]["planning"]["expected_time"] = 8
        nonzero_lag[0]["relations"][0]["bufferDays"] = 1
        summary[1]["isGroup"] = True
        unlinked[0]["relations"].clear()
        cases = (
            (starting_on_holiday, "native_schedule_dates_incompatible"),
            (duration_mismatch, "native_schedule_duration_mismatch"),
            (nonzero_lag, "unsupported_native_export_graph"),
            (summary, "unsupported_native_export_graph"),
            (unlinked, "unsupported_native_export_graph"),
        )
        for rows, error_code in cases:
            with self.subTest(error=error_code), self.assertRaisesRegex(ExchangeError, error_code):
                native_schedule(rows, F02_WEEK, F02_PERIOD, {F02_HOLIDAY})

        with self.assertRaisesRegex(ExchangeError, "native_schedule_dates_incompatible"):
            native_schedule(f02_tasks(), F02_WEEK, F02_PERIOD, set())
        with self.assertRaisesRegex(ExchangeError, "native_schedule_calendar_range"):
            native_schedule(f02_tasks(), F02_WEEK, (date(2027, 3, 1), F02_HOLIDAY), {F02_HOLIDAY})

    def test_refuses_ambiguous_or_unbounded_working_intervals(self):
        overlapping = deepcopy(F02_WEEK)
        overlapping[0][1] = [720, 1080]
        bool_minute = deepcopy(F02_WEEK)
        bool_minute[0][0][0] = True
        for working_week in (F02_WEEK[:-1], overlapping, bool_minute, [[] for _ in range(7)]):
            with self.subTest(working_week=working_week), self.assertRaisesRegex(ExchangeError, "invalid_working_week"):
                native_schedule(f02_tasks(), working_week, F02_PERIOD, {F02_HOLIDAY})
