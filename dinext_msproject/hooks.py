app_name = "dinext_msproject"
app_title = "MS Project Integration"
app_publisher = "Dinext"
app_description = "Microsoft Project Desktop integration for Dinext"
app_email = "support@dinext.ru"
app_license = "GPL-3.0-only"

required_apps = ["erpnext"]

doctype_js = {"Project": ["public/js/project_mpp_import.js", "public/js/project_mpp_export.js"]}

fixtures = [{"dt": "Role", "filters": [["name", "in", [
    "MS Project Contractor Exporter", "MS Project Profile Editor", "MS Project Profile Publisher",
]]]}]
