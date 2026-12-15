"""Use standard Project, Task and File records for the initial-import gate."""

import base64
import json
import unittest
from contextlib import ExitStack, nullcontext
from datetime import timedelta
from functools import partial
from hashlib import sha256
from pathlib import Path
from subprocess import CompletedProcess
from tempfile import TemporaryDirectory
from unittest.mock import patch
from uuid import uuid4

from dinext_msproject.tests.test_mpp_import import SOURCE, extraction
from dinext_msproject.tests.test_mpp_schedule import scheduled_plan

try:
    import frappe
    from frappe.tests.utils import FrappeTestCase
except ImportError:
    from unittest import TestCase as FrappeTestCase

    frappe = None


def _skip_project_callback(callback, doc, *args, **kwargs):
    if doc.doctype != "Project":
        return callback(doc, *args, **kwargs)


def _existing_project_fixture(make_project):
    # API tests start from an existing Project. Keep native workflow validation, but
    # leave channel setup and approval notifications out of fixture creation.
    callbacks = frappe.get_doc_hooks()
    registered = {
        callback
        for doctype in ("Project", "*")
        for event in ("after_insert", "on_update")
        for callback in callbacks.get(doctype, {}).get(event, [])
    }
    fixture_callbacks = {
        "dinext_raven.document_channels.project.ensure_project_channel":
            "dinext_raven.document_channels.project.ensure_project_channel",
        "dinext_common.workflow_approval.lifecycle.after_source_insert":
            "dinext_common.workflow_approval.projections.create_round_projections",
        "dinext_common.workflow_approval.lifecycle.on_source_update":
            "dinext_common.workflow_approval.lifecycle.on_source_update",
    }
    with ExitStack() as fixture:
        for registered_hook, callback in fixture_callbacks.items():
            if registered_hook in registered:
                fixture.enter_context(patch(callback, new=partial(_skip_project_callback, frappe.get_attr(callback))))
        return make_project()


@unittest.skipUnless(frappe is not None, "requires a Frappe installation")
class TestWindowsInspection(unittest.TestCase):
    def test_browser_inspection_rejects_renamed_xml_without_starting_project(self):
        from dinext_msproject.api import mpp_import_file

        source = b"<?xml version='1.0'?><Project/>"
        with patch.object(mpp_import_file, "extract_native_mpp") as reader:
            self.assertEqual(mpp_import_file._inspection("synthetic", source, allow_read=True), {
                "schemaVersion": 1, "status": "wrong_format", "sourceSha256": sha256(source).hexdigest(),
            })
        reader.assert_not_called()

    def test_retry_after_the_windows_launcher_times_out_before_writing_a_report(self):
        from dinext_msproject import mpp_project_2019

        report = {"status": "wrong_format", "sourceSha256": sha256(SOURCE).hexdigest()}
        failed = CompletedProcess([], 1, stderr=b"<3>WSL (76482 - ) ERROR: UtilAcceptVsock:281: accept4 failed 110\n")
        with TemporaryDirectory() as directory:
            def inspect(arguments, **kwargs):
                if run.call_count == 1:
                    return failed
                self.assertTrue(arguments[0].lower().endswith("powershell.exe"))
                encoded = arguments[arguments.index("-EncodedCommand") + 1]
                script = base64.b64decode(encoded).decode("utf-16-le")
                serialized = script.split("'")[1]
                native = json.loads(base64.b64decode(serialized).decode())
                self.assertEqual(native, [r"C:\test", "extract", "2019", r"C:\test\source.mpp", r"C:\test\report.json"])
                Path(directory, "report.json").write_text(json.dumps(report), encoding="utf-8")
                return CompletedProcess(arguments, 3, stderr=b"")

            with (patch.object(mpp_project_2019, "TemporaryDirectory", return_value=nullcontext(directory)),
                  patch.object(mpp_project_2019, "require_probe", return_value=Path("/synthetic/probe.exe")),
                  patch.object(mpp_project_2019, "_probe_environment", return_value={}),
                  patch.object(mpp_project_2019, "_log_probe"),
                  patch.object(mpp_project_2019.subprocess, "check_output", return_value=r"C:\test"),
                  patch.object(mpp_project_2019.subprocess, "run", side_effect=inspect) as run):
                self.assertEqual(mpp_project_2019.extract_native_mpp(SOURCE), report)
                self.assertEqual(run.call_count, 2)

    def test_runner_leaves_a_partial_report_alone_and_does_not_retry_open_project(self):
        from dinext_msproject import mpp_project_2019

        with TemporaryDirectory() as directory:
            report = Path(directory, "report.json")
            report.touch()
            scenarios = (
                (b"<3>WSL (76482 - ) ERROR: UtilAcceptVsock:281: accept4 failed 110\n", report),
                (b"Close Project before starting a probe.", Path(directory, "missing.json")),
            )
            for error, output in scenarios:
                with self.subTest(error=error):
                    failure = CompletedProcess([], 1, stderr=error)
                    with patch.object(mpp_project_2019.subprocess, "run", return_value=failure) as run:
                        self.assertIs(mpp_project_2019._run_probe(["probe.exe"], {}, output), failure)
                        run.assert_called_once()

    def test_windows_launcher_retry_uses_the_original_request_budget(self):
        from dinext_msproject import mpp_project_2019

        clock = 0
        budgets = []

        def launch(arguments, *, timeout, **kwargs):
            nonlocal clock
            budgets.append(timeout)
            if len(budgets) == 1:
                clock = 98
                return CompletedProcess(arguments, 1, stderr=b"<3>WSL (7) ERROR: UtilAcceptVsock:281: accept4 failed 110\n")
            return CompletedProcess(arguments, 0, stderr=b"")

        with (patch.object(mpp_project_2019, "monotonic", side_effect=lambda: clock),
              patch.object(mpp_project_2019, "_log_probe"),
              patch.object(mpp_project_2019.subprocess, "check_output", return_value=r"C:\probe.exe"),
              patch.object(mpp_project_2019.subprocess, "run", side_effect=launch)):
            result = mpp_project_2019._run_probe(["probe.exe", "extract"], {}, deadline=105)

        self.assertEqual(result.returncode, 0)
        self.assertEqual(budgets, [105, 7])

    def test_native_export_reconnects_after_both_windows_launchers_time_out(self):
        from dinext_msproject import mpp_project_2019

        launcher_timeout = b"<3>WSL (7) ERROR: UtilAcceptVsock:281: accept4 failed 110\n"
        staging = []
        commands = []

        def windows_path(command, **kwargs):
            path = Path(command[-1])
            if path.is_dir():
                staging.append(path)
            return r"C:\test"

        def launch(arguments, *, timeout, **kwargs):
            commands.append(Path(arguments[0]).name)
            self.assertEqual(timeout, 105)
            if len(commands) <= 2:
                return CompletedProcess(arguments, 1, stderr=launcher_timeout)
            self.assertFalse(staging[0].exists())
            (staging[-1] / "schedule.mpp").write_bytes(SOURCE)
            (staging[-1] / "report.json").write_text('{"passed":true}')
            (staging[-1] / "working-content.sha256").write_text("a" * 64)
            return CompletedProcess(arguments, 0, stderr=b"")

        with (patch.object(mpp_project_2019, "require_probe", return_value=Path("/synthetic/probe.exe")),
              patch.object(mpp_project_2019, "_probe_environment", return_value={}),
              patch.object(mpp_project_2019, "monotonic", return_value=0),
              patch.object(mpp_project_2019, "_log_probe"),
              patch.object(mpp_project_2019.subprocess, "check_output", side_effect=windows_path),
              patch.object(mpp_project_2019.subprocess, "run", side_effect=launch)):
            report, output, _ = mpp_project_2019.render_native_mpp(
                "{}", contractor=False, max_bytes=1024, deadline=105)

        self.assertTrue(report["passed"])
        self.assertEqual(output, SOURCE)
        self.assertEqual(commands, ["probe.exe", "powershell.exe", "probe.exe"])
        self.assertEqual(len(staging), 2)

    def test_import_preserves_native_timeout_as_a_temporary_failure(self):
        from dinext_msproject import mpp_project_2019

        with (patch.object(mpp_project_2019, "require_probe", return_value=Path("/synthetic/probe.exe")),
              patch.object(mpp_project_2019, "_probe_environment", return_value={}),
              patch.object(mpp_project_2019, "_log_probe"),
              patch.object(mpp_project_2019.subprocess, "check_output", return_value=r"C:\test"),
              patch.object(mpp_project_2019.subprocess, "run",
                           side_effect=mpp_project_2019.subprocess.TimeoutExpired(["probe.exe"], 5)) as launch):
            with self.assertRaises(mpp_project_2019.ExchangeError) as failure:
                mpp_project_2019.extract_native_mpp(SOURCE)

        self.assertEqual(failure.exception.code, "project_verification_timeout")
        self.assertEqual(failure.exception.status, 503)
        launch.assert_called_once()

    def test_native_export_reconnects_once_after_project_rpc_disconnect(self):
        from dinext_msproject import mpp_project_2019

        attempts = []

        def render(command, environment, artifact, report, *, deadline):
            self.assertEqual(deadline, 1000)
            attempts.append(artifact.parent)
            if len(attempts) == 1:
                report.write_text('{"passed":false}')
                return CompletedProcess(command, 3, stderr=b"dinext-mpp-error COMException 800706BA\n")
            self.assertNotEqual(attempts[0], attempts[1])
            self.assertFalse(attempts[0].exists())
            artifact.write_bytes(SOURCE)
            report.write_text('{"passed":true}')
            (artifact.parent / "working-content.sha256").write_text("a" * 64)
            return CompletedProcess(command, 0, stderr=b"")

        with (patch.object(mpp_project_2019, "require_probe", return_value=Path("/synthetic/probe.exe")),
              patch.object(mpp_project_2019, "monotonic", return_value=0),
              patch.object(mpp_project_2019, "_probe_environment", return_value={}),
              patch.object(mpp_project_2019.subprocess, "check_output", return_value=r"C:\test"),
              patch.object(mpp_project_2019, "_run_probe", side_effect=render)):
            report, output, _ = mpp_project_2019.render_native_mpp("{}", contractor=False, max_bytes=1024, deadline=1000)

        self.assertTrue(report["passed"])
        self.assertEqual(output, SOURCE)
        self.assertEqual(len(attempts), 2)

    def test_render_reads_the_working_digest_produced_during_export(self):
        from dinext_msproject import mpp_project_2019

        expected = "a" * 64
        with TemporaryDirectory() as directory:
            root = Path(directory)

            def render(arguments, **kwargs):
                if arguments[1] == "export-schedule":
                    (root / "schedule.mpp").write_bytes(SOURCE)
                    (root / "report.json").write_text("{}", encoding="utf-8")
                    (root / "working-content.sha256").write_text(expected, encoding="ascii")
                return CompletedProcess(arguments, 0, stdout=expected.encode(), stderr=b"")

            with (patch.object(mpp_project_2019, "TemporaryDirectory", return_value=nullcontext(directory)),
                  patch.object(mpp_project_2019, "require_probe", return_value=Path("/synthetic/probe.exe")),
                  patch.object(mpp_project_2019, "_probe_environment", return_value={}),
                  patch.object(mpp_project_2019.subprocess, "check_output", return_value=r"C:\test"),
                  patch.object(mpp_project_2019.subprocess, "run", side_effect=render) as run):
                result, artifact, _ = mpp_project_2019.render_native_mpp("{}", contractor=False, max_bytes=1024)
                self.assertEqual((result["workingContentSha256"], artifact), (expected, SOURCE))
                run.assert_called_once()


@unittest.skipUnless(frappe is not None, "requires a Frappe/ERPNext test site")
class TestFrappeMppImport(FrappeTestCase):
    def setUp(self):
        from dinext_msproject.api import mpp, profiles
        from dinext_msproject.tests.fixtures import make_project

        frappe.set_user("Administrator")
        self.project = _existing_project_fixture(make_project)
        self.api = mpp
        self.profiles = profiles
        self.profile_id = uuid4().hex
        self.profiles.save_draft(self.profile_id, {
            "label": "Synthetic initial import", "projectType": None, "isDefault": False,
            "profile": {"schemaVersion": 1, "template": {"id": "initial-import", "version": 1}, "mappings": []},
        })
        self.publish()
        self.inputs = {
            "project_id": self.project.name, "source_name": "synthetic-initial-import.mpp",
            "source_base64": base64.b64encode(SOURCE).decode(), "extraction": extraction(),
            "profile_id": self.profile_id, "compatibility_confirmed": True, "accept_default_dates": True,
        }

    def publish(self):
        check = self.profiles.preview(self.profile_id)
        result = self.profiles.publish(self.profile_id, str(uuid4()), check["previewToken"], check["activeRevision"])
        self.assertIn("profileVersion", result)

    def test_file_only_import_uses_native_inspection_and_requires_its_preview(self):
        from dinext_msproject.api import mpp_import_file

        report = scheduled_plan()
        report["reader"].update(edition=2019, editionConfirmed=True)
        args = {key: self.inputs[key] for key in ("project_id", "source_name", "source_base64", "profile_id")}
        with (patch.object(mpp_import_file, "_require_oauth"),
              patch.object(mpp_import_file, "probe_build", return_value=["fixture-build"]),
              patch.object(mpp_import_file, "extract_native_mpp", return_value=report) as inspect):
            self.assertEqual(mpp_import_file.confirm(**args, preview_token="absent", request_id=str(uuid4())),
                             {"code": "preview_changed"})
            preview = mpp_import_file.preview(**args)
            self.assertTrue(preview["canCommit"], preview)
            self.assertEqual(preview["reader"]["edition"], 2019)
            self.assertFalse(frappe.db.exists("Task", {"project": self.project.name}))
            request = {**args, "preview_token": preview["previewToken"], "request_id": str(uuid4())}
            controller = type(self.project)
            with patch.object(controller, "update_project", autospec=True,
                              side_effect=controller.update_project) as rollup:
                confirmed = mpp_import_file.confirm(**request)
            self.assertEqual(confirmed.get("status"), "draft", confirmed)
            rollup.assert_called_once()
            tasks = confirmed["taskIds"]
            group = frappe.get_doc("Task", tasks["9"])
            self.assertEqual([row.task for row in group.depends_on], [tasks["10"], tasks["11"]])
            with patch.object(mpp_import_file, "_inspection", side_effect=AssertionError("inspection cache expired")):
                self.assertEqual(mpp_import_file.confirm(**request), confirmed)
        inspect.assert_called_once()
        self.assertEqual(inspect.call_args.args, (SOURCE,))

    def test_current_export_preserves_minutes_after_ordinary_title_edit(self):
        from dinext_msproject.frappe_export_projection import current_schedule_without_matching_revision
        from dinext_msproject.frappe_schedule import revision_schedule

        arguments = {**self.inputs, "extraction": scheduled_plan(), "schedule_projection": True}
        preview = self.api.preview_import(**arguments)
        self.assertTrue(preview["canCommit"], preview)
        receipt = self.api.commit_import(**arguments, preview_token=preview["previewToken"], request_id=str(uuid4()))
        schedule = revision_schedule(self.project.name, receipt["scheduleRevisionId"])
        uid, task_id = next(iter(schedule["taskIds"].items()))
        task = frappe.get_doc("Task", task_id)
        task.subject = "New title saved by the standard Task form"
        task.save()

        current = current_schedule_without_matching_revision(self.project.name).snapshot
        expected = schedule["recalculated"]
        for row in expected["model"]["tasks"]:
            if str(row["uniqueId"]) == uid:
                row["name"] = task.subject
        self.assertEqual(current, expected)

    def test_preview_has_no_writes_and_confirm_repeats_one_private_draft(self):
        unconfirmed = self.api.preview_import(**{**self.inputs, "accept_default_dates": False})
        default_dates = unconfirmed["targetDefaultDates"]
        if "dinext_project_tasks_gantt" in frappe.get_installed_apps():
            self.assertTrue(default_dates["start"], unconfirmed)
        if any(default_dates.values()):
            self.assertFalse(unconfirmed["canCommit"], unconfirmed)
            self.assertIsNone(unconfirmed["previewToken"])
            missing = next(issue for issue in unconfirmed["issues"] if issue["code"] == "default_dates_not_confirmed")
            self.assertEqual(missing["source"], {"start": None, "finish": None})
            self.assertEqual(missing["expected"], default_dates)
        checked = self.api.preview_import(**self.inputs)
        self.assertTrue(checked.get("canCommit"), checked)
        self.assertEqual(self.api.preview_import(**self.inputs)["previewToken"], checked["previewToken"])
        self.assertEqual(frappe.db.count("Task", {"project": self.project.name}), 0)
        self.assertEqual(frappe.db.count("MS Project Initial Import", {"project": self.project.name}), 0)

        outdated_defaults = {"start": "2000-01-01", "finish": "2000-01-02"}
        with patch.object(self.api, "_expected_task_dates", return_value=outdated_defaults):
            outdated = self.api.preview_import(**self.inputs)
        stale = {"preview_token": outdated["previewToken"], "request_id": str(uuid4()), **self.inputs}
        self.assertEqual(self.api.commit_import(**stale), {"code": "preview_changed"})

        request = {"preview_token": checked["previewToken"], "request_id": str(uuid4()), **self.inputs}
        if any(default_dates.values()):
            self.assertEqual(self.api.commit_import(**{**request, "accept_default_dates": False}), {"code": "preview_changed"})
        result = self.api.commit_import(**request)
        self.assertEqual(result.get("status"), "draft", result)
        self.assertEqual(self.api.commit_import(**request), result)
        self.assertEqual(frappe.db.get_value("MS Project Initial Import", self.project.name, "project"), self.project.name)
        self.assertEqual(frappe.db.count("Task", {"project": self.project.name}), 1)
        task = frappe.get_doc("Task", result["taskIds"]["9"])
        self.assertEqual(task.subject, "Подготовка")
        self.assertEqual(str(task.exp_start_date) if task.exp_start_date else None, default_dates["start"])
        self.assertEqual(str(task.exp_end_date) if task.exp_end_date else None, default_dates["finish"])
        attachment = frappe.get_doc("File", result["sourceFileId"])
        self.assertEqual(attachment.get_content(), SOURCE)
        self.assertEqual((attachment.is_private, attachment.attached_to_name), (1, self.project.name))
        request["request_id"] = str(uuid4())
        self.assertEqual(self.api.commit_import(**request)["code"], "project_already_imported")

    def test_native_default_change_rolls_back_import(self):
        outdated_defaults = {"start": "2000-01-01", "finish": "2000-01-02"}
        with patch.object(self.api, "_expected_task_dates", return_value=outdated_defaults):
            outdated = self.api.preview_import(**self.inputs)
            request = {**self.inputs, "preview_token": outdated["previewToken"], "request_id": str(uuid4())}
            self.assertEqual(self.api.commit_import(**request), {"code": "native_task_changed"})
        scope = {"project": self.project.name}
        self.assertEqual(frappe.db.count("Task", scope), 0)
        self.assertEqual(frappe.db.count("MS Project Initial Import", scope), 0)
        self.assertEqual(frappe.db.count("File", {"attached_to_doctype": "Project", "attached_to_name": self.project.name}), 0)

    def test_changed_profile_and_extraction_invalidate_the_same_preview(self):
        checked = self.api.preview_import(**self.inputs)
        self.assertTrue(checked.get("canCommit"), checked)
        request = {"preview_token": checked["previewToken"], "request_id": str(uuid4()), **self.inputs}
        changed = extraction()
        for phase in ("onOpen", "recalculated"):
            changed[phase]["model"]["tasks"][0]["name"] = "Название было изменено"
        self.assertEqual(self.api.commit_import(**{**request, "extraction": changed})["code"], "preview_changed")
        self.publish()
        self.assertEqual(self.api.commit_import(**request)["code"], "preview_changed")
        self.assertEqual(frappe.db.count("Task", {"project": self.project.name}), 0)

    def test_existing_project_replay_requires_current_scope_for_tasks_and_source(self):
        uploaded = SOURCE + uuid4().bytes
        plan = extraction()
        plan["sourceSha256"] = sha256(uploaded).hexdigest()
        inputs = {**self.inputs, "extraction": plan, "source_base64": base64.b64encode(uploaded).decode()}
        checked = self.api.preview_import(**inputs)
        self.assertTrue(checked.get("canCommit"), checked)
        request = {**inputs, "preview_token": checked["previewToken"], "request_id": str(uuid4())}
        result = self.api.commit_import(**request)
        self.assertEqual(result.get("status"), "draft", result)
        self.assertEqual(self.api.commit_import(**request), result)
        task = next(iter(result["taskIds"].values()))
        source = result["sourceFileId"]

        frappe.db.set_value("Task", task, "project", None)
        with self.subTest("a task no longer belongs to the original Project"):
            self.assertEqual(self.api.commit_import(**request), {"code": "forbidden"})
        frappe.db.set_value("Task", task, "project", self.project.name)

        frappe.db.set_value("File", source, {"attached_to_doctype": "Task", "attached_to_name": task})
        with self.subTest("the file remains readable but is attached to another record"):
            self.assertTrue(frappe.get_doc("File", source).has_permission("read"))
            self.assertEqual(self.api.commit_import(**request), {"code": "forbidden"})
        frappe.db.set_value("File", source, {"attached_to_doctype": "Project", "attached_to_name": self.project.name})

        path = Path(frappe.get_doc("File", source).get_full_path())
        self.assertEqual(path.read_bytes(), uploaded)
        with self.subTest("the attachment no longer contains the original bytes"):
            try:
                path.write_bytes(uploaded + b"synthetic storage drift")
                self.assertEqual(self.api.commit_import(**request), {"code": "forbidden"})
            finally:
                path.write_bytes(uploaded)

        native_exists = frappe.db.exists

        def before_commit_visibility(doctype, *args, **kwargs):
            if doctype == self.api._IMPORT:
                return None
            return native_exists(doctype, *args, **kwargs)

        with self.subTest("the transaction's visible snapshot predates the locking read"), patch.object(
            frappe.db, "exists", before_commit_visibility,
        ):
            self.assertEqual(self.api.commit_import(**request), {"code": "import_busy"})
        self.assertEqual(self.api.commit_import(**request), result)

    def test_import_keeps_existing_attachment_with_an_equivalent_storage_name(self):
        identifier = uuid4()
        original = SOURCE + identifier.bytes
        previous = frappe.get_doc({"doctype": "File", "file_name": f"mpp-{identifier.hex}_copy.mpp",
                                   "content": original, "is_private": 1, "attached_to_doctype": "Project",
                                   "attached_to_name": self.project.name}).insert()
        previous_path = Path(previous.get_full_path())
        self.assertEqual(previous_path.read_bytes(), original)
        source = SOURCE + uuid4().bytes
        plan = extraction()
        plan["sourceSha256"] = sha256(source).hexdigest()
        source_name = f"mpp-{identifier.hex}#copy.mpp"
        inputs = {**self.inputs, "source_name": source_name, "extraction": plan,
                  "source_base64": base64.b64encode(source).decode()}

        preview = self.api.preview_import(**inputs)
        self.assertTrue(preview["canCommit"], preview)
        result = self.api.commit_import(**inputs, preview_token=preview["previewToken"], request_id=str(uuid4()))
        self.assertEqual(result.get("status"), "draft", result)
        stored = frappe.get_doc("File", result["sourceFileId"])
        self.assertEqual(stored.get_content(), source)
        self.assertEqual(previous_path.read_bytes(), original)
        self.assertNotEqual(stored.file_url, previous.file_url)

    def test_import_receipt_rejects_a_recreated_task_with_the_same_name(self):
        preview = self.api.preview_import(**self.inputs)
        self.assertTrue(preview["canCommit"], preview)
        request = {**self.inputs, "preview_token": preview["previewToken"], "request_id": str(uuid4())}
        result = self.api.commit_import(**request)
        self.assertEqual(result.get("status"), "draft", result)
        task_id = result["taskIds"]["9"]
        original_creation = frappe.db.get_value("Task", task_id, "creation")
        review_json = frappe.db.get_value(self.api._IMPORT, self.project.name, "review_json")
        legacy_review = json.loads(review_json)
        legacy_review.pop("taskCreatedAt", None)
        frappe.db.set_value(self.api._IMPORT, self.project.name, "review_json", json.dumps(legacy_review))
        self.assertEqual(self.api.commit_import(**request), result)

        frappe.delete_doc("Task", task_id)
        replacement = frappe.get_doc({"doctype": "Task", "subject": "Synthetic replacement",
                                      "project": self.project.name}).insert()
        self.assertEqual(replacement.name, task_id)
        with self.subTest("historical receipt whose Task name is now used by a newer Task"):
            self.assertEqual(self.api.commit_import(**request), {"code": "forbidden"})
        frappe.db.set_value(self.api._IMPORT, self.project.name, "review_json", review_json)
        frappe.db.set_value("Task", task_id, "creation", original_creation - timedelta(seconds=1), update_modified=False)
        with self.subTest("receipt with the original task creation time stored rejects an older substitute"):
            self.assertEqual(self.api.commit_import(**request), {"code": "forbidden"})

    def test_import_keeps_same_name_attachments_distinct_in_project(self):
        identifier = uuid4()
        source_name = f"mpp-{identifier.hex}.mpp"
        original = SOURCE + identifier.bytes
        previous = frappe.get_doc({"doctype": "File", "file_name": source_name, "content": original,
                                   "is_private": 1, "attached_to_doctype": "Project",
                                   "attached_to_name": self.project.name}).insert()
        inputs = {**self.inputs, "source_name": source_name}
        preview = self.api.preview_import(**inputs)
        self.assertTrue(preview["canCommit"], preview)
        result = self.api.commit_import(**inputs, preview_token=preview["previewToken"], request_id=str(uuid4()))
        self.assertEqual(result.get("status"), "draft", result)
        uploaded = frappe.get_doc("File", result["sourceFileId"])
        self.assertNotEqual(uploaded.file_name, previous.file_name)
        self.assertEqual(uploaded.get_content(), SOURCE)
        self.assertEqual(Path(previous.get_full_path()).read_bytes(), original)
        review = frappe.db.get_value(self.api._IMPORT, {"project": self.project.name}, "review_json")
        self.assertEqual(json.loads(review)["sourceName"], source_name)

    def test_native_file_size_limit_applies_to_preview_and_confirm(self):
        source = SOURCE + bytes(1024 * 1024)
        plan = extraction()
        plan["sourceSha256"] = sha256(source).hexdigest()
        inputs = {**self.inputs, "extraction": plan, "source_base64": base64.b64encode(source).decode()}
        native_settings = frappe.get_system_settings
        max_size_mib = 2

        def file_size_setting(key):
            return max_size_mib if key == "max_file_size" else native_settings(key)

        with (patch.object(self.api, "get_max_file_size", return_value=2 * 1024 * 1024),
              patch.object(frappe, "get_system_settings", side_effect=file_size_setting)):
            preview = self.api.preview_import(**inputs)
            self.assertTrue(preview["canCommit"], preview)
            request = {**inputs, "preview_token": preview["previewToken"], "request_id": str(uuid4())}
            max_size_mib = 1
            self.assertEqual(self.api.preview_import(**inputs), {"code": "source_too_large"})
            self.assertEqual(self.api.commit_import(**request), {"code": "source_too_large"})
        self.assertFalse(frappe.db.exists("Task", {"project": self.project.name}))

    def test_imported_source_is_removed_only_after_the_last_reference(self):
        preview = self.api.preview_import(**self.inputs)
        self.assertTrue(preview["canCommit"], preview)
        result = self.api.commit_import(**self.inputs, preview_token=preview["previewToken"], request_id=str(uuid4()))
        self.assertEqual(result.get("status"), "draft", result)
        source = frappe.get_doc("File", result["sourceFileId"])
        path = Path(source.get_full_path())
        alias = source.create_attachment_copy("Task", result["taskIds"]["9"])
        self.assertEqual(alias.file_url, source.file_url)

        def run_source_cleanup(name):
            queued = len(frappe.db.after_commit._functions)
            frappe.delete_doc("File", name)
            self.assertEqual(path.read_bytes(), SOURCE)
            callbacks = [callback for callback in list(frappe.db.after_commit._functions)[queued:]
                         if callback.__module__ == self.api.mpp_source.__name__]
            self.assertEqual(len(callbacks), 1)
            callbacks[0]()

        run_source_cleanup(source.name)
        self.assertEqual(path.read_bytes(), SOURCE)
        run_source_cleanup(alias.name)
        self.assertFalse(path.exists())

    def test_file_alias_cannot_make_the_imported_source_public(self):
        preview = self.api.preview_import(**self.inputs)
        self.assertTrue(preview["canCommit"], preview)
        result = self.api.commit_import(**self.inputs, preview_token=preview["previewToken"], request_id=str(uuid4()))
        self.assertEqual(result.get("status"), "draft", result)
        source = frappe.get_doc("File", result["sourceFileId"])
        alias = source.create_attachment_copy("Task", result["taskIds"]["9"])
        alias.is_private = 0
        with self.assertRaises(frappe.PermissionError):
            alias.save()
        self.assertEqual(frappe.db.get_value("File", alias.name, "file_url"), source.file_url)
        self.assertEqual(Path(source.get_full_path()).read_bytes(), SOURCE)

    def test_import_rejects_a_source_file_that_does_not_match_the_uploaded_mpp(self):
        from frappe.model.document import Document

        identifier = uuid4()
        source = SOURCE + identifier.bytes
        plan = scheduled_plan()
        plan["sourceSha256"] = sha256(source).hexdigest()
        inputs = {**self.inputs, "source_name": f"mpp-source-check-{identifier.hex}.mpp", "extraction": plan,
                  "source_base64": base64.b64encode(source).decode(), "schedule_projection": True}
        checked = self.api.preview_import(**inputs)
        self.assertTrue(checked["canCommit"], checked)
        request = {**inputs, "preview_token": checked["previewToken"], "request_id": str(uuid4())}
        inserted_paths = []
        insert = Document.insert

        def alter_persisted_source(doc, *args, **kwargs):
            inserted = insert(doc, *args, **kwargs)
            if doc.doctype == "File" and doc.attached_to_name == self.project.name:
                path = Path(doc.get_full_path())
                self.assertEqual(path.read_bytes(), source)
                inserted_paths.append(path)
                path.write_bytes(source + b"synthetic storage fault")
            return inserted

        with patch.object(Document, "insert", alter_persisted_source):
            rejected = self.api.commit_import(**request)
        self.assertEqual(rejected, {"code": "source_attachment_failed"})
        self.assertEqual(len(inserted_paths), 1)
        self.assertFalse(inserted_paths[0].exists())
        for doctype in ("Task", "MS Project Schedule Revision", "MS Project Initial Import"):
            self.assertFalse(frappe.db.exists(doctype, {"project": self.project.name}), doctype)
        self.assertFalse(frappe.db.exists("File", {"attached_to_doctype": "Project", "attached_to_name": self.project.name}))

    def test_rolls_back_native_tasks_source_and_revision_after_receipt_insert_fails(self):
        from frappe.model.document import Document

        identifier = uuid4()
        source = SOURCE + identifier.bytes
        plan = scheduled_plan()
        plan["sourceSha256"] = sha256(source).hexdigest()
        inputs = {**self.inputs, "source_name": f"mpp-rollback-{identifier.hex}.mpp", "extraction": plan,
                  "source_base64": base64.b64encode(source).decode(), "schedule_projection": True}
        checked = self.api.preview_import(**inputs)
        self.assertTrue(checked["canCommit"], checked)
        request = {**inputs, "preview_token": checked["previewToken"], "request_id": str(uuid4())}
        scope = {"project": self.project.name}
        attachment_scope = {"attached_to_doctype": "Project", "attached_to_name": self.project.name}
        saved_paths = []
        native_insert = Document.insert

        def publish_rolled_back_attachment():
            self.fail("the rolled back attachment reached the after-commit queue")

        def fail_after_receipt_insert(doc, *args, **kwargs):
            inserted = native_insert(doc, *args, **kwargs)
            if doc.doctype == "MS Project Initial Import" and doc.project == self.project.name:
                self.assertEqual(frappe.db.count("Task", scope), 3)
                self.assertEqual(frappe.db.count("MS Project Schedule Revision", scope), 1)
                self.assertTrue(frappe.db.exists("MS Project Initial Import", doc.name))
                name = frappe.db.get_value("File", attachment_scope, "name")
                path = Path(frappe.get_doc("File", name).get_full_path())
                self.assertEqual(path.read_bytes(), source)
                saved_paths.append(path)
                frappe.db.after_commit.add(publish_rolled_back_attachment)
                raise frappe.ValidationError("Synthetic failure after the import receipt was inserted")
            return inserted

        with patch.object(Document, "insert", fail_after_receipt_insert):
            self.assertEqual(self.api.commit_import(**request), {"code": "native_import_validation_failed"})
        self.assertEqual(len(saved_paths), 1)
        self.assertFalse(saved_paths[0].exists())
        self.assertNotIn(publish_rolled_back_attachment, frappe.db.after_commit._functions)
        for doctype in ("Task", "MS Project Schedule Revision", "MS Project Initial Import"):
            self.assertEqual(frappe.db.count(doctype, scope), 0, doctype)
        self.assertEqual(frappe.db.count("File", attachment_scope), 0)

    def test_denies_guest_and_reports_nonempty_target_without_detail(self):
        import frappe.share

        checked = self.api.preview_import(**self.inputs)
        self.assertTrue(checked["canCommit"], checked)
        request = {**self.inputs, "preview_token": checked["previewToken"], "request_id": str(uuid4())}
        frappe.set_user("Guest")
        try:
            self.assertEqual(self.api.preview_import(**self.inputs), {"code": "forbidden"})
        finally:
            frappe.set_user("Administrator")
        reader = frappe.get_doc({"doctype": "User", "email": f"mpp-reader-{uuid4().hex}@example.invalid",
                                 "first_name": "Synthetic MPP reader", "send_welcome_email": 0}).insert()
        frappe.share.add("Project", self.project.name, user=reader.name, read=1)
        try:
            frappe.set_user(reader.name)
            target = frappe.get_doc("Project", self.project.name)
            self.assertTrue(target.has_permission("read"))
            self.assertFalse(target.has_permission("write"))
            self.assertEqual(self.api.commit_import(**request), {"code": "forbidden"})
        finally:
            frappe.set_user("Administrator")

        task = frappe.get_doc({"doctype": "Task", "project": self.project.name, "subject": "Already here"}).insert()
        report = self.api.preview_import(**self.inputs)
        self.assertFalse(report.get("canCommit"), report)
        self.assertIsNone(report["previewToken"])
        self.assertIn("target_not_empty", {issue["code"] for issue in report["issues"]})
        result = self.api.commit_import(**request)
        self.assertIn(result.get("code"), ("preview_changed", "target_not_empty"), result)
        self.assertEqual(frappe.get_all("Task", filters={"project": self.project.name}, pluck="name"), [task.name])
        self.assertEqual(frappe.db.get_value("Task", task.name, "subject"), "Already here")
        self.assertFalse(frappe.db.exists("MS Project Initial Import", {"project": self.project.name}))

    def test_dinext_blank_draft_is_allowed_and_completed_target_is_protected(self):
        frappe.db.set_value("Project", self.project.name, {"is_active": "No", "status": ""})
        report = self.api.preview_import(**self.inputs)
        self.assertTrue(report.get("canCommit"), report)
        frappe.db.set_value("Project", self.project.name, "status", "Completed")
        report = self.api.preview_import(**self.inputs)
        self.assertFalse(report.get("canCommit"), report)
        self.assertIn("target_not_draft", {issue["code"] for issue in report["issues"]})
