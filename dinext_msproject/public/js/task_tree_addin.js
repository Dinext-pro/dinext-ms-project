(() => {
  async function downloadAddIn() {
    try {
      const response = await fetch("/api/method/dinext_msproject.api.addin_release.download", {
        credentials: "same-origin",
        cache: "no-store",
      });
      if (response.status === 404) {
        frappe.msgprint(__("The Microsoft Project add-in is not available for download yet."));
        return;
      }
      const filename = response.headers.get("Content-Disposition")
        ?.match(/^attachment; filename="(Dinext-Project-AddIn-[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,5}\.exe)"$/)?.[1];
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
      frappe.msgprint(__("Could not download the Microsoft Project add-in."));
    }
  }

  frappe.provide("dinext_msproject");
  dinext_msproject.downloadAddIn = downloadAddIn;
})();
