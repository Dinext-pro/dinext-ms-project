(() => {
  async function downloadAddIn() {
    try {
      const response = await fetch("/api/method/dinext_msproject.api.addin_release.download", {
        credentials: "same-origin",
        cache: "no-store",
      });
      if (response.status === 404) {
        frappe.msgprint(__("The Project 2019 add-in is not available for download yet."));
        return;
      }
      const filename = response.headers.get("Content-Disposition")
        ?.match(/^attachment; filename="(Dinext-Project-2019-[0-9.]+\.exe)"$/)?.[1];
      if (!response.ok || !filename) throw new Error("Invalid installer download response");

      const url = URL.createObjectURL(await response.blob());
      const link = document.createElement("a");
      link.href = url;
      link.download = filename;
      document.body.append(link);
      link.click();
      link.remove();
      setTimeout(() => URL.revokeObjectURL(url), 1000);
    } catch {
      frappe.msgprint(__("Could not download the Project 2019 add-in."));
    }
  }

  function addDownload(treeview) {
    const page = treeview?.page;
    if (!page || page.dinextAddInDownload) return;
    page.add_inner_button(__("Download add-in for Project 2019"), downloadAddIn, __("Actions"));
    page.dinextAddInDownload = true;
  }

  // Run after all apps have declared their Task tree settings.
  queueMicrotask(() => {
    frappe.provide("frappe.treeview_settings");
    const settings = frappe.treeview_settings.Task ??= {};
    const onload = settings.onload;
    settings.onload = function (treeview) {
      onload?.call(this, treeview);
      addDownload(treeview);
    };
    addDownload(frappe.views.trees?.Task);
  });
})();
