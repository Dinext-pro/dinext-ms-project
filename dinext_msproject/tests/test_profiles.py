import copy
import unittest

from dinext_msproject.profiles import TaskField, preview


def mapping(key="task.zone", field="custom_zone", column="pjTaskText8", direction="both"):
    return {
        "key": key,
        "source": {"doctype": "Task", "field": field},
        "target": {"entity": "Task", "field": column},
        "direction": direction,
    }


def draft(*mappings, template="managed-plan"):
    return {"schemaVersion": 1, "template": {"id": template, "version": 1}, "mappings": list(mappings)}


class ProfileTests(unittest.TestCase):
    def setUp(self):
        self.fields = {
            "custom_zone": TaskField("text", can_write=True, external=False),
            "custom_area": TaskField("text", can_write=True, external=False),
            "custom_cost": TaskField("number", can_write=True, external=False),
            "subject": TaskField("text", can_write=True, external=True),
            "custom_external_code": TaskField("text", can_write=False, external=True),
        }

    def preview(self, profile, occupied=()):
        return preview(profile, self.fields.get, occupied=occupied)

    def test_different_customer_fields_use_same_key(self):
        first = self.preview(draft(mapping()))
        second = self.preview(draft(mapping(field="custom_area", column="pjTaskText12")))
        self.assertEqual(first["issues"], [])
        self.assertEqual(second["issues"], [])
        self.assertNotEqual(first["profileHash"], second["profileHash"])

    def test_hash_depends_on_the_effective_mappings_not_editor_order(self):
        zone = mapping()
        title = mapping("task.title", "subject", "pjTaskText7")
        self.assertEqual(
            self.preview(draft(title, zone))["profileHash"],
            self.preview(draft(zone, title))["profileHash"],
        )

    def test_two_export_rules_cannot_write_the_same_column(self):
        report = self.preview(draft(mapping(), mapping("task.area", "custom_area")))
        self.assertEqual(report["issues"], [{"key": "task.area", "code": "target_conflict"}])
        self.assertIsNone(report["profileHash"])

    def test_import_cannot_write_read_only_dinext_field(self):
        report = self.preview(draft(mapping(field="custom_external_code", direction="import")))
        self.assertEqual(report["issues"], [{"key": "task.zone", "code": "read_only_source"}])

    def test_occupied_native_field_and_type_mismatch_get_separate_diagnostics(self):
        report = self.preview(draft(
            mapping(field="custom_cost", column="pjTaskText7"),
            mapping("task.area", "custom_area"),
        ), occupied={"pjTaskText8"})
        self.assertEqual(report["issues"], [
            {"key": "task.zone", "code": "field_type_mismatch"},
            {"key": "task.area", "code": "occupied_project_field"},
        ])

    def test_external_profile_cannot_rename_private_data_into_an_exportable_field(self):
        item = mapping(field="custom_zone", direction="export")
        item["transform"] = {"id": "lookupByCode", "version": 1, "catalog": "catalog.workZone"}
        report = self.preview(draft(item, template="contractor-export"))
        self.assertEqual(report["issues"], [{"key": "task.zone", "code": "private_source"}])

    def test_external_profile_can_preview_allowlisted_title(self):
        report = self.preview(draft(mapping(field="subject", direction="export"), template="contractor-export"))
        self.assertEqual(report["issues"], [])
        self.assertIsNotNone(report["profileHash"])

    def test_task_deletion_permission_is_boolean_and_scoped_to_managed_plans(self):
        managed = draft(mapping(field="subject"))
        baseline = self.preview(managed)
        allowed = self.preview({**managed, "allowTaskDeletion": True})
        self.assertEqual(allowed["issues"], [])
        self.assertNotEqual(allowed["profileHash"], baseline["profileHash"])
        for profile in (
            {**managed, "allowTaskDeletion": "true"},
            {**draft(mapping(field="subject", direction="export"), template="contractor-export"),
             "allowTaskDeletion": True},
        ):
            self.assertEqual(self.preview(profile)["issues"], [{"key": "", "code": "invalid_task_deletion_policy"}])

    def test_task_creation_requires_a_managed_profile_and_editable_name(self):
        managed = draft(mapping(field="subject"))
        allowed = self.preview({**managed, "allowTaskCreation": True})
        self.assertEqual(allowed["issues"], [])
        self.assertNotEqual(allowed["profileHash"], self.preview(managed)["profileHash"])
        for profile in (
            {**managed, "allowTaskCreation": "true"},
            {**draft(mapping(field="subject", direction="export"), template="contractor-export"),
             "allowTaskCreation": True},
        ):
            self.assertEqual(self.preview(profile)["issues"], [{"key": "", "code": "invalid_task_creation_policy"}])
        export = {**draft(mapping(field="subject", direction="export")), "allowTaskCreation": True}
        self.assertEqual(self.preview(export)["issues"],
                         [{"key": "task.title", "code": "task_creation_requires_title"}])

    def test_contractors_cannot_receive_an_unclassified_catalog_result(self):
        item = mapping(field="subject", direction="export")
        item["transform"] = {"id": "lookupByCode", "version": 1, "catalog": "catalog.internalContacts"}
        report = self.preview(draft(item, template="contractor-export"))
        self.assertEqual(report["issues"], [{"key": "task.zone", "code": "unverified_external_transform"}])
        self.assertIsNone(report["profileHash"])

    def test_unknown_transformation_blocks_preview(self):
        item = copy.deepcopy(mapping())
        item["transform"] = {"id": "formula", "version": 10}
        report = self.preview(draft(item))
        self.assertEqual(report["issues"], [{"key": "task.zone", "code": "unsupported_transform"}])

    def test_unknown_schema_never_creates_a_publishable_hash(self):
        report = self.preview({**draft(mapping()), "schemaVersion": 3})
        self.assertIsNone(report["profileHash"])
        self.assertEqual(report["issues"], [{"key": "", "code": "schema_unsupported"}])

    def test_catalog_binding_targets_the_task_link_and_pins_site_configuration(self):
        item = mapping(field="custom_lookup")
        item["transform"] = {"id": "lookupByCode", "version": 1, "catalog": "catalog.workZone"}
        self.fields["custom_lookup"] = TaskField("code", can_write=True, external=False, link_to="Work Zone")
        self.assertEqual(self.preview(draft(item))["issues"], [{"key": "task.zone", "code": "unbound_catalog"}])

        bindings = {"catalog.workZone": {"doctype": "Work Zone", "codeField": "code"}}
        report = preview(draft(item), self.fields.get, catalog_bindings=bindings)
        self.assertEqual(report["issues"], [])
        bindings["catalog.workZone"]["codeField"] = "name"
        self.assertNotEqual(report["profileHash"], preview(draft(item), self.fields.get, catalog_bindings=bindings)["profileHash"])
        bindings["catalog.workZone"]["doctype"] = "Other Records"
        mismatched = preview(draft(item), self.fields.get, catalog_bindings=bindings)
        self.assertEqual(mismatched["issues"], [{"key": "task.zone", "code": "catalog_source_mismatch"}])

    def test_unknown_rule_fields_and_operators_prevent_publication(self):
        valid_rule = {"id": "bounded-effort", "field": "task.effort", "operator": "range", "version": 1,
                      "severity": "block", "parameters": {"min": 0, "max": 8}}
        profile = {**draft(mapping("task.effort", "custom_cost", "pjTaskNumber8")), "rules": [valid_rule]}
        report = self.preview(profile)
        self.assertEqual(report["issues"], [])
        self.assertIsNotNone(report["profileHash"])
        self.assertEqual(
            self.preview({**profile, "rules": [{**valid_rule, "field": "task.hidden"}]})["issues"],
            [{"key": "task.hidden", "code": "unknown_rule_field"}],
        )
        self.assertEqual(
            self.preview({**profile, "rules": [{**valid_rule, "version": 2}]})["issues"],
            [{"key": "task.effort", "code": "unsupported_rule"}],
        )

    def test_empty_rules_preserve_legacy_profile_identity(self):
        legacy = draft(mapping())
        self.assertEqual(self.preview(legacy)["profileHash"], self.preview({**legacy, "rules": []})["profileHash"])
