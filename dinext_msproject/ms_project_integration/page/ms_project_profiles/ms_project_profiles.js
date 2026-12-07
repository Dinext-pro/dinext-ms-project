frappe.pages['ms-project-profiles'].on_page_load = async function (wrapper) {
  const page = frappe.ui.make_app_page({parent: wrapper, title: __('MS Project Profiles'), single_column: true});
  const detail = $('<div class="mt-4">').appendTo(page.main);
  const diagnostics = {
    active_profile_changed: __('The active profile changed. Preview again.'),
    catalog_ambiguous: __('Catalog codes must identify a single record.'),
    catalog_binding_unavailable: __('Select a readable catalog and a unique code field.'),
    catalog_source_mismatch: __('Select the DocType linked by the Dinext field.'),
    catalog_too_large: __('The catalog exceeds the supported snapshot size.'),
    default_exists: __('This scope already has a default profile.'),
    draft_changed: __('The draft changed. Reopen it to see the current values.'),
    field_type_mismatch: __('The Dinext field and Project column have different types.'),
    invalid_direction: __('This direction is unavailable for the selected template.'),
    invalid_catalog_bindings: __('Enter unique catalog aliases in the form catalog.name.'),
    invalid_catalog_value: __('The catalog has an invalid identifier or code.'),
    invalid_mapping: __('Enter a logical key in the form task.fieldName and select the mapping direction.'),
    invalid_profile_id: __('Use up to 64 lowercase letters, digits, hyphens, or underscores for the profile ID.'),
    invalid_rule: __('Enter a rule ID, logical field, operator, and severity.'),
    invalid_rule_parameters: __('Enter the supported parameters for this rule.'),
    invalid_rule_value: __('The rule parameter and its mapped field must have matching types.'),
    invalid_step: __('Value does not match the configured step.'),
    invalid_rules: __('The profile has too many rules.'),
    duplicate_rule: __('Each rule ID must be unique.'),
    invalid_source: __('Select a Dinext field.'),
    invalid_target: __('Select a Project column.'),
    invalid_task_deletion_policy: __('The managed plan template requires a true or false deletion setting.'),
    invalid_task_creation_policy: __('The managed plan template requires a true or false creation setting.'),
    task_creation_requires_title: __('Task creation requires an editable task name mapping.'),
    preview_changed: __('The draft or sample changed. Preview again.'),
    private_source: __('This field cannot be included in a contractor profile.'),
    outside_range: __('Value is outside the configured range.'),
    profile_busy: __('Another request is updating profiles. Retry this action.'),
    read_only_source: __('This Dinext field is read only.'),
    required: __('The rule requires a value.'),
    rule_context_missing: __('Values needed to evaluate the rule are unavailable.'),
    sample_fields_unavailable: __('The sample project fields are unavailable.'),
    target_conflict: __('A logical key or mapping destination occurs more than once.'),
    unbound_catalog: __('The catalog alias has no available binding.'),
    unknown_catalog_value: __('The catalog has no matching code.'),
    unknown_source: __('Select a readable field on this site.'),
    unknown_rule_field: __('Select a logical key from the field mappings.'),
    unsupported_rule: __('The rule operator or version is unsupported.'),
    unsupported_transform: __('The selected transform is unsupported.'),
    unverified_external_transform: __('This lookup is unavailable for contractor profiles.'),
    value_not_allowed: __('Value is outside the allowed list.'),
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
  const operatorLabels = {
    requiredWhen: __('Required when'),
    range: __('Numeric range'),
    step: __('Numeric step'),
    oneOf: __('Allowed values'),
    requiresOnline: __('Requires an online check'),
  };
  const bindingValue = (doctype, codeField) => encodeURIComponent(JSON.stringify([doctype, codeField]));
  const bindingSources = new Map();
  for (const source of catalog.catalogSources || []) {
    for (const codeField of source.codeFields) {
      bindingSources.set(bindingValue(source.doctype, codeField), {doctype: source.doctype, codeField});
    }
  }
  const sourcesAsOptions = bindings => ['', ...Array.from(bindings, ([value, {doctype, codeField}]) => ({
    value, label: frappe.utils.escape_html(`${__(doctype)} · ${codeField}`),
  }))];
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
    const localSources = new Map(bindingSources);
    const localBindings = Object.entries(state?.catalogBindings || {}).map(([alias, binding]) => {
      const source = bindingValue(binding.doctype, binding.codeField);
      localSources.set(source, binding);
      return {alias, source};
    });
    const ruleRows = (config?.rules || []).map(rule => ({...rule, parameters: JSON.stringify(rule.parameters)}));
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
        {fieldname: 'allow_task_deletion', fieldtype: 'Check', label: __('Allow deletion of unstarted standalone tasks'),
          default: config?.allowTaskDeletion ? 1 : 0, depends_on: 'eval:doc.purpose === "managed-plan"'},
        {fieldname: 'allow_task_creation', fieldtype: 'Check', label: __('Allow creation of standalone tasks'),
          default: config?.allowTaskCreation ? 1 : 0, depends_on: 'eval:doc.purpose === "managed-plan"'},
        {fieldname: 'allow_task_move', fieldtype: 'Check', label: __('Allow task moves in Project'),
          default: config?.allowTaskMove ? 1 : 0, depends_on: 'eval:doc.purpose === "managed-plan"'},
        {fieldname: 'allow_assignments', fieldtype: 'Check', label: __('Allow assignments in Project'),
          default: config?.allowAssignments ? 1 : 0, depends_on: 'eval:doc.purpose === "managed-plan"'},
        {fieldname: 'allow_duration_changes', fieldtype: 'Check', label: __('Allow duration changes in Project'),
          default: config?.allowDurationChanges ? 1 : 0, depends_on: 'eval:doc.purpose === "managed-plan"'},
        {fieldname: 'mappings', fieldtype: 'Table', label: __('Task field mappings'), in_place_edit: true,
          data, fields: [
            {fieldname: 'key', fieldtype: 'Data', label: __('Logical key'), in_list_view: 1, columns: 2},
            {fieldname: 'source', fieldtype: 'Select', label: __('Dinext field'), options: ['', ...sources], in_list_view: 1, columns: 2},
            {fieldname: 'target', fieldtype: 'Select', label: __('Project column'), options: ['', ...catalog.columns], in_list_view: 1, columns: 2},
            {fieldname: 'direction', fieldtype: 'Select', label: __('Direction'), options: directions, default: 'both', in_list_view: 1, columns: 2},
            {fieldname: 'catalog', fieldtype: 'Data', label: __('Catalog alias'), in_list_view: 1, columns: 2},
          ]},
        {fieldname: 'catalog_settings', fieldtype: 'Section Break', label: __('Catalog bindings and rules'), collapsible: 1},
        {fieldname: 'catalog_bindings', fieldtype: 'Table', label: __('Catalog bindings'), in_place_edit: true,
          data: localBindings, fields: [
            {fieldname: 'alias', fieldtype: 'Data', label: __('Catalog alias'), in_list_view: 1, columns: 4},
            {fieldname: 'source', fieldtype: 'Select', label: __('DocType and code field'),
              options: sourcesAsOptions(localSources), in_list_view: 1, columns: 6},
          ]},
        {fieldname: 'rules', fieldtype: 'Table', label: __('Profile rules'), in_place_edit: true,
          data: ruleRows, fields: [
            {fieldname: 'id', fieldtype: 'Data', label: __('Rule ID'), in_list_view: 1, columns: 2},
            {fieldname: 'field', fieldtype: 'Data', label: __('Logical key'), in_list_view: 1, columns: 2},
            {fieldname: 'operator', fieldtype: 'Select', label: __('Operator'), in_list_view: 1, columns: 2,
              options: ['', ...(catalog.ruleOperators || []).map(operator => ({
                value: operator.id, label: operatorLabels[operator.id] || operator.id,
              }))]},
            {fieldname: 'severity', fieldtype: 'Select', label: __('Severity'), in_list_view: 1, columns: 2,
              options: [{value: 'block', label: __('Block')}, {value: 'warning', label: __('Warning')}], default: 'block'},
            {fieldname: 'parameters', fieldtype: 'Small Text', label: __('Parameters JSON'),
              in_list_view: 1, columns: 2, default: '{}'},
          ]},
      ],
      primary_action_label: __('Save draft'),
      async primary_action(values) {
        const template = config?.template || catalog.templates.find(item => item.id === values.purpose);
        if (!template) return;
        const mappings = (values.mappings || []).map(row => {
          const mapping = {key: row.key, source: {doctype: 'Task', field: row.source},
            target: {entity: 'Task', field: row.target}, direction: row.direction};
          if (row.catalog) mapping.transform = {id: 'lookupByCode', version: 1, catalog: row.catalog};
          return mapping;
        });
        const bindings = new Map();
        for (const {alias, source} of values.catalog_bindings || []) {
          if (bindings.has(alias) || !localSources.has(source)) {
            frappe.msgprint(diagnostics.invalid_catalog_bindings);
            return;
          }
          bindings.set(alias, localSources.get(source));
        }
        let rules;
        try {
          rules = (values.rules || []).map(row => ({
            id: row.id, field: row.field, operator: row.operator, version: 1,
            severity: row.severity, parameters: JSON.parse(row.parameters || '{}'),
          }));
        } catch {
          frappe.msgprint(diagnostics.invalid_rule_parameters);
          return;
        }
        const profile = {schemaVersion: 1, template, mappings};
        if (rules.length) profile.rules = rules;
        if (template.id === 'managed-plan' && values.allow_task_deletion) profile.allowTaskDeletion = true;
        if (template.id === 'managed-plan' && values.allow_task_creation) profile.allowTaskCreation = true;
        if (template.id === 'managed-plan' && values.allow_task_move) profile.allowTaskMove = true;
        if (template.id === 'managed-plan' && values.allow_assignments) profile.allowAssignments = true;
        if (template.id === 'managed-plan' && values.allow_duration_changes) profile.allowDurationChanges = true;
        const payload = {
          label: values.profile_label, projectType: values.project_type || null, isDefault: Boolean(values.is_default), profile,
        };
        if (bindings.size) payload.catalogBindings = Object.fromEntries(bindings);
        await save(dialog, state?.profileId || values.profile_id, state?.draftRevision, payload);
      },
    });
    // Keep inline textarea edits available when the dialog reads the table on save.
    dialog.$wrapper.on('input', '[data-fieldname="rules"] textarea[data-fieldname="parameters"]', function () {
      const row = $(this).closest('.grid-row').data('grid_row');
      if (row?.doc) row.doc.parameters = this.value;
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
    if (report.sample?.catalogAndRuleChecks?.length) {
      const checks = $('<ul data-profile-sample-checks>').appendTo(body);
      for (const check of report.sample.catalogAndRuleChecks) {
        $('<li>').text([
          check.key, check.ruleId, check.severity === 'block' ? __('Block') : __('Warning'),
          diagnostics[check.code] || check.code, __('Tasks {0}', [check.taskCount]),
        ].filter(Boolean).join(' · ')).appendTo(checks);
      }
    }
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
    if (report.taskDeletionChange) {
      const describeDeletion = allowed => allowed ? __('Deletion allowed') : __('Deletion blocked');
      const {before, after} = report.taskDeletionChange;
      $('<p data-profile-deletion>').text(`${describeDeletion(before)} → ${describeDeletion(after)}`).appendTo(body);
    }
    if (report.taskCreationChange) {
      const describeCreation = allowed => allowed ? __('Creation allowed') : __('Creation blocked');
      const {before, after} = report.taskCreationChange;
      $('<p data-profile-creation>').text(`${describeCreation(before)} → ${describeCreation(after)}`).appendTo(body);
    }
    if (report.taskMoveChange) {
      const describeMove = allowed => allowed ? __('Task moves allowed') : __('Task moves blocked');
      const {before, after} = report.taskMoveChange;
      $('<p data-profile-task-move>').text(`${describeMove(before)} → ${describeMove(after)}`).appendTo(body);
    }
    if (report.assignmentChange) {
      const describeAssignments = allowed => allowed ? __('Assignments allowed') : __('Assignments blocked');
      const {before, after} = report.assignmentChange;
      $('<p data-profile-assignments>').text(`${describeAssignments(before)} → ${describeAssignments(after)}`).appendTo(body);
    }
    if (report.durationChange) {
      const describe = allowed => allowed ? __('Duration changes allowed') : __('Duration changes blocked');
      const {before, after} = report.durationChange;
      $('<p data-profile-duration>').text(`${describe(before)} → ${describe(after)}`).appendTo(body);
    }
    for (const [label, items, describe] of [
      [__('Catalog bindings'), report.catalogChanges, binding => binding ? `${__(binding.doctype)} · ${binding.codeField}` : '—'],
      [__('Profile rules'), report.ruleChanges,
        rule => rule ? `${rule.field} · ${operatorLabels[rule.operator]} · ${rule.severity === 'block' ? __('Block') : __('Warning')} · ${JSON.stringify(rule.parameters)}` : '—'],
    ]) {
      if (!items?.length) continue;
      $('<h6>').text(label).appendTo(body);
      const list = $('<ul>').appendTo(body);
      for (const change of items) {
        $('<li>').text(`${change.key} · ${describe(change.before)} → ${describe(change.after)}`).appendTo(list);
      }
    }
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
