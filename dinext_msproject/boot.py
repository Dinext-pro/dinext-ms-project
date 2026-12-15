"""Expose the site setting used by the MS Project menu in Desk."""

import frappe
from frappe.utils import sbool


def extend_bootinfo(bootinfo) -> None:
    value = frappe.conf.get("ms_project_show_addin_download", False)
    bootinfo.dinext_msproject_show_addin_download = sbool(str(value).strip()) is True
