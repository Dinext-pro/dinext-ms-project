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
    page.add_inner_button(__("Export MPP"), forProject(projectId => dinext_msproject.openExport(projectId, true)));
    const actions = __("Actions");
    page.add_inner_button(__("MPP export options"),
      forProject(projectId => dinext_msproject.openExport(projectId, false)), actions);

    if (!frappe.model.can_create("Task")) return;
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
    }));

    if (frappe.model.can_create("Project")) {
      page.add_inner_button(__("New project from MPP"), async () => {
        await frappe.model.with_doctype("Project");
        dinext_msproject.openImport(null, projectId => page.fields_dict?.project?.set_value(projectId));
      }, actions);
    }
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
