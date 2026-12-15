(() => {
  function addActions(treeview) {
    const page = treeview?.page;
    if (!page || page.dinextMppActions) return;
    page.dinextMppActions = true;

    const selectedProject = () => page.fields_dict?.project?.get_value();
    const forProject = action => () => {
      const projectId = selectedProject();
      if (!projectId) {
        frappe.show_alert({message: __("Select a project"), indicator: "orange"});
        return;
      }
      return action(projectId);
    };
    const group = __("MS Project");
    page.add_inner_button(__("Export to MPP"), forProject(projectId => dinext_msproject.downloadMpp(projectId)), group);
    if (frappe.boot?.dinext_msproject_show_addin_download === true) {
      page.add_inner_button(__("Download add-in"), () => dinext_msproject.downloadAddIn(), group);
    }
    page.get_inner_group_button(group).find("button").prepend(frappe.utils.icon("file", "sm", "mr-1"));

    if (!frappe.model.can_create("Task") && !frappe.model.can_write("Task")) return;
    page.add_inner_button(__("Import from MPP"), forProject(async projectId => {
      let response;
      try {
        response = await frappe.call({
          method: "frappe.client.has_permission", type: "GET",
          args: {doctype: "Project", docname: projectId, perm_type: "write"},
        });
      } catch {
        return;
      }
      if (selectedProject() !== projectId) return;
      if (!response.message?.has_permission) {
        frappe.msgprint(__("You do not have permission to import a schedule into this project."));
        return;
      }
      dinext_msproject.openImport(projectId, () => {
        if (selectedProject() === projectId) treeview.make_tree();
      });
    }), group);
  }

  // Task tree extensions are loaded in app order. Wrap the final onload handler.
  queueMicrotask(() => {
    frappe.provide("frappe.treeview_settings");
    const settings = frappe.treeview_settings.Task ??= {};
    const onload = settings.onload;
    settings.onload = function (treeview) {
      onload?.call(this, treeview);
      addActions(treeview);
    };
    addActions(frappe.views.trees?.Task);
  });
})();
