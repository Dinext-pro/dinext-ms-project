frappe.pages['ms-project-profiles'].on_page_load = async function (wrapper) {
  const page = frappe.ui.make_app_page({parent: wrapper, title: __('MS Project Profiles'), single_column: true});
  const detail = $('<div class="mt-4">').appendTo(page.main);
  const diagnostics = {
    active_profile_changed: __('The active profile changed. Preview again.'),
    default_exists: __('This scope already has a default profile.'),
    draft_changed: __('The draft changed. Reopen it to see the current values.'),
    field_type_mismatch: __('The Dinext field and Project column have different types.'),
    invalid_direction: __('This direction is unavailable for the selected template.'),
    invalid_mapping: __('Enter a logical key in the form task.fieldName and select the mapping direction.'),
    invalid_profile_id: __('Use up to 64 lowercase letters, digits, hyphens, or underscores for the profile ID.'),
    invalid_source: __('Select a Dinext field.'),
    invalid_target: __('Select a Project column.'),
    preview_changed: __('The draft or sample changed. Preview again.'),
    private_source: __('This field cannot be included in a contractor profile.'),
    profile_busy: __('Another request is updating profiles. Retry this action.'),
    read_only_source: __('This Dinext field is read only.'),
    target_conflict: __('A logical key or mapping destination occurs more than once.'),
    unbound_catalog: __('The catalog alias has no available binding.'),
    unknown_source: __('Select a readable field on this site.'),
    unsupported_transform: __('The selected transform is unsupported.'),
    unverified_external_transform: __('This lookup is unavailable for contractor profiles.'),
  };
  const purposeLabels = {
    'managed-plan': __('Managed plan'),
    'initial-import': __('Initial import'),
    'internal-export': __('Internal export'),
    'contractor-export': __('Contractor export'),
  };
  const directions = [
    {value: 'both', label: __('Both directions')},
    {value: 'import', label: __('To Dinext')},
    {value: 'export', label: __('To Project')},
  ];

  async function call(method, args = {}, type = 'GET') {
    try {
      const response = await frappe.call({
        method: 'dinext_msproject.api.profiles.' + method,
        args: Object.fromEntries(Object.entries(args).filter(([, value]) => value != null)),
        type,
        freeze: type === 'POST',
      });
      return response.message;
    } catch (error) {
      const code = error.responseJSON?.message?.code;
      frappe.msgprint(diagnostics[code] || __('The profile operation could not be completed.'));
      return null;
    }
  }

  const catalog = await call('catalog');
  if (!catalog) return;
  const selection = page.add_field({fieldtype: 'Select', fieldname: 'profile', label: __('Profile')});
  const sample = page.add_field({fieldtype: 'Link', fieldname: 'sample_project', label: __('Sample project'), options: 'Project'});
  selection.$input.on('change', () => show(selection.get_value()));
  if (catalog.canEdit) {
    page.set_primary_action(__('New profile'), () => edit());
    page.add_menu_item(__('Import draft JSON'), importDraft);
  }

  async function list(selected) {
    const rows = await call('list_profiles');
    if (!rows) return;
    selection.df.options = ['', ...rows.map(row => ({value: row.profileId, label: frappe.utils.escape_html(row.label)}))];
    selection.set_options();
    await selection.set_value(selected || '');
    await show(selected);
  }

  function button(parent, label, action, primary = false) {
    return $('<button type="button" class="btn btn-sm mr-2 mb-2">')
      .addClass(primary ? 'btn-primary' : 'btn-default').text(label).on('click', action).appendTo(parent);
  }

  async function show(profileId) {
    if (!profileId) {
      detail.empty().append($('<p class="text-muted">').text(__('Select an MS Project profile.')));
      return;
    }
    const state = await call('get_profile', {profile_id: profileId});
    if (!state || selection.get_value() !== profileId) return;
    detail.empty();
    $('<h4>').text(state.label).appendTo(detail);
    $('<p data-active-version>').text(state.activeVersion ? __('Active version {0}', [state.activeVersion])
      : __('Unpublished draft')).appendTo(detail);
    const toolbar = $('<div>').appendTo(detail);
    if (catalog.canEdit) button(toolbar, __('Edit draft'), () => edit(state));
    button(toolbar, __('Preview draft'), () => preview(state.profileId));
    button(toolbar, __('Download draft JSON'), () => download(state.profileId));
    if (state.history.length) {
      $('<h5 class="mt-3">').text(__('Publication history')).appendTo(detail);
      const history = $('<ul class="list-unstyled" data-publication-history>').appendTo(detail);
      for (const event of state.history) {
        const item = $('<li>').appendTo(history);
        const action = event.action === 'rollback' ? __('Rollback') : __('Publication');
        $('<span class="mr-3">').text(`${action} · v${event.profileVersion} · ${event.actor} · ${event.at}`).appendTo(item);
        if (catalog.canPublish && event.profileVersion !== state.activeVersion) {
          button(item, __('Preview version {0}', [event.profileVersion]), () => preview(state.profileId, event.profileVersion));
        }
      }
    }
  }

  function edit(state) {
    const config = state?.profile;
    const data = (config?.mappings || []).map(item => ({
      key: item.key, source: item.source.field, target: item.target.field, direction: item.direction,
      catalog: item.transform?.catalog,
    }));
    const sources = catalog.fields.map(field => ({
      value: field.name,
      label: frappe.utils.escape_html(`${__(field.label)} (${field.name})`),
    }));
    for (const row of data) {
      if (!sources.some(field => field.value === row.source)) sources.push({value: row.source, label: row.source});
    }
    const dialog = new frappe.ui.Dialog({
      title: state ? __('Edit draft') : __('New profile'),
      size: 'extra-large',
      animate: false,
      fields: [
        {fieldname: 'profile_id', fieldtype: 'Data', label: __('Profile ID'), reqd: 1,
          default: state?.profileId, read_only: Boolean(state)},
        {fieldname: 'profile_label', fieldtype: 'Data', label: __('Profile name'), reqd: 1, default: state?.label},
        {fieldname: 'purpose', fieldtype: 'Select', label: __('Template'), reqd: 1, read_only: Boolean(state),
          options: catalog.templates.map(template => ({value: template.id, label: purposeLabels[template.id]})),
          default: config?.template.id || 'managed-plan'},
        {fieldname: 'project_type', fieldtype: 'Link', label: __('Project type'), options: 'Project Type', default: state?.projectType},
        {fieldname: 'is_default', fieldtype: 'Check', label: __('Default for this scope'), default: state?.isDefault ? 1 : 0},
        {fieldname: 'mappings', fieldtype: 'Table', label: __('Task field mappings'), in_place_edit: true,
          data, fields: [
            {fieldname: 'key', fieldtype: 'Data', label: __('Logical key'), in_list_view: 1, columns: 2},
            {fieldname: 'source', fieldtype: 'Select', label: __('Dinext field'), options: ['', ...sources], in_list_view: 1, columns: 2},
            {fieldname: 'target', fieldtype: 'Select', label: __('Project column'), options: ['', ...catalog.columns], in_list_view: 1, columns: 2},
            {fieldname: 'direction', fieldtype: 'Select', label: __('Direction'), options: directions, default: 'both', in_list_view: 1, columns: 2},
            {fieldname: 'catalog', fieldtype: 'Data', label: __('Catalog alias'), in_list_view: 1, columns: 2},
          ]},
      ],
      primary_action_label: __('Save draft'),
      async primary_action(values) {
        const template = config?.template || catalog.templates.find(item => item.id === values.purpose);
        if (!template) return;
        const mappings = values.mappings.map(row => {
          const mapping = {key: row.key, source: {doctype: 'Task', field: row.source},
            target: {entity: 'Task', field: row.target}, direction: row.direction};
          if (row.catalog) mapping.transform = {id: 'lookupByCode', version: 1, catalog: row.catalog};
          return mapping;
        });
        await save(dialog, state?.profileId || values.profile_id, state?.draftRevision, {
          label: values.profile_label, projectType: values.project_type || null, isDefault: Boolean(values.is_default),
          profile: {schemaVersion: 1, template, mappings},
        });
      },
    });
    dialog.show();
  }

  async function save(dialog, profileId, revision, draft) {
    const result = await call('save_draft', {profile_id: profileId, draft, expected_draft_revision: revision}, 'POST');
    if (!result) return;
    dialog.hide();
    await list(result.profileId);
  }

  async function preview(profileId, rollbackVersion) {
    const args = {profile_id: profileId, rollback_version: rollbackVersion, sample_project_id: sample.get_value() || null};
    const report = await call('preview', args, 'POST');
    if (!report) return;
    const dialog = new frappe.ui.Dialog({title: __('Profile preview'), size: 'large', animate: false});
    const body = dialog.$body;
    function describeScope(scope) {
      if (!scope) return __('Unpublished draft');
      const name = scope.projectType || __('Entire site');
      return scope.isDefault ? __('Default profile for {0}', [name]) : name;
    }
    $('<p>').text(`${describeScope(report.previousScope)} → ${describeScope(report.scope)}`).appendTo(body);
    if (report.sample) $('<p>').text(__('Visible tasks in sample {0}', [report.sample.taskCount])).appendTo(body);
    const issues = $('<ul data-profile-issues>').appendTo(body);
    for (const issue of report.issues) {
      $('<li>').text([issue.key, diagnostics[issue.code] || issue.code].filter(Boolean).join(' · ')).appendTo(issues);
    }
    const changes = $('<ul data-profile-changes>').appendTo(body);
    const describe = mapping => mapping ? [mapping.source.field, mapping.target.field,
      directions.find(direction => direction.value === mapping.direction)?.label, mapping.transform?.catalog]
      .filter(Boolean).join(' · ') : '—';
    for (const change of report.changes) {
      $('<li>').text(`${change.key} · ${describe(change.before)} → ${describe(change.after)}`).appendTo(changes);
    }
    if (!report.changes.length) $('<p>').text(__('Field mappings are unchanged.')).appendTo(body);
    if (report.previewToken && catalog.canPublish) {
      const requestId = crypto.randomUUID();
      const label = rollbackVersion ? __('Restore version {0}', [rollbackVersion]) : __('Publish');
      dialog.set_primary_action(label, async () => {
        const result = await call(rollbackVersion ? 'rollback' : 'publish', {
          ...args, request_id: requestId, preview_token: report.previewToken, expected_active_revision: report.activeRevision,
        }, 'POST');
        if (result) {
          dialog.hide();
          await show(profileId);
        }
      });
    }
    dialog.show();
  }

  function importDraft() {
    const dialog = new frappe.ui.Dialog({
      title: __('Import draft JSON'),
      animate: false,
      fields: [
        {fieldname: 'profile_id', fieldtype: 'Data', label: __('Profile ID'), reqd: 1},
        {fieldname: 'profile_label', fieldtype: 'Data', label: __('Profile name'), reqd: 1},
        {fieldname: 'config', fieldtype: 'Small Text', label: __('Profile JSON'), reqd: 1},
      ],
      primary_action_label: __('Save draft'),
      async primary_action(values) {
        let config;
        try {
          config = JSON.parse(values.config);
        } catch {
          frappe.msgprint(__('Enter valid profile JSON.'));
          return;
        }
        await save(dialog, values.profile_id, null, {label: values.profile_label, projectType: null, isDefault: false, profile: config});
      },
    });
    dialog.show();
  }

  async function download(profileId) {
    const profile = await call('export_draft', {profile_id: profileId});
    if (!profile) return;
    const link = document.createElement('a');
    const url = URL.createObjectURL(new Blob([JSON.stringify(profile, null, 2)], {type: 'application/json'}));
    link.href = url;
    link.download = `${profileId}.json`;
    link.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  }

  await list();
};
