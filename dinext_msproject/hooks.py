app_name = "dinext_msproject"
app_title = "MS Project Integration"
app_publisher = "Dinext"
app_description = "Microsoft Project Desktop integration for Dinext"
app_email = "support@dinext.ru"
app_license = "GPL-3.0-only"

required_apps = ["erpnext"]

after_install = [
    "frappe.utils.password.get_encryption_key",
    "dinext_msproject.api.journal_oauth.ensure_client",
]
after_migrate = after_install
auth_hooks = ["dinext_msproject.api.journal_oauth.limit_journal_bearer"]
extend_bootinfo = "dinext_msproject.boot.extend_bootinfo"

doctype_js = {
    "Project Workload Assignment": "public/js/assignment_capacity.js",
}

doctype_tree_js = {
    "Task": [
        "public/js/project_mpp_import.js", "public/js/project_mpp_export.js", "public/js/task_tree_mpp.js",
        "public/js/task_tree_addin.js",
    ],
}

doc_events = {
    "Task": {
        "before_save": "dinext_msproject.frappe_schedule.defer_import_task_project_update",
    },
    "OAuth Authorization Code": {
        "before_insert": "dinext_msproject.api.journal_oauth.require_pkce_on_code",
    },
    "OAuth Bearer Token": {
        "before_insert": "dinext_msproject.api.journal_oauth.rotate_refresh_grant",
    },
    "File": {
        "before_validate": "dinext_msproject.mpp_source.keep_source_private",
        "validate": "dinext_msproject.mpp_source.validate_source_alias",
        "after_delete": "dinext_msproject.mpp_source.discard_unlinked_source",
    },
}

fixtures = [{"dt": "Role", "filters": [["name", "in", [
    "MS Project Contractor Exporter", "MS Project Profile Editor", "MS Project Profile Publisher",
]]]}]
