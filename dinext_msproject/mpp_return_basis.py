"""Keep the private origin of a file issued for offline editing."""

import json
import re

import frappe
from frappe.model import get_permitted_fields

from dinext_msproject import frappe_schedule, mpp_import
from dinext_msproject.exchange import ExchangeError, _digest
from dinext_msproject.frappe_store import FrappeExchangeStore
from dinext_msproject.mpp_export import open_export_value, seal_export_value

RETURN_BASIS = "MS Project Return Basis"
_REFERENCE = re.compile(r"[0-9a-f]{32}", re.ASCII)


def accepts_return(project) -> bool:
    return project.docstatus == 0 and project.status not in ("Completed", "Cancelled") and project.has_permission("write")


def scope_from_revision(project_id: str, revision_id: str, *, lock: bool) -> dict:
    record, schedule = frappe_schedule._load_schedule_record(project_id, revision_id, lock=lock)
    return {
        "taskIds": schedule["taskIds"],
        "workerBindings": schedule["workerBindings"],
        "assignmentBindings": schedule.get("assignmentBindings", {}),
        "sourceFile": record.source_file,
        "sourceSha256": schedule["sourceSha256"],
    }


def capture(project_id: str, scope: dict | None) -> dict | None:
    if not scope:
        return None
    store = FrappeExchangeStore()
    with store.write_scope(project_id):
        store.revision(project_id)
        project = store.read_project(project_id, for_update=True)
        if not accepts_return(project):
            return None
        if frappe.db.count("Task", {"project": project_id}) != len(scope["taskIds"]):
            return None
        try:
            projection = frappe_schedule._check_scope(
                store, project, scope["taskIds"], lock=True, require_task_export=True,
                assignment_bindings=scope.get("assignmentBindings"), allow_untracked_assignments=True)
        except ExchangeError as error:
            if error.code not in ("schedule_scope_incomplete", "export_scope_incomplete",
                                  "schedule_projection_changed", "assignment_not_accessible"):
                raise
            return None
        return {**scope, "nativeProjection": projection,
                "projectFields": project_fields(project, lock=True),
                "scheduleRevisionId": frappe_schedule.latest_schedule_revision_id(project_id, lock=True),
                "taskOrder": task_order(scope["taskIds"], lock=True)}


def project_fields(project, *, lock: bool) -> dict:
    values = {key: str(project.get(key) or "") for key in
              ("company", "holiday_list", "expected_start_date", "expected_end_date", "project_type", "status")}
    calendar = project.holiday_list
    if not calendar and project.company:
        calendar = frappe.db.get_value("Company", project.company, "default_holiday_list", for_update=lock)
    modified = frappe.db.get_value("Holiday List", calendar, "modified", for_update=lock) if calendar else None
    return {**values, "effectiveCalendar": calendar or None, "calendarModified": str(modified) if modified else None}


def task_order(task_ids: dict, *, lock: bool) -> dict:
    field = "custom_tree_order"
    if field not in get_permitted_fields("Task", permission_type="read"):
        return {}
    return dict(frappe.db.get_values("Task", {"name": ["in", sorted(task_ids.values())]},
                                     ["name", field], order_by="name asc", for_update=lock))


def _binding(project_id: str, reference: str) -> str:
    return _digest(["mpp-file-return", 1, frappe.local.site, project_id, reference])


def save(project_id: str, reference: str, scope: dict, source: dict, baseline: dict,
         *, manual_summary: bool) -> None:
    if not isinstance(baseline, dict):
        raise ExchangeError("export_verification_failed", 422)
    before, _, issued = mpp_import._model(source)
    actual, _, observed = mpp_import._model(baseline)
    source_positions = sorted(issued.values(), key=lambda row: row["rowId"])
    file_positions = sorted(observed.values(), key=lambda row: row["rowId"])
    if len(source_positions) != len(file_positions) or len(before["resources"]) != len(actual["resources"]):
        raise ExchangeError("export_verification_failed", 422)
    task_aliases = {
        first["taskUniqueId"]: second["taskUniqueId"]
        for first, second in zip(source_positions, file_positions, strict=True)
    }
    resource_aliases = {
        first["uniqueId"]: second["uniqueId"]
        for first, second in zip(before["resources"], actual["resources"], strict=True)
    }
    task_ids = {str(task_aliases[int(uid)]): task_id for uid, task_id in scope["taskIds"].items()}
    native = scope["nativeProjection"]
    native_rows = {str(task_aliases[int(uid)]): value for uid, value in native["tasks"].items()}
    workers = {str(resource_aliases[int(uid)]): binding for uid, binding in scope.get("workerBindings", {}).items()
               if int(uid) in resource_aliases}
    # The writer verifies assignments per task and resource. Actual assignment UIDs belong to the output MPP.
    assignments = {(row["taskUniqueId"], row["resourceUniqueId"]): str(row["uniqueId"]) for row in actual["assignments"]}
    links = {
        assignments[task_aliases[row["taskUniqueId"]], resource_aliases[row["resourceUniqueId"]]]:
            {**binding, "taskUid": task_aliases[binding["taskUid"]]}
        for row in before["assignments"]
        if (binding := scope.get("assignmentBindings", {}).get(str(row["uniqueId"]))) is not None
    }
    result = {
        "taskIds": task_ids,
        "workerBindings": workers,
        "assignmentBindings": links,
        "projectFields": scope["projectFields"],
        "scheduleRevisionId": scope["scheduleRevisionId"],
        "taskOrder": scope["taskOrder"],
        "source": baseline,
        "sourceFile": scope.get("sourceFile"),
        "sourceSha256": scope.get("sourceSha256"),
        "nativeTasks": native_rows,
        "manualSummary": manual_summary,
    }
    ciphertext = seal_export_value(frappe.conf.get("encryption_key"), _binding(project_id, reference),
                                   "receipt", json.dumps(result, ensure_ascii=False).encode())
    frappe.get_doc({"doctype": RETURN_BASIS, "reference": reference, "project": project_id,
                    "basis_ciphertext": ciphertext}).insert(ignore_permissions=True)


def read(project, reference: str | None, *, lock: bool = False) -> dict:
    if not isinstance(reference, str) or not _REFERENCE.fullmatch(reference):
        raise ExchangeError("mpp_return_reference_required", 422)
    row = frappe.db.get_value(RETURN_BASIS, {"name": reference, "project": project.name},
                              "basis_ciphertext", for_update=lock)
    if not row:
        raise ExchangeError("mpp_return_wrong_project", 409)
    basis = json.loads(open_export_value(frappe.conf.get("encryption_key"), _binding(project.name, reference),
                                         "receipt", row))
    if not {"scheduleRevisionId", "taskOrder"} <= basis.keys():
        raise ExchangeError("mpp_return_reference_required", 422)
    if basis.get("sourceFile"):
        frappe_schedule._require_source_access(project, basis["sourceFile"], basis["sourceSha256"], lock=lock)
    if any(binding["kind"] == "worker" and not frappe_schedule.worker_access(binding["workerId"])
           for binding in basis["workerBindings"].values()):
        raise ExchangeError("schedule_worker_forbidden", 403)
    return basis
