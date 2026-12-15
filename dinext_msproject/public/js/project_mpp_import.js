(() => {
  function importError({code, status}) {
    if (status === 413 || code === "source_too_large") {
      return __("The MPP exceeds the site's upload limit.");
    }
    const messages = {
      forbidden: __("You do not have permission to import this schedule."),
      invalid_mpp_extraction: __("Microsoft Project could not verify the selected MPP."),
      desktop_extraction_failed: __("Microsoft Project could not verify the selected MPP."),
      export_verifier_unconfigured: __("Project verification is unavailable for this import."),
      export_project_busy: __("Finish the current action in Microsoft Project and try again."),
      project_verification_timeout: __("Microsoft Project took too long to check the MPP. Try again."),
      project_interop_disconnected: __("The connection to Microsoft Project was interrupted. Try again."),
      mpp_oauth_required: __("Sign in to Dinext to import MPP."),
      invalid_source_name: __("Choose a file with the .mpp extension."),
      source_read_failed: __("Could not read the selected MPP file."),
      source_digest_mismatch: __("The selected MPP changed during verification. Select it again."),
      profile_not_available: __("A default import profile is unavailable for this project."),
      preview_changed: __("The project or import profile changed. Preview the import again."),
      target_exists: __("A project with that name already exists."),
      target_not_empty: __("The target project already has tasks."),
      project_already_imported: __("The project already has an initial MPP import."),
      import_busy: __("An import is still in progress. Try the confirmation again."),
      mpp_return_reference_required: __("Export the current MPP from this project before uploading changes."),
      mpp_return_wrong_project: __("This MPP was not issued for the selected project."),
      mpp_return_task_set_changed: __("The list of tasks has changed. Export a new MPP before applying changes."),
      schedule_projection_changed: __("The schedule changed in Dinext after export. Export the current MPP again."),
      task_not_editable: __("You do not have permission to import this schedule."),
      task_fields_not_writable: __("You do not have permission to import this schedule."),
      native_write_forbidden: __("You do not have permission to import this schedule."),
      native_write_rejected: __("Dinext could not apply the changes with the current task rules."),
    };
    if (Object.hasOwn(messages, code)) return messages[code];
    if (code || status && status < 500 && status >= 400) return __("Import failed ({0}).", [code || status]);
    return __("The server response was lost. Try again.");
  }

  async function callImport(method, args, post = true) {
    const response = await dinext_msproject.mppFetch("dinext_msproject.api.mpp_import_file." + method, args, post);
    return dinext_msproject.mppJsonResult(response);
  }

  function confirmAgain(error) {
    return [408, 502, 504].includes(error.status) || (!error.code && !error.status &&
      (error instanceof TypeError || error.name === "TimeoutError"));
  }

  function base64(file) {
    return new Promise((resolve, reject) => {
      const reader = new FileReader();
      reader.onload = () => resolve(reader.result.split(",", 2)[1]);
      reader.onerror = () => reject(Object.assign(new Error(), {code: "source_read_failed"}));
      reader.readAsDataURL(file);
    });
  }

  function addTable(parent, headers, rows) {
    const container = $('<div class="table-responsive">').appendTo(parent);
    const table = $('<table class="table table-bordered table-sm">').appendTo(container);
    const header = $("<tr>").appendTo($("<thead>").appendTo(table));
    const body = $("<tbody>").appendTo(table);
    for (const label of headers) $("<th scope='col'>").text(label).appendTo(header);
    for (const values of rows) {
      const row = $("<tr>").appendTo(body);
      for (const value of values) {
        const label = value && typeof value === "object" ? JSON.stringify(value) : value;
        $("<td class='text-break'>").text(label ?? "–").appendTo(row);
      }
    }
  }

  function showReport(panel, report) {
    panel.empty();
    $("<h5>").text(report.title || __("Import preview")).appendTo(panel);
    const target = report.target;
    if (target) {
      addTable(panel, [__("Target project"), __("Company"), __("Project type"), __("Payment scheme")],
        [[target.projectName, target.company, target.projectType, target.paymentScheme]]);
    } else if (report.projectId) {
      $("<p>").text(__("Target project {0}", [report.projectId])).appendTo(panel);
    }
    if (report.updateExisting && report.changes.length) {
      addTable(panel, [__("Object"), __("Field"), __("At export"), __("Value in MPP")],
        report.changes.map(row => [row.name || __("Project"), changeField(row.field), row.before, row.after]));
    }
    const dates = report.period;
    if (dates) {
      addTable(panel, [__("Schedule"), __("Start"), __("Finish")], [
        [__("Saved in MPP"), dates.stored.start, dates.stored.finish],
        [__("Recalculated in Project"), dates.recalculated.start, dates.recalculated.finish],
      ]);
    }
    const counts = report.counts;
    if (counts) {
      const labels = {sections: __("Summary tasks"), tasks: __("Tasks"), milestones: __("Milestones"),
        dependencies: __("Dependencies"), calendars: __("Calendars"), resources: __("Resources"),
        assignments: __("Assignments")};
      const list = $("<ul class='list-inline'>").appendTo(panel);
      for (const [key, label] of Object.entries(labels)) {
        if (key in counts) $("<li class='list-inline-item'>").text(label + " · " + counts[key]).appendTo(list);
      }
    }
    if (report.tasks?.length) {
      const tasks = $("<details class='mb-3'>").appendTo(panel);
      $("<summary>").text(__("Tasks in the MPP")).appendTo(tasks);
      tasks.one("toggle", () => {
        const kinds = {section: __("Summary task"), task: __("Task"), milestone: __("Milestone")};
        const headers = [__("UID"), __("WBS"), __("Name"), __("Kind"), __("Saved start"), __("Saved finish"),
          __("Recalculated start"), __("Recalculated finish"), __("Profile fields")];
        addTable(tasks, headers, report.tasks.map(task => [task.taskUniqueId, task.wbs, task.name, kinds[task.kind],
          task.stored?.start, task.stored?.finish, task.recalculated?.start, task.recalculated?.finish,
          task.customValues]));
        if (report.tasks.some(task => task.baseline || task.progress)) {
          $("<h6>").text(__("Baseline and actual progress")).appendTo(tasks);
          const actualHeaders = [__("UID"), __("Name"), __("Baseline start"), __("Baseline finish"),
            __("Baseline work (minutes)"), __("Actual start"), __("Actual finish"), __("Work (minutes)"),
            __("Actual work (minutes)"), __("Duration complete (%)"), __("Work complete (%)")];
          const notCaptured = __("Not captured");
          addTable(tasks, actualHeaders, report.tasks.map(task => {
            const baseline = task.baseline;
            const progress = task.progress;
            const actual = progress?.actualDates;
            return [task.taskUniqueId, task.name, baseline?.start, baseline?.finish, baseline?.workMinutes,
              actual ? actual.start : notCaptured, actual ? actual.finish : notCaptured, progress?.workMinutes,
              progress?.actualWorkMinutes, progress?.percentComplete, progress?.percentWorkComplete];
          }));
        }
      });
    }
    if (!report.issues.length) return;
    const reasons = {
      compatibility_confirmation_required: __("Confirm the compatibility check in Microsoft Project."),
      source_schedule_changed: __("Project recalculation changed the saved value."),
      source_task_actual_date_changed: __("Project recalculation changed the saved actual dates."),
      source_task_progress_changed: __("Project recalculation changed the saved progress."),
      source_project_schedule_changed: __("Project recalculation changed the project schedule."),
      empty_source_plan: __("The MPP contains no tasks to import."),
      profile_fields_not_extracted: __("This import cannot read the custom fields required by the selected profile."),
      schedule_outside_target_project: __("Task dates fall outside the target project dates."),
      native_child_forecast_changed: __("Dinext would change the planned dates of this child task."),
      task_outside_native_parent_dates: __("The task falls outside the summary dates allowed by Dinext."),
      manual_summary_finish_projected: __("The Dinext summary ends on the latest child finish date. The minute revision keeps the original finish."),
      target_not_empty: __("The target project already has tasks."),
      target_not_draft: __("The target project is outside its initial draft state."),
      project_already_imported: __("The project already has an initial MPP import."),
      target_exists: __("A project with that name already exists."),
      additional_baseline: __("Confirm that the additional baseline will stay in the source MPP."),
      additional_baseline_in_source_only: __("The additional baseline will stay in the source MPP."),
      native_minute_recalculation_unverified: __("The minute schedule is stored in the revision. Dinext recalculation is unverified."),
      resource_assignments_retained_in_revision: __("Resource assignments are stored in the imported revision."),
      minute_dependencies_retained_in_revision: __("Minute dependencies are stored in the imported revision."),
      native_relations_unavailable: __("Task relations are unavailable in the target project."),
      unsupported_minute_lag: __("This dependency lag cannot be preserved."),
      broken_dependency: __("A dependency references a missing task."),
      dependency_cycle: __("The schedule contains circular dependencies."),
      calendar_data_incomplete: __("The MPP has incomplete calendar data."),
      calendar_exception_schedule_unverified: __("Microsoft Project could not verify the working hours in this calendar exception."),
      broken_assignment: __("An assignment references a missing task or resource."),
      worker_unavailable: __("The selected worker is unavailable."),
      wrong_format: __("The source file is outside the supported MPP format."),
      unsupported_mpp_format: __("This MPP format is unsupported."),
      desktop_open_failed: __("Microsoft Project could not open the MPP."),
      desktop_extraction_failed: __("Microsoft Project could not verify the selected MPP."),
      unsupported_manual_schedule_text: __("Microsoft Project could not validate the text in this manually scheduled field."),
      corrupt_mpp: __("Microsoft Project could not read the damaged MPP."),
      password_protected: __("The source MPP is password protected."),
      mpp_return_missing_task: __("An existing task is missing from the MPP."),
      mpp_return_name_conflict: __("The task name changed in both Dinext and the MPP."),
      mpp_return_schedule_conflict: __("The schedule changed in Dinext after export. Export the current MPP again."),
      mpp_return_project_conflict: __("The project settings changed in Dinext after export. Export the current MPP again."),
      mpp_return_protected_field: __("The MPP changes protected baseline, actual, or workload data."),
    };
    const taskNames = new Map((report.tasks || []).map(task => [task.taskUniqueId, task.name]));
    const entities = {
      source: __("Source file"), project: __("Project"), task: __("Task"), calendar: __("Calendar"),
      dependency: __("Dependency"), resource: __("Resource"), assignment: __("Assignment"), profile: __("Import profile"),
    };
    const fieldLabels = {
      start: __("Start"), finish: __("Finish"), durationMinutes: __("Duration (minutes)"),
      totalSlackMinutes: __("Total slack (minutes)"), freeSlackMinutes: __("Free slack (minutes)"),
      "progress.actualDates": __("Actual dates"), "progress.actualDates.start": __("Actual start"),
      "progress.actualDates.finish": __("Actual finish"), "progress.workMinutes": __("Work (minutes)"),
      "progress.actualWorkMinutes": __("Actual work (minutes)"), "progress.percentComplete": __("Duration complete (%)"),
      "progress.percentWorkComplete": __("Work complete (%)"),
    };
    function issueRow(issue, conflict) {
      const {type, id} = issue.object;
      const object = [entities[type] || type, id, type === "task" ? taskNames.get(id) : null];
      if (issue.parentTask) {
        const parent = issue.parentTask;
        object.push(__("Summary task {0}, saved finish {1}", [parent.id, parent.finish]));
      }
      const objectLabel = object.filter(value => value != null).join(" · ");
      const reason = Object.hasOwn(reasons, issue.code) ? reasons[issue.code] : __("Diagnostic {0}", [issue.code]);
      const field = Object.hasOwn(fieldLabels, issue.field) ? fieldLabels[issue.field] : issue.field;
      const valueDelta = typeof issue.source === "number" && typeof issue.expected === "number"
        && ["durationMinutes", "totalSlackMinutes", "freeSlackMinutes"].includes(issue.field)
        ? issue.expected - issue.source : null;
      const values = conflict
        ? [issue.base, issue.source, issue.expected]
        : [issue.source, issue.expected, issue.minutesDelta ?? valueDelta];
      return [issue.severity === "block" ? __("Blocked") : __("Warning"), objectLabel,
        conflict ? changeField(issue.field) : field, reason, ...values];
    }
    const headings = [__("Result"), __("Object"), __("Field"), __("Reason")];
    const conflicts = [], diagnostics = [];
    for (const issue of report.issues) {
      (report.updateExisting && issue.code.startsWith("mpp_return_") ? conflicts : diagnostics).push(issue);
    }
    if (conflicts.length) {
      addTable(panel, [...headings, __("At export"), __("Value in MPP"), __("Current value in Dinext")],
        conflicts.map(issue => issueRow(issue, true)));
    }
    if (diagnostics.length) {
      addTable(panel, [...headings, __("Source value"), __("Expected value"), __("Difference in minutes")],
        diagnostics.map(issue => issueRow(issue, false)));
    }
  }

  function changeField(key) {
    const fields = {
      name: __("Name"), start: __("Start"), finish: __("Finish"), durationMinutes: __("Duration (minutes)"),
      created: __("New task"), parent: __("Parent task"), parentTaskId: __("Parent task"), order: __("Task order"),
      manual: __("Task mode"), type: __("Task scheduling type"), summary: __("Summary task"), milestone: __("Milestone"),
      isGroup: __("Summary task"), isMilestone: __("Milestone"), calendar: __("Calendar"), wbs: __("WBS"),
      projectCalendar: __("Calendar"), projectStart: __("Start"), constraint: __("Constraint"), workMinutes: __("Work (minutes)"),
      dependencies: __("Dependencies"), relations: __("Dependencies"), dependsOn: __("Dependencies"),
      resources: __("Resources"), assignments: __("Assignments"), weekdays: __("Working week"),
      exceptions: __("Calendar exceptions"), statusDate: __("Status date"), progress: __("Actual progress"),
      planning: __("Schedule"), effortDriven: __("Effort driven"),
    };
    return fields[key] || key;
  }

  function openImport(projectId, onImported) {
    let revision = 0;
    let pending = null;
    let busy = false;
    let profilesReady = false;
    let multipleProfiles = false;
    let updateExisting = false;
    const resourceControls = new Map();
    const dialog = new frappe.ui.Dialog({
      title: __("Import from MPP"), size: "extra-large", static: true,
      on_page_show: () => action(),
      secondary_action_label: __("Close"),
      secondary_action: () => {
        if (!busy) dialog.hide();
      },
      fields: [
        {fieldtype: "HTML", fieldname: "source"},
        {fieldtype: "Select", fieldname: "profile_id", label: __("Import profile"), hidden: 1,
          onchange: () => invalidate()},
        {fieldtype: "Check", fieldname: "additional_baselines", hidden: 1,
          label: __("Keep additional baselines only in the source MPP"), onchange: () => invalidate()},
        {fieldtype: "Check", fieldname: "manual_summary_projection", hidden: 1,
          label: __("Use the latest child finish for the Dinext summary date"), onchange: () => invalidate()},
        {fieldtype: "HTML", fieldname: "resources"},
        {fieldtype: "HTML", fieldname: "status"},
        {fieldtype: "HTML", fieldname: "report"},
      ],
    });
    const field = name => dialog.fields_dict[name].$wrapper;
    const status = $("<p role='status' class='mt-3'>").appendTo(field("status"));
    const reportPanel = field("report");
    const resources = field("resources");
    const source = fileInput("source", __("Source MPP file"), ".mpp", "data-mpp-source");

    function fileInput(fieldname, label, accept, marker) {
      const input = $("<input type='file' class='form-control'>")
        .attr({id: "ms-project-import-" + fieldname, accept, [marker]: ""});
      const wrapper = field(fieldname).addClass("mb-3");
      $("<label class='control-label'>").attr("for", input.attr("id")).text(label).appendTo(wrapper);
      return input.appendTo(wrapper).on("change", () => {
        resources.empty();
        resourceControls.clear();
        dialog.set_value("additional_baselines", 0);
        dialog.set_df_property("additional_baselines", "hidden", 1);
        dialog.set_value("manual_summary_projection", 0);
        dialog.set_df_property("manual_summary_projection", "hidden", 1);
        invalidate();
      });
    }

    function action() {
      const label = pending ? (updateExisting ? __("Apply MPP changes") : __("Create draft from MPP")) : __("Preview import");
      const disabled = busy || !dialog.display;
      dialog.set_primary_action(label, pending ? confirm : preview).prop("disabled", disabled || !profilesReady);
      dialog.get_secondary_btn().prop("disabled", disabled);
    }

    function invalidate() {
      revision++;
      pending = null;
      status.empty();
      reportPanel.empty();
      action();
    }

    function addResourceControls(rows) {
      for (const row of rows.filter(item => item.sourceName)) {
        const uid = row.sourceResourceId;
        if (resourceControls.has(uid)) continue;
        if (!resourceControls.size) $("<h5>").text(__("Resource mapping")).appendTo(resources);
        const item = $("<div class='border rounded p-2 mb-2'>").attr("data-mpp-resource", uid).appendTo(resources);
        $("<p class='mb-1'>").text(__("{0} · UID {1}", [row.sourceName, uid])).appendTo(item);
        const label = $("<label>").appendTo(item);
        const external = $("<input type='checkbox' class='mr-2'>").appendTo(label);
        $("<span>").text(__("External resource")).appendTo(label);
        let worker;
        if (frappe.model.can_read("Worker")) {
          const wrapper = $("<div>").appendTo(item);
          worker = frappe.ui.form.make_control({parent: wrapper, render_input: true,
            df: {fieldtype: "Link", options: "Worker", label: __("Worker"), fieldname: "worker_" + uid,
              only_select: true, change: invalidate}});
          worker.$input.on("input awesomplete-selectcomplete", invalidate);
          worker.$link_clear.on("click", invalidate);
          external.on("change", () => wrapper.toggle(!external.prop("checked")));
        }
        external.on("change", invalidate);
        resourceControls.set(uid, {external, worker});
      }
    }

    async function preview(values) {
      const mpp = source[0].files[0];
      if (!mpp) {
        status.text(__("Choose a file with the .mpp extension."));
        return;
      }
      const version = revision;
      const worker_bindings = {};
      for (const [uid, control] of resourceControls) {
        if (control.external.prop("checked")) worker_bindings[uid] = {kind: "external"};
        else if (control.worker?.get_value()) worker_bindings[uid] = {kind: "worker", workerId: control.worker.get_value()};
      }
      busy = true;
      action();
      status.text(__("Checking the import…"));
      try {
        const source_base64 = await base64(mpp);
        if (revision !== version) return;
        const args = {project_id: projectId, source_name: mpp.name, source_base64, worker_bindings,
          profile_id: multipleProfiles ? values.profile_id : null,
          accept_additional_baseline_loss: Boolean(values.additional_baselines),
          accept_manual_summary_projection: Boolean(values.manual_summary_projection)};
        const report = await callImport("preview", args);
        if (revision !== version) return;
        updateExisting = Boolean(report.updateExisting);
        showReport(reportPanel, report);
        if (!updateExisting) addResourceControls(report.resources || []);
        const baseline = report.issues.some(issue => ["additional_baseline", "additional_baseline_in_source_only"].includes(issue.code));
        dialog.set_df_property("additional_baselines", "hidden", baseline ? 0 : 1);
        const manualSummary = report.issues.some(issue => issue.code === "manual_summary_finish_projected"
          || (issue.code === "task_outside_native_parent_dates" && issue.parentTask?.manual));
        dialog.set_df_property("manual_summary_projection", "hidden", manualSummary ? 0 : 1);
        if (report.canCommit && report.previewToken) {
          pending = {...args, preview_token: report.previewToken, request_id: crypto.randomUUID()};
          status.text(updateExisting ? __("Review the changes and confirm to update the project.")
            : __("Review the result and confirm to create the draft."));
        } else if (updateExisting && !report.issues.some(issue => issue.severity === "block")) {
          status.text(__("The MPP has no changes to apply."));
        } else {
          status.text(updateExisting ? __("Resolve the conflicts before applying the MPP changes.")
            : __("Resolve the blocking issues before creating a draft."));
        }
      } catch (error) {
        if (revision === version) status.text(importError(error));
      } finally {
        busy = false;
        action();
      }
    }

    async function confirm() {
      if (!pending || busy) return;
      const inputs = dialog.$body.find(":input:enabled").prop("disabled", true);
      resources[0].inert = true;
      busy = true;
      action();
      status.text(updateExisting ? __("Applying MPP changes…") : __("Creating the draft…"));
      try {
        const result = await callImport("confirm", pending).catch(error => {
          if (!confirmAgain(error)) throw error;
          status.text(updateExisting ? __("Checking whether the changes were applied…")
            : __("Checking whether the draft was created…"));
          return callImport("confirm", pending);
        });
        if (result.status !== (updateExisting ? "updated" : "draft") || !result.projectId) throw new Error();
        if (dialog.display) {
          dialog.hide();
          frappe.show_alert({message: updateExisting ? __("MPP changes applied.") : __("MPP draft created."),
            indicator: "green"});
          onImported(result.projectId);
        }
      } catch (error) {
        const rejected = error.status >= 400 && error.status < 500 && ![408, 429].includes(error.status);
        if (error.code !== "import_busy" && (error.code || rejected)) {
          invalidate();
        }
        status.text(importError(error));
      } finally {
        busy = false;
        resources[0].inert = false;
        inputs.prop("disabled", false);
        action();
      }
    }

    dialog.$wrapper.one("hidden.bs.modal", () => dialog.$wrapper.remove());
    async function loadProfiles() {
      try {
        const {profiles, defaultProfileId, updateExisting: populated} = await callImport(
          "profiles", {project_id: projectId}, false);
        updateExisting = Boolean(populated);
        multipleProfiles = profiles.length > 1;
        if (multipleProfiles) {
          dialog.set_df_property("profile_id", "hidden", 0);
          dialog.set_df_property("profile_id", "options",
            profiles.map(profile => ({label: frappe.utils.escape_html(profile.label), value: profile.id})));
          await dialog.set_value("profile_id", defaultProfileId);
        }
        profilesReady = true;
      } catch (error) {
        status.text(importError(error));
      } finally {
        action();
      }
    }
    action();
    dialog.show();
    loadProfiles();
  }

  frappe.provide("dinext_msproject");
  dinext_msproject.openImport = openImport;
})();
