(() => {
  const api = "/api/method/dinext_msproject.api.automatic_mpp_export.";
  const oauth = "/api/method/frappe.integrations.oauth2.";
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

  async function mppFetch(method, params, post = true) {
    const url = "/api/method/" + method + (post ? "" : "?" + new URLSearchParams(params));
    const send = async () => {
      const headers = {Authorization: "Bearer " + await dinext_msproject.mppAccessToken()};
      if (post) headers["Content-Type"] = "application/json";
      return fetch(url, {method: post ? "POST" : "GET", headers, credentials: "omit", cache: "no-store",
        body: post ? JSON.stringify(params) : undefined, signal: AbortSignal.timeout(180_000)});
    };
    const response = await send();
    if (response.status !== 401) return response;
    access = null;
    return send();
  }

  async function saveMpp(response) {
    const url = URL.createObjectURL(await response.blob());
    const filename = response.headers.get("Content-Disposition")?.match(/filename="([a-zA-Z0-9_.-]+)"/)?.[1];
    const link = document.createElement("a");
    link.href = url;
    link.download = filename || "schedule.mpp";
    document.body.append(link);
    link.click();
    link.remove();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  }

  function displayFailure({code, status}) {
    const messages = {
      no_current_schedule: __("The selected project has no current schedule available for MPP export."),
      restricted_schedule_dependency: __("A task outside your access scope affects this schedule."),
      export_project_busy: __("Finish the current action in Microsoft Project and try again."),
      project_verification_timeout: __("Microsoft Project took too long to check the MPP. Try again."),
      project_interop_disconnected: __("The connection to Microsoft Project was interrupted. Try again."),
      forbidden: __("You do not have permission to export this schedule."),
      stale_revision: __("The project changed. Download the current MPP again."),
      export_source_changed: __("The project changed. Download the current MPP again."),
      schedule_projection_changed: __("The project changed. Download the current MPP again."),
      schedule_revision_not_found: __("The project changed. Download the current MPP again."),
      profile_not_available: __("A default export profile is unavailable for this project."),
      export_profile_changed: __("The export profile changed. Request a new MPP."),
      export_scope_incomplete: __("You do not have permission to export this schedule."),
      schedule_scope_incomplete: __("You do not have permission to export this schedule."),
      schedule_source_forbidden: __("You do not have access to the source schedule."),
      native_schedule_calendar_forbidden: __("You do not have access to the project calendar."),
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

  async function downloadMpp(projectId) {
    try {
      const response = await mppFetch("dinext_msproject.api.automatic_mpp_export.download_current", {project_id: projectId});
      if (!response.ok || !response.headers.get("Content-Disposition")?.startsWith("attachment;")) {
        await jsonResult(response);
        throw new Error();
      }
      await saveMpp(response);
    } catch (error) {
      frappe.msgprint(displayFailure(error));
    }
  }

  frappe.provide("dinext_msproject");
  dinext_msproject.mppAccessToken = accessToken;
  dinext_msproject.mppFetch = mppFetch;
  dinext_msproject.mppJsonResult = jsonResult;
  dinext_msproject.downloadMpp = downloadMpp;
})();
