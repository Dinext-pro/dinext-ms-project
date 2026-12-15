"""Read the native Dinext sources of a contractor draft export."""

from typing import TypedDict

import frappe
from frappe.utils import getdate

from dinext_msproject.exchange import ExchangeError, _digest
from dinext_msproject.frappe_schedule import _check_scope
from dinext_msproject.frappe_store import _TASK_LIMIT, FrappeExchangeStore
from dinext_msproject.mpp_native_export import dated_task_tree, native_schedule

_DATE_ONLY_FALLBACK = {"unsupported_native_export_graph", "native_schedule_dates_incompatible",
                       "native_schedule_duration_mismatch", "native_schedule_calendar_range"}


class NativeExportScope(TypedDict):
    taskIds: dict[str, str]
    holidayList: str | None
    calendarCompany: str | None


def capture_native_schedule(
    store: FrappeExchangeStore, project_id: str, working_week: list[list[list[int]]], *, use_task_titles: bool = False,
) -> tuple[dict, NativeExportScope, str, bool]:
    # Match native Task.save's order before freezing the applicable project calendar.
    versions = frappe.db.get_values("Task", filters={"project": project_id}, fieldname=["name", "modified"],
                                    order_by="name asc", limit=_TASK_LIMIT + 1, for_update=True)
    if len(versions) > _TASK_LIMIT:
        raise ExchangeError("project_too_large", 422)
    project = store.read_project(project_id, for_update=True)
    projection = _check_scope(store, project, {name: name for name, _ in versions}, lock=True,
                              require_task_export=use_task_titles, allow_untracked_assignments=use_task_titles)
    calendar, company = _read_calendar(project, allow_standard=use_task_titles)
    if project.get("custom_working_hours_on_date"):
        raise ExchangeError("unsupported_native_calendar", 422)
    rows = list(projection["tasks"].values())
    period = None
    if calendar is None:
        snapshot, task_ids = dated_task_tree(rows, working_week, set())
        date_only = True
    else:
        if not calendar.from_date or not calendar.to_date or any(not row.holiday_date for row in calendar.holidays):
            raise ExchangeError("native_schedule_calendar_range", 422)
        holidays = {getdate(row.holiday_date) for row in calendar.holidays}
        period = getdate(calendar.from_date), getdate(calendar.to_date)
        if period[0] > period[1] or any(not period[0] <= day <= period[1] for day in holidays):
            raise ExchangeError("native_schedule_calendar_range", 422)
        date_only = False
        try:
            snapshot, task_ids = native_schedule(rows, working_week, period, holidays)
            for field, stamp in (("expected_start_date", "projectStart"), ("expected_end_date", "projectFinish")):
                if project.get(field) and getdate(project.get(field)).isoformat() != snapshot[stamp][:10]:
                    raise ExchangeError("native_schedule_dates_incompatible", 422)
        except ExchangeError as error:
            if not use_task_titles or error.code not in _DATE_ONLY_FALLBACK:
                raise
            snapshot, task_ids = dated_task_tree(rows, working_week, holidays)
            date_only = True
    if use_task_titles:
        snapshot["title"] = "Project schedule"
        for task in snapshot["model"]["tasks"]:
            task["name"] = projection["tasks"][task_ids[str(task["uniqueId"])]]["subject"]
    scope: NativeExportScope = {"taskIds": task_ids, "holidayList": calendar.name if calendar else None,
                                "calendarCompany": company}
    revision = _digest([project.name, projection, scope, [day.isoformat() for day in period] if period else None, snapshot,
                        [(name, str(modified)) for name, modified in versions]])
    return snapshot, scope, revision, date_only


def check_native_export_scope(project_id: str, scope: NativeExportScope, *, lock: bool = True) -> None:
    """Check that the issuer can still read the concrete sources of the sealed job."""
    store = FrappeExchangeStore()
    project = store.read_project(project_id)
    _check_scope(store, project, scope["taskIds"], lock=lock, frozen_export=True)
    if lock:
        project = store.read_project(project_id, for_update=True)
    calendar, company = _read_calendar(project, lock=lock, allow_standard=scope["holidayList"] is None)
    if (calendar.name if calendar else None) != scope["holidayList"] or company != scope["calendarCompany"]:
        raise ExchangeError("export_source_changed", 409)


def _read_calendar(project, *, lock: bool = True, allow_standard: bool = False):
    fields = ["company", "holiday_list", "expected_start_date", "expected_end_date"]
    if project.meta.has_field("custom_working_hours_on_date"):
        fields.append("custom_working_hours_on_date")
    _require_fields(project, [(project.meta, field) for field in fields])
    calendar_id = project.holiday_list
    company_id = None
    if not calendar_id and project.company:
        company = _read_calendar_document("Company", project.company, lock=lock)
        _require_fields(company, [(company.meta, "default_holiday_list")])
        company_id, calendar_id = company.name, company.default_holiday_list
    if not calendar_id:
        if allow_standard:
            return None, company_id
        raise ExchangeError("native_schedule_calendar_required", 422)
    calendar = _read_calendar_document("Holiday List", calendar_id, lock=lock)
    meta = frappe.get_meta("Holiday")
    _require_fields(calendar, [(calendar.meta, "from_date"), (calendar.meta, "to_date"),
                               (calendar.meta, "holidays"), (meta, "holiday_date")])
    return calendar, company_id


def _read_calendar_document(doctype: str, name: str, *, lock: bool):
    try:
        doc = frappe.get_doc(doctype, name, for_update=lock)
        if doc.has_permission("read"):
            return doc
    except (frappe.DoesNotExistError, frappe.PermissionError):
        frappe.clear_last_message()
    raise ExchangeError("native_schedule_calendar_forbidden", 403)


def _require_fields(doc, fields) -> None:
    levels = doc.get_permlevel_access("read")
    for meta, name in fields:
        field = meta.get_field(name)
        if not field or (field.permlevel and frappe.session.user != "Administrator" and field.permlevel not in levels):
            raise ExchangeError("native_schedule_calendar_forbidden", 403)
