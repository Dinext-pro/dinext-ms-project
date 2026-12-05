(() => {
  const api = "/api/method/dinext_msproject.api.mpp_export.";
  const formats = {
    "internal-export": {
      label: __("Internal MPP"),
      start: "start_internal_schedule_export",
      download: "download_internal_export",
    },
    "contractor-export": {
      label: __("Contractor draft MPP"),
      start: "start_contractor_schedule_export",
      download: "download_contractor_export",
    },
  };

  async function request(method, params, post = false) {
    const url = api + method;
    const options = post ? {
      method: "POST",
      headers: {"Content-Type": "application/json", "X-Frappe-CSRF-Token": frappe.csrf_token},
      body: JSON.stringify(params),
    } : {};
    const response = await fetch(post ? url : url + "?" + new URLSearchParams(params), {
      ...options, cache: "no-store", signal: AbortSignal.timeout(60_000),
    });
    const result = (await response.json().catch(() => null))?.message;
    if (!response.ok || !result || result.code) {
      throw Object.assign(new Error(), {code: result?.code, status: response.status});
    }
    return result;
  }

  function displayFailure({code, status}) {
    const messages = {
      forbidden: __("You do not have permission to export this schedule."),
      stale_revision: __("The project changed. Refresh the available revision."),
      schedule_projection_changed: __("The project changed. Refresh the available revision."),
      profile_not_available: __("Select a published export profile for this project."),
      export_profile_changed: __("The export profile changed. Request a new MPP."),
      export_scope_incomplete: __("You do not have permission to export this schedule."),
      schedule_scope_incomplete: __("You do not have permission to export this schedule."),
      schedule_source_forbidden: __("You do not have access to the source schedule."),
      export_verifier_unconfigured: __("Project verification is unavailable for this export."),
      export_busy: __("The export is still being prepared. Try again."),
    };
    if (Object.hasOwn(messages, code)) return messages[code];
    if (code || (status >= 400 && status < 500)) return __("MPP export failed ({0}).", [code || status]);
    return __("The server response was lost. Try again.");
  }

  function renderRequests(panel, jobs) {
    if (!jobs.length) return;
    $("<h6>").text(__("Recent MPP requests")).appendTo(panel);
    const list = $("<ul class='list-group'>").appendTo(panel);
    for (const job of jobs) {
      const format = formats[job.purpose];
      const row = $("<li class='list-group-item'>").appendTo(list);
      const states = {ready: __("Ready"), pending: __("Awaiting Project verification"), unavailable: __("Unavailable")};
      const state = states[job.state];
      $("<div>").text([format.label, frappe.datetime.str_to_user(job.createdAt), state].join(" · ")).appendTo(row);
      if (job.state === "ready") {
        for (const [part, label] of [["mpp", __("Download MPP")], ["report", __("Download verification report")]]) {
          const query = new URLSearchParams({export_id: job.exportId, part});
          $("<a class='btn btn-default btn-xs mt-2 mr-2' target='_blank' rel='noopener'>")
            .attr("href", api + format.download + "?" + query).text(label).appendTo(row);
        }
      } else if (job.state === "pending") {
        $("<button type='button' class='btn btn-default btn-xs mt-2'>").text(__("Copy export request ID"))
          .on("click", () => frappe.utils.copy_to_clipboard(job.exportId)).appendTo(row);
      } else {
        $("<div>").text(displayFailure(job)).appendTo(row);
      }
    }
  }

  function openExport(projectId) {
    let current = null;
    let pendingStart = null;
    let busy = false;
    const dialog = new frappe.ui.Dialog({
      title: __("Export MPP"),
      fields: [
        {fieldtype: "HTML", fieldname: "revision"},
        {fieldtype: "Data", fieldname: "profile_id", label: __("Profile ID"), hidden: 1,
          description: __("Leave blank to use the default export profile.")},
        {fieldtype: "HTML", fieldname: "actions"},
        {fieldtype: "HTML", fieldname: "status"},
        {fieldtype: "HTML", fieldname: "requests"},
      ],
      primary_action_label: __("Refresh"),
      primary_action: () => run(load),
    });
    const field = name => dialog.fields_dict[name].$wrapper;
    const status = $("<p role='status' aria-live='polite'>").appendTo(field("status"));

    function render() {
      field("actions").empty();
      field("revision").empty();
      field("requests").empty();
      const revision = current?.revision;
      dialog.set_df_property("profile_id", "hidden", revision ? 0 : 1);
      if (revision) {
        $("<p>").text(__("Saved schedule from {0}", [frappe.datetime.str_to_user(revision.createdAt)]))
          .appendTo(field("revision"));
        for (const purpose of current.purposes) {
          $("<button type='button' class='btn btn-default btn-sm mb-2 mr-2'>").text(formats[purpose].label)
            .prop("disabled", busy).on("click", () => {
              if (purpose === "contractor-export") {
                const confirmation = frappe.confirm(__("Request a draft MPP for the contractor?"),
                  () => run(() => start(purpose)));
                // Bootstrap ignores dismissal while the modal is still opening.
                if (!confirmation.display) {
                  const buttons = confirmation.get_primary_btn().add(confirmation.get_secondary_btn())
                    .add(confirmation.get_close_btn());
                  buttons.prop("disabled", true);
                  confirmation.$wrapper.one("shown.bs.modal", () => buttons.prop("disabled", false));
                }
              } else {
                run(() => start(purpose));
              }
            }).appendTo(field("actions"));
        }
      } else if (current) {
        $("<p>").text(__("There is no saved schedule available for export with your permissions."))
          .appendTo(field("revision"));
      }
      renderRequests(field("requests"), current?.recentJobs || []);
    }

    async function load() {
      current = await request("project_schedule_exports", {project_id: projectId});
    }

    async function start(purpose) {
      const revision = current.revision;
      const args = {project_id: projectId, schedule_revision_id: revision.id, source_revision: revision.sourceRevision,
        profile_id: dialog.get_value("profile_id")?.trim() || null};
      if (purpose === "contractor-export") {
        args.confirmed_draft = true;
        args.require_verified = true;
      }
      const intent = JSON.stringify([purpose, args]);
      if (pendingStart?.intent !== intent) pendingStart = {intent, id: crypto.randomUUID()};
      const job = await request(formats[purpose].start, {...args, request_id: pendingStart.id}, true);
      if (!job.exportId || job.manifest) throw new Error();
      await load();
      pendingStart = null;
      status.text(__("MPP request sent for Project verification."));
    }

    async function run(action) {
      if (busy) return;
      busy = true;
      dialog.get_primary_btn().prop("disabled", true);
      field("actions").find("button").prop("disabled", true);
      status.text(__("Loading…"));
      try {
        await action();
        if (action === load) status.empty();
      } catch (error) {
        status.text(displayFailure(error));
      } finally {
        busy = false;
        dialog.get_primary_btn().prop("disabled", false);
        render();
      }
    }

    dialog.show();
    run(load);
  }

  frappe.ui.form.on("Project", {
    refresh(frm) {
      if (!frm.is_new()) frm.add_custom_button(__("Export MPP"), () => openExport(frm.doc.name));
    },
  });
})();
