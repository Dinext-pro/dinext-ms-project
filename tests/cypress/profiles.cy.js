describe('MS Project profiles in Desk', () => {
  const api = '/api/method/dinext_msproject.api.profiles.';
  const url = '/app/ms-project-profiles';
  const project = Cypress.env('project');
  const login = role => cy.request('POST', '/api/method/login', {
    usr: `msp-profile-${role}@example.test`, pwd: Cypress.env('password'),
  }).its('status').should('eq', 200);
  const profile = () => cy.get('.page-form select[data-fieldname="profile"]:visible');
  const dialog = () => cy.get('.modal:visible').last();
  const field = name => dialog().find(`[data-fieldname="${name}"] input:visible`);
  const column = name => dialog().find(`.grid-row[data-idx="1"] .grid-static-col[data-fieldname="${name}"]:visible`);
  const request = (method, url, body) => cy.window().then(win => cy.request({
    method, url, body, failOnStatusCode: false, headers: {'X-Frappe-CSRF-Token': win.frappe.csrf_token},
  }));

  function publish(deletionPolicy, creationPolicy) {
    cy.contains('button', 'Preview draft').click();
    dialog().find('[data-profile-issues] li').should('not.exist');
    if (deletionPolicy) dialog().find('[data-profile-deletion]').should('contain.text', deletionPolicy);
    if (creationPolicy) dialog().find('[data-profile-creation]').should('contain.text', creationPolicy);
    cy.intercept('POST', '**/dinext_msproject.api.profiles.publish').as('publish');
    dialog().contains('button', 'Publish').click();
    cy.wait('@publish').its('response.statusCode').should('eq', 200);
  }

  it('creates, publishes, edits and restores a mapping through Desk', () => {
    const id = `cypress-${Date.now()}`;
    login('admin');
    cy.visit(url);
    cy.contains('button', 'New profile').click();
    field('profile_id').type(id);
    field('profile_label').type('Профиль на стройке');
    dialog().contains('button', 'Add Row').click();
    column('key').click();
    field('key').type('task.workZone');
    column('source').click();
    dialog().find('select[data-fieldname="source"]:visible').select('custom_msp_work_zone');
    column('target').click();
    dialog().find('select[data-fieldname="target"]:visible').select('pjTaskText8');
    dialog().contains('button', 'Save draft').click();
    profile().should('have.value', id);
    publish();
    cy.get('[data-active-version]').should('contain.text', 'Active version 1');
    cy.contains('button', 'Edit draft').click();
    column('target').click();
    dialog().find('select[data-fieldname="target"]:visible').select('pjTaskText12');
    dialog().contains('button', 'Save draft').click();
    cy.contains('button', 'Edit draft').should('be.visible');
    publish();
    cy.get('[data-active-version]').should('contain.text', 'Active version 2');
    cy.contains('button', 'Preview version 1').click();
    dialog().find('[data-profile-changes]').should('contain.text', 'pjTaskText12').and('contain.text', 'pjTaskText8');
    dialog().contains('button', 'Restore version 1').click();
    cy.get('[data-active-version]').should('contain.text', 'Active version 1');
    cy.get('[data-publication-history]').should('contain.text', 'Rollback');
    cy.request({url: api + 'resolve', qs: {project_id: project, purpose: 'managed-plan', profile_id: id}})
      .its('body.message.profile.mappings.0').should('deep.include', {
        key: 'task.workZone', source: {doctype: 'Task', field: 'custom_msp_work_zone'},
        target: {entity: 'Task', field: 'pjTaskText8'},
      });
  });

  it('enforces independent editor and publisher permissions in Desk and through HTTP', () => {
    const id = `permissions-${Date.now()}`;
    const draft = {label: 'Independent roles', projectType: null, isDefault: false, profile: {
      schemaVersion: 1, template: {id: 'managed-plan', version: 1}, mappings: [],
    }};
    login('editor');
    cy.request('POST', api + 'save_draft', {profile_id: id, draft});
    cy.visit(url);
    profile().select(id);
    cy.contains('button', 'Preview draft').click();
    dialog().find('[data-profile-changes]').should('exist');
    dialog().contains('button', /^Publish$/).should('not.exist');
    request('POST', api + 'publish', {profile_id: id, request_id: 'example', preview_token: 'example'})
      .its('status').should('eq', 403);
    request('PUT', '/api/resource/MS%20Project%20Profile/' + id, {active_version: 99})
      .its('status').should('eq', 403);
    cy.clearCookies();
    login('publisher');
    cy.visit(url);
    profile().select(id);
    cy.contains('button', 'Edit draft').should('not.exist');
    request('POST', api + 'save_draft', {profile_id: id, draft})
      .its('status').should('eq', 403);
    publish();
    cy.get('[data-active-version]').should('contain.text', 'Active version 1');
  });

  it('shows the managed creation and deletion policies before publishing and revoking them', () => {
    const id = `${Cypress.env('deletionPolicyPrefix') || 'deletion-policy-'}${Date.now()}`;
    login('admin');
    cy.intercept('GET', '**/dinext_msproject.api.profiles.catalog*').as('deletionPolicyCatalog');
    cy.visit(url);
    cy.wait('@deletionPolicyCatalog').its('response.body.message.canEdit').should('eq', true);
    cy.contains('button', 'New profile').click();
    field('profile_id').type(id);
    field('profile_label').type('Managed deletion acceptance');
    field('allow_task_deletion').should('not.be.checked').check();
    field('allow_task_creation').should('not.be.checked').check();
    dialog().contains('button', 'Add Row').click();
    column('key').click();
    field('key').type('task.title');
    column('source').click();
    dialog().find('select[data-fieldname="source"]:visible').select('subject');
    column('target').click();
    dialog().find('select[data-fieldname="target"]:visible').select('pjTaskText8');
    cy.intercept('POST', '**/dinext_msproject.api.profiles.save_draft').as('saveDeletionPolicy');
    dialog().contains('button', 'Save draft').click();
    cy.wait('@saveDeletionPolicy').its('response.body.message.profileId').should('eq', id);
    profile().should('have.value', id);
    publish('Deletion blocked → Deletion allowed', 'Creation blocked → Creation allowed');
    cy.request({url: api + 'resolve', qs: {project_id: project, purpose: 'managed-plan', profile_id: id}})
      .its('body.message.profile').should('include', {allowTaskDeletion: true, allowTaskCreation: true});

    cy.contains('button', 'Edit draft').click();
    field('allow_task_deletion').should('be.checked').uncheck();
    field('allow_task_creation').should('be.checked').uncheck();
    dialog().contains('button', 'Save draft').click();
    cy.wait('@saveDeletionPolicy').its('response.body.message.profileId').should('eq', id);
    publish('Deletion allowed → Deletion blocked', 'Creation allowed → Creation blocked');
    cy.request({url: api + 'resolve', qs: {project_id: project, purpose: 'managed-plan', profile_id: id}})
      .its('body.message.profile').should(data => {
        expect(data).to.not.have.property('allowTaskDeletion');
        expect(data).to.not.have.property('allowTaskCreation');
      });
  });

  it('binds a site catalog and edits a rule before publishing', () => {
    const id = `catalog-${Date.now()}`;
    const draft = {label: 'Task type catalog', projectType: null, isDefault: false, profile: {
      schemaVersion: 1, template: {id: 'managed-plan', version: 1},
      mappings: [{
        key: 'task.type', source: {doctype: 'Task', field: 'type'}, target: {entity: 'Task', field: 'pjTaskText8'},
        direction: 'both', transform: {id: 'lookupByCode', version: 1, catalog: 'catalog.taskType'},
      }],
      rules: [{
        id: 'allowed-types', field: 'task.type', operator: 'oneOf', version: 1, severity: 'block',
        parameters: {values: ['Design']},
      }],
    }};
    const grid = name => dialog().find(`.frappe-control[data-fieldname="${name}"]`);
    const cell = (table, name) => grid(table).find(`.grid-row[data-idx="1"] .grid-static-col[data-fieldname="${name}"]:visible`);
    login('admin');
    cy.request('POST', api + 'save_draft', {profile_id: id, draft});
    cy.visit(url);
    profile().select(id);
    cy.contains('button', 'Edit draft').click();
    dialog().find('[data-fieldname="catalog_settings"] .section-body').then(body => {
      if (!body.is(':visible')) dialog().find('[data-fieldname="catalog_settings"] .section-head').click();
    });
    grid('catalog_bindings').contains('button', 'Add Row').click();
    cell('catalog_bindings', 'alias').click();
    grid('catalog_bindings').find('input[data-fieldname="alias"]:visible').type('catalog.taskType');
    cell('catalog_bindings', 'source').click();
    grid('catalog_bindings').find('select[data-fieldname="source"]:visible')
      .select(encodeURIComponent(JSON.stringify(['Task Type', 'name'])));
    cell('rules', 'parameters').click();
    grid('rules').find('textarea[data-fieldname="parameters"]:visible').clear()
      .type('{"values":["Implementation"]}', {parseSpecialCharSequences: false});
    cy.intercept('POST', '**/dinext_msproject.api.profiles.save_draft').as('bindCatalog');
    dialog().contains('button', 'Save draft').click();
    cy.wait('@bindCatalog').its('response.statusCode').should('eq', 200);
    publish();
    cy.request({url: api + 'resolve', qs: {project_id: project, purpose: 'managed-plan', profile_id: id}})
      .its('body.message').should(result => {
        expect(result.catalogs['catalog.taskType'].version).to.match(/^[0-9a-f]{64}$/);
        expect(result.profile.rules[0].parameters).to.deep.eq({values: ['Implementation']});
      });
    cy.request({url: api + 'export_draft', qs: {profile_id: id}})
      .its('body.message').should('not.have.property', 'catalogBindings');
  });
});
