(() => {
  const api = "/api/method/dinext_msproject.api.automatic_mpp_export.";
  const oauth = "/api/method/frappe.integrations.oauth2.";
  const formats = {
    "internal-export": {label: __("Internal MPP"), action: __("Export internal MPP")},
    "contractor-export": {label: __("Contractor MPP"), action: __("Export contractor MPP")},
  };
  let access = null;
  let authorization = null;

  async function jsonResult(response) {
    const result = (await response.json().catch(() => null))?.message;
    if (!response.ok || !result || result.code) {
      throw Object.assign(new Error(), {code: result?.code, status: response.status});
    }
    return result;
  }

  function oauthRequired() {
    return Object.assign(new Error(), {code: "mpp_oauth_required"});
  }

  function base64url(bytes) {
    return btoa(String.fromCharCode(...bytes)).replaceAll("+", "-").replaceAll("/", "_").replace(/=+$/, "");
  }

  async function exchangeCode() {
    const config = await jsonResult(await fetch(api + "oauth_config", {cache: "no-store"}));
    const redirect = new URL(config.redirectUri);
    if (redirect.origin !== location.origin) throw oauthRequired();
    const verifier = base64url(crypto.getRandomValues(new Uint8Array(32)));
    const state = crypto.randomUUID();
    const digest = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(verifier));
    const codeRequest = new URLSearchParams({client_id: config.clientId, redirect_uri: redirect.href,
      scope: config.scope, response_type: "code", state, code_challenge: base64url(new Uint8Array(digest)),
      code_challenge_method: "S256"});
    const response = await fetch(oauth + "authorize?" + codeRequest, {cache: "no-store", referrerPolicy: "no-referrer"});
    const returned = new URL(response.url);
    const code = returned.searchParams.get("code");
    if (!response.ok || returned.origin !== redirect.origin || returned.pathname !== redirect.pathname ||
        returned.searchParams.get("state") !== state || !code) throw oauthRequired();
    const tokenResponse = await fetch(oauth + "get_token", {
      method: "POST", credentials: "omit", cache: "no-store", referrerPolicy: "no-referrer",
      body: new URLSearchParams({grant_type: "authorization_code", client_id: config.clientId,
        redirect_uri: redirect.href, code, code_verifier: verifier}),
    });
    const token = await tokenResponse.json();
    if (!tokenResponse.ok || token.token_type?.toLowerCase() !== "bearer" || !token.access_token || !token.expires_in) {
      throw oauthRequired();
    }
    access = {value: token.access_token, expires: Date.now() + Number(token.expires_in) * 1000};
    return access.value;
  }

  function accessToken() {
    if (access?.expires > Date.now() + 5000) return Promise.resolve(access.value);
    authorization ??= exchangeCode().finally(() => { authorization = null; });
    return authorization;
  }

  async function authenticated(method, params, post = false) {
    const url = api + method + (post ? "" : "?" + new URLSearchParams(params));
    const send = async () => {
      const headers = {Authorization: "Bearer " + await accessToken()};
      if (post) headers["Content-Type"] = "application/json";
      return fetch(url, {method: post ? "POST" : "GET", headers, credentials: "omit", cache: "no-store",
        body: post ? JSON.stringify(params) : undefined, signal: AbortSignal.timeout(60_000)});
    };
    const response = await send();
    if (response.status !== 401) return response;
    access = null;
    return send();
  }

  async function request(method, params, post = false) {
    return jsonResult(await authenticated(method, params, post));
  }

  async function saveMpp(response) {
    const url = URL.createObjectURL(await response.blob());
    const filename = response.headers.get("Content-Disposition")?.match(/filename="([a-zA-Z0-9_.-]+)"/)?.[1];
    const link = document.createElement("a");
    link.href = url;
    link.download = filename || "schedule.mpp";
    link.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  }

  async function download(job) {
    const response = await authenticated("download", {export_id: job.exportId, purpose: job.purpose, part: "mpp"});
    if (!response.ok) return jsonResult(response);
    await saveMpp(response);
  }

  function displayFailure({code, status}) {
    const messages = {
      forbidden: __("You do not have permission to export this schedule."),
      stale_revision: __("The project changed. Refresh the available revision."),
      schedule_projection_changed: __("The project changed. Refresh the available revision."),
      schedule_revision_not_found: __("The project changed. Refresh the available revision."),
      profile_not_available: __("Select a published export profile for this project."),
      export_profile_changed: __("The export profile changed. Request a new MPP."),
      export_scope_incomplete: __("You do not have permission to export this schedule."),
      schedule_scope_incomplete: __("You do not have permission to export this schedule."),
      schedule_source_forbidden: __("You do not have access to the source schedule."),
      schedule_worker_forbidden: __("You do not have access to the source schedule."),
      assignment_not_accessible: __("You do not have access to the source schedule."),
      export_verifier_unconfigured: __("Project verification is unavailable for this export."),
      export_verification_failed: __("Project could not verify this MPP. Request it again."),
      mpp_oauth_unconfigured: __("OAuth access for MPP export is unavailable."),
      mpp_oauth_required: __("Sign in to Dinext to export MPP."),
      export_busy: __("The export is still being prepared. Try again."),
    };
    if (Object.hasOwn(messages, code)) return messages[code];
    if (code || (status >= 400 && status < 500)) return __("MPP export failed ({0}).", [code || status]);
    return __("The server response was lost. Try again.");
  }

  function renderRequests(panel, jobs, showFailure, retry) {
    if (!jobs.length) return;
    $("<h6>").text(__("Recent MPP requests")).appendTo(panel);
    const list = $("<ul class='list-group'>").appendTo(panel);
    for (const job of jobs) {
      const format = formats[job.purpose];
      const row = $("<li class='list-group-item bg-transparent'>").attr("data-export-id", job.exportId).appendTo(list);
      const states = {ready: __("Ready"), pending: __("Awaiting Project verification"), unavailable: __("Unavailable"),
        waiting_project: __("Waiting for Project 2019 to become available")};
      const state = states[job.state];
      $("<div>").text([format.label, frappe.datetime.str_to_user(job.createdAt), state].join(" · ")).appendTo(row);
      if (job.state === "ready") {
        $("<button type='button' class='btn btn-default btn-xs mt-2'>").text(__("Download MPP"))
          .on("click", () => download(job).catch(showFailure)).appendTo(row);
      } else if (job.state === "unavailable" || job.state === "waiting_project") {
        if (job.code) $("<div>").text(displayFailure(job)).appendTo(row);
        if (job.code === "export_verification_failed" || job.state === "waiting_project") {
          $("<button type='button' class='btn btn-default btn-xs mt-2'>").text(__("Retry verification"))
            .on("click", () => retry(job)).appendTo(row);
        }
      }
    }
  }

  function openExport(projectId, issueCurrent) {
    let current = null;
    let savedRevisionId = "";
    let pendingStart = null;
    let busy = false;
    let closed = false;
    const dialog = new frappe.ui.Dialog({
      title: __("Export MPP"),
      fields: [
        {fieldtype: "HTML", fieldname: "revision"},
        {fieldtype: "Data", fieldname: "profile_id", label: __("Profile ID"), hidden: 1,
          description: __("Leave blank to use the default export profile.")},
        {fieldtype: "HTML", fieldname: "status"},
        {fieldtype: "HTML", fieldname: "requests"},
      ],
      secondary_action_label: __("Refresh"),
      secondary_action: () => run(load),
    });
    dialog.$wrapper.one("hide.bs.modal", () => { closed = true; });
    const field = name => dialog.fields_dict[name].$wrapper;
    const status = $("<p role='status' aria-live='polite'>").appendTo(field("status"));

    function selectedSavedRevision() {
      return current?.savedRevisions?.find(revision => revision.id === savedRevisionId);
    }

    function issue(purpose) {
      const startExport = () => run(() => start(purpose));
      if (purpose !== "contractor-export") return startExport();

      const confirmation = frappe.confirm(__("Request an MPP for the contractor?"), startExport);
      // Bootstrap ignores dismissal while the modal is still opening.
      if (!confirmation.display) {
        const buttons = confirmation.get_primary_btn().add(confirmation.get_secondary_btn())
          .add(confirmation.get_close_btn());
        buttons.prop("disabled", true);
        confirmation.$wrapper.one("shown.bs.modal", () => buttons.prop("disabled", false));
      }
    }

    function renderActions() {
      const saved = selectedSavedRevision();
      const revision = saved || current?.revision;
      dialog.set_df_property("profile_id", "hidden", !issueCurrent && revision ? 0 : 1);
      const [primary, ...others] = revision ? (saved?.purposes || current.purposes) : [];
      dialog.custom_actions.empty();
      dialog.get_primary_btn().toggleClass("hide", !primary);
      if (primary) {
        dialog.set_primary_action(formats[primary].action, () => issue(primary)).prop("disabled", busy);
      }
      for (const purpose of others) {
        dialog.add_custom_action(formats[purpose].action, () => issue(purpose));
      }
      dialog.custom_actions.find("button").prop("disabled", busy);
    }

    function render() {
      field("revision").empty();
      field("requests").empty();
      const revision = current?.revision;
      const saved = current?.savedRevisions || [];
      if (!selectedSavedRevision()) savedRevisionId = "";
      if (saved.length) {
        const label = $("<label class='w-100'>").text(__("Schedule revision")).appendTo(field("revision"));
        const select = $("<select class='form-control'>").prop("disabled", busy).appendTo(label);
        const defaultLabel = revision
          ? __("Current saved schedule from {0}", [frappe.datetime.str_to_user(revision.createdAt)])
          : __("Select a saved schedule");
        $("<option>").val("").text(defaultLabel).prop("disabled", !revision).appendTo(select);
        for (const item of saved) {
          const date = frappe.datetime.str_to_user(item.createdAt);
          $("<option>").val(item.id).text([__("Saved schedule from {0}", [date]), item.id.slice(0, 8)].join(" · "))
            .appendTo(select);
        }
        select.val(savedRevisionId).on("change", () => {
          savedRevisionId = select.val() || "";
          renderActions();
        });
      } else if (revision) {
        $("<p>").text(__("Saved schedule from {0}", [frappe.datetime.str_to_user(revision.createdAt)]))
          .appendTo(field("revision"));
      } else if (current) {
        $("<p>").text(__("There is no saved schedule available for export with your permissions."))
          .appendTo(field("revision"));
      }
      renderActions();
      renderRequests(field("requests"), current?.recentJobs || [], error => status.text(displayFailure(error)),
        job => run(async () => {
          await request("retry", {export_id: job.exportId, purpose: job.purpose}, true);
          await follow(job.exportId, job.purpose);
        }));
    }

    async function load() {
      current = await request("choices", {project_id: projectId});
    }

    async function start(purpose, useCurrent = false) {
      const args = {project_id: projectId, purpose, download_if_ready: true};
      if (!useCurrent) {
        const saved = selectedSavedRevision();
        const revision = saved || current.revision;
        args.schedule_revision_id = revision.id;
        args.source_revision = revision.sourceRevision;
        args.profile_id = dialog.get_value("profile_id")?.trim() || null;
        if (saved) args.use_saved_revision = true;
      }
      if (purpose === "contractor-export") {
        args.confirmed_draft = true;
      }
      const intent = JSON.stringify(args);
      if (pendingStart?.intent !== intent) pendingStart = {intent, id: crypto.randomUUID()};
      const response = await authenticated("start", {...args, request_id: pendingStart.id}, true);
      if (response.ok && response.headers.get("Content-Disposition")?.startsWith("attachment;")) {
        pendingStart = null;
        await saveMpp(response);
        await afterDownload();
        return;
      }
      const job = await jsonResult(response);
      if (!job.exportId || job.manifest) throw new Error();
      pendingStart = null;
      await follow(job.exportId, purpose, true);
    }

    async function afterDownload() {
      status.empty();
      if (!issueCurrent) await load();
      else if (dialog.display) dialog.hide();
      else if (!closed) dialog.$wrapper.one("shown.bs.modal", () => dialog.hide());
    }

    async function follow(exportId, purpose, downloadWhenReady = false) {
      const expires = Date.now() + 150_000;
      let retryAfter = 0;
      let retriedFailure = false;
      while (Date.now() < expires && !closed) {
        const result = await request("status", {export_id: exportId, purpose});
        if (closed) return;
        if (result.state === "pending") {
          status.text(__("Awaiting Project verification"));
        } else if (result.state === "waiting_project") {
          status.text(__("Waiting for Project 2019 to become available"));
          if (Date.now() >= retryAfter) {
            await request("retry", {export_id: exportId, purpose}, true);
            retryAfter = Date.now() + 8000;
          }
        } else if (result.state === "unavailable" && !retriedFailure) {
          retriedFailure = true;
          await request("retry", {export_id: exportId, purpose}, true);
        } else {
          if (result.state === "ready" && downloadWhenReady) {
            await download({exportId, purpose});
            await afterDownload();
            return;
          }
          await load();
          if (result.state === "ready") status.empty();
          else status.text(displayFailure({code: "export_verification_failed"}));
          return;
        }
        await new Promise(resolve => setTimeout(resolve, 1200));
      }
      if (!closed) await load();
    }

    async function open() {
      if (issueCurrent) {
        try {
          await start("internal-export", true);
          return;
        } catch (error) {
          if (!["no_current_schedule", "stale_revision", "schedule_projection_changed", "schedule_revision_not_found",
            "forbidden"].includes(error.code)) throw error;
        }
      }
      await load();
      const pending = current.recentJobs.find(job => ["pending", "waiting_project"].includes(job.state));
      if (pending) {
        render();
        await follow(pending.exportId, pending.purpose);
      } else {
        status.empty();
      }
    }

    async function run(action) {
      if (busy) return;
      busy = true;
      dialog.get_primary_btn().prop("disabled", true);
      dialog.get_secondary_btn().prop("disabled", true);
      dialog.custom_actions.find("button").prop("disabled", true);
      field("revision").find("select").prop("disabled", true);
      status.text(__("Loading…"));
      try {
        await action();
        if (action === load) status.empty();
      } catch (error) {
        status.text(displayFailure(error));
      } finally {
        busy = false;
        dialog.get_secondary_btn().prop("disabled", false);
        render();
      }
    }

    dialog.show();
    run(open);
  }

  frappe.provide("dinext_msproject");
  dinext_msproject.openExport = openExport;
})();
