from copy import deepcopy
from unittest import TestCase

from dinext_msproject.frappe_export_projection import _project_visible
from dinext_msproject.mpp_file_return import _compare, _relation_changes
from dinext_msproject.tests.test_mpp_import import extraction


class TestMppReturnDifference(TestCase):
    def setUp(self):
        self.original = extraction()["onOpen"]
        self.incoming = deepcopy(self.original)
        self.native = {"subject": "Подготовка", "start": None, "finish": None, "parentTaskId": None,
                       "isGroup": False, "isMilestone": False, "relations": [], "planning": {}, "dependsOn": []}
        self.basis = {"nativeTasks": {"9": self.native}, "assignmentBindings": {}}
        self.current = {"tasks": {"9": deepcopy(self.native)}}
        self.report = {"changes": [], "issues": []}
        self.projected = {9: {"subject": "Подготовка"}}

    def compare(self):
        return _compare(self.original, self.incoming, self.basis, self.current, self.report, self.projected)

    def test_summary_duration_recalculates_percentage_without_changing_actuals(self):
        original = self.original["model"]["tasks"][0]
        original.update(summary=True)
        original["schedule"]["durationMinutes"] = 480
        original["progress"].update(percentComplete=6, actualWorkMinutes=120)
        self.incoming = deepcopy(self.original)
        changed = self.incoming["model"]["tasks"][0]
        changed["schedule"]["durationMinutes"] = 960
        changed["progress"]["percentComplete"] = 5

        self.assertTrue(self.compare()[0])
        self.assertEqual([], self.report["issues"])
        self.assertEqual(["durationMinutes"], [change["field"] for change in self.report["changes"]])

    def test_protects_progress_on_a_leaf(self):
        self.incoming["model"]["tasks"][0]["progress"]["percentComplete"] = 5

        self.compare()

        self.assertEqual(["mpp_return_protected_field"], [issue["code"] for issue in self.report["issues"]])

    def test_protects_actual_work_of_removed_assignment(self):
        self.original["model"]["assignments"].append({"uniqueId": 1, "taskUniqueId": 9, "resourceUniqueId": 4,
                                                        "actualWorkMinutes": 60})

        self.compare()

        issue, = self.report["issues"]
        self.assertEqual(("mpp_return_protected_field", "assignments"), (issue["code"], issue["field"]))

    def test_reports_three_names_when_both_editors_rename_a_task(self):
        self.incoming["model"]["tasks"][0]["name"] = "Изменено в MPP"
        self.current["tasks"]["9"]["subject"] = "Изменено в Dinext"

        self.compare()

        issue, = self.report["issues"]
        self.assertEqual("mpp_return_name_conflict", issue["code"])
        self.assertEqual(("Подготовка", "Изменено в MPP", "Изменено в Dinext"),
                         (issue["base"], issue["source"], issue["expected"]))

    def test_preserves_independent_dinext_title(self):
        self.incoming["model"]["tasks"][0]["schedule"]["durationMinutes"] = 960
        self.current["tasks"]["9"]["subject"] = "Текущее название Dinext"

        self.compare()

        self.assertEqual("Текущее название Dinext", self.projected[9]["subject"])
        self.assertEqual([], self.report["issues"])

    def test_only_changed_links_are_written_to_native_relations(self):
        unchanged = {"fromUniqueId": 1, "toUniqueId": 3, "type": 1, "lagMinutes": 120, "lagUnit": 3}
        before = {"fromUniqueId": 2, "toUniqueId": 3, "type": 1, "lagMinutes": 0, "lagUnit": 3}
        after = {**before, "lagMinutes": 60}

        self.assertEqual([(before, after)], _relation_changes([unchanged, before], [unchanged, after]))

    def test_complete_reordered_export_keeps_unassigned_resources_and_calendars(self):
        model = self.original["model"]
        model["resources"].append({"uniqueId": 4, "baseCalendar": "Workshop"})
        model["weekdays"].extend({**row, "calendar": "Workshop"} for row in list(model["weekdays"]))
        first = model["tasks"][0]
        first["schedule"].update(start="2027-03-09T11:00:00", finish="2027-03-09T12:00:00")
        model["tasks"].append({**first, "uniqueId": 10})
        second = {"taskUniqueId": 10, "rowId": 2, "parentUniqueId": None}

        snapshot = _project_visible(self.original, {9, 10}, {4}, positions=[second, *self.original["positions"]],
                                    preserve_full_model=True)

        self.assertEqual([10, 9], [row["taskUniqueId"] for row in snapshot["positions"]])
        self.assertEqual(self.original["projectStart"], snapshot["projectStart"])
        self.assertEqual(model["resources"], snapshot["model"]["resources"])
        self.assertEqual(model["weekdays"], snapshot["model"]["weekdays"])
