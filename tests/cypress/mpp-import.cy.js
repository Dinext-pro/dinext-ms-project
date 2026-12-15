describe('MPP import from the task tree', () => {
  Cypress.on('uncaught:exception', error => {
    if (error.message.includes('ResizeObserver loop completed with undelivered notifications.')) return false;
  });
  const modal = () => cy.get('.modal:visible').filter(':has(input[data-mpp-source])');
  const api = name => `**/api/method/dinext_msproject.api.mpp_import_file.${name}`;
  const preview = () => modal().contains('button', 'Preview import');
  const commit = () => modal().contains('button', 'Create draft from MPP');
  const profile = () => modal().find('select[data-fieldname="profile_id"]');

  function chooseFile() {
    modal().find('input[data-mpp-source]').selectFile({
      contents: Cypress.Buffer.from('browser-state test only'), fileName: 'schedule.mpp',
    });
  }

  const group = () => cy.get('.inner-group-button[data-label="MS%20Project"]', {timeout: 90000});
  function openImport() {
    group().find('button').click();
    group().contains('a', 'Import from MPP').click();
  }

  function profileOptions(profiles) {
    cy.intercept('GET', api('profiles') + '*', {body: {message: {defaultProfileId: 'default-profile', profiles}}})
      .as('profiles');
  }


  beforeEach(() => {
    cy.request('POST', '/api/method/login', {
      usr: Cypress.env('username') || 'msp-browser@example.test',
      pwd: Cypress.env('password'),
    }).its('status').should('eq', 200);
    cy.visit('/app/tree/Task?project=' + encodeURIComponent(Cypress.env('project')));
    cy.window({timeout: 90000}).its('frappe.views.trees.Task.page.fields_dict.project', {timeout: 90000})
      .should(field => expect(field.get_value()).to.eq(Cypress.env('project')));
    cy.window().then(win => cy.stub(win.dinext_msproject, 'mppAccessToken').resolves('cypress-import-oauth'));
    profileOptions([{id: 'default-profile', label: 'Default profile'}, {id: 'another-profile', label: 'Another profile'}]);
    openImport();
    cy.wait('@profiles');
    profile().should('have.value', 'default-profile');
    cy.window().its('cur_dialog.display').should('eq', true);
    chooseFile();
  });

  it('shows minute differences and blocks a rejected preview', () => {
    cy.intercept('POST', api('preview'), { body: {message: {
      title: '<img data-mpp-untrusted>', counts: {tasks: 2, dependencies: 1},
      target: {projectName: 'Synthetic target', company: 'Synthetic company'},
      tasks: [{taskUniqueId: 11, name: 'Review concrete', wbs: '1.2', kind: 'task',
        stored: {start: '2019-08-12T08:00:00', finish: '2019-08-12T09:00:00'},
        recalculated: {start: '2019-08-12T08:30:00', finish: '2019-08-12T09:30:00'},
        baseline: {start: '2019-08-09T08:00:00', finish: '2019-08-09T09:00:00', workMinutes: 60},
        progress: {workMinutes: 60, actualWorkMinutes: 12, percentComplete: 45, percentWorkComplete: 20,
          actualDates: {start: '2019-08-12T08:15:00', finish: null}}}],
      issues: [{ severity: 'block', code: 'source_schedule_changed', object: {type: 'task', id: 11},
        field: 'start', source: '2019-08-12T08:00:00',
        expected: '2019-08-12T08:30:00', minutesDelta: 30,
        parentTask: {id: 8, manual: true, finish: '2019-08-12T09:20:00'} }],
      canCommit: false, previewToken: null,
    }}}).as('preview');
    preview().click();
    cy.wait('@preview').its('request.body.project_id').should('eq', Cypress.env('project'));
    modal().should('contain.text', '<img data-mpp-untrusted>')
      .and('contain.text', '2019-08-12T08:30:00').and('contain.text', 'Summary task 8, saved finish 2019-08-12T09:20:00');
    modal().contains('td', /^30$/).should('exist');
    modal().find('[data-mpp-untrusted]').should('not.exist');
    commit().should('not.exist');
    modal().should('contain.text', 'Synthetic target');
    modal().contains('summary', 'Tasks in the MPP').click();
    modal().find('details').should('contain.text', 'Review concrete').and('contain.text', '2019-08-12T09:30:00');
    modal().contains('h6', 'Baseline and actual progress').should('be.visible');
    modal().contains('td', /^2019-08-09T08:00:00$/).should('exist');
    modal().contains('td', /^2019-08-12T08:15:00$/).should('exist');
    modal().contains('td', /^45$/).should('exist');
    modal().contains('td', /^20$/).should('exist');
    cy.window().then(win => win.frappe.ui.set_theme('dark'));
    cy.get('html').should('have.attr', 'data-theme', 'dark');
    modal().should('contain.text', 'Blocked').and('contain.text', '2019-08-12T08:30:00');
    cy.window().then(win => win.frappe.ui.set_theme('light'));
    cy.get('html').should('have.attr', 'data-theme', 'light');
  });

  it('requires a fresh preview for the confirmed manual summary date', () => {
    cy.intercept('POST', api('preview'), req => {
      const accepted = req.body.accept_manual_summary_projection === true;
      req.reply({body: {message: {
        canCommit: accepted, previewToken: accepted ? 'confirmed-summary-preview' : null,
        issues: [accepted
          ? {severity: 'warning', code: 'manual_summary_finish_projected', object: {type: 'task', id: 8},
            field: 'finish', source: '2019-08-12T09:20:00', expected: '2019-08-13'}
          : {severity: 'block', code: 'task_outside_native_parent_dates', object: {type: 'task', id: 11},
            field: 'finish', source: '2019-08-13T09:30:00', expected: '2019-08-12',
            parentTask: {id: 8, manual: true, finish: '2019-08-12T09:20:00'}}],
      }}});
    }).as('preview');

    preview().click();
    cy.wait('@preview').its('request.body.accept_manual_summary_projection').should('eq', false);
    modal().should('contain.text', 'Summary task 8, saved finish 2019-08-12T09:20:00');
    commit().should('not.exist');
    const consent = () => modal().find('input[data-fieldname="manual_summary_projection"]');
    consent().check();
    commit().should('not.exist');
    preview().click();
    cy.wait('@preview').its('request.body.accept_manual_summary_projection').should('eq', true);
    modal().find('td').should('contain.text', '2019-08-12T09:20:00').and('contain.text', '2019-08-13');
    commit().should('be.enabled');
    consent().uncheck();
    commit().should('not.exist');
  });

  it('invalidates edited inputs and repeats an interrupted confirmation with the same request', () => {
    cy.intercept('POST', api('preview'), {
      body: {message: {canCommit: true, previewToken: 'verified-preview', issues: []}},
    }).as('preview');
    preview().click();
    cy.wait('@preview');
    commit().should('be.enabled');
    profile().select('another-profile');
    commit().should('not.exist');
    profile().blur();
    preview().click();
    cy.wait('@preview');
    let firstBody;
    cy.intercept('POST', api('confirm'), req => {
      if (!firstBody) {
        firstBody = req.body;
        expect(firstBody).to.have.property('preview_token', 'verified-preview');
        expect(firstBody.request_id).to.match(/^[0-9a-f-]{36}$/);
        req.reply({statusCode: 502, body: {}});
        return;
      }
      expect(req.body).to.deep.equal(firstBody);
      req.reply({body: {message: {status: 'draft', projectId: Cypress.env('project')}}});
    }).as('commit');
    commit().click();
    cy.wait('@commit').its('response.statusCode').should('eq', 502);
    cy.wait('@commit').its('response.statusCode').should('eq', 200);
    cy.get('.modal:visible input[data-mpp-source]').should('not.exist');
  });

  it('keeps resource mapping optional and sends separate choices for resources with the same name', () => {
    const resources = [7, 9].map(sourceResourceId => ({sourceResourceId, sourceName: 'Survey team'}));
    cy.intercept('POST', api('preview'), {body: {message: {
      canCommit: true, previewToken: 'verified-preview', resources, issues: [],
    }}}).as('preview');
    preview().click();
    cy.wait('@preview');
    commit().should('be.enabled');
    modal().find('[data-mpp-resource="7"] input[type="checkbox"]').check();
    commit().should('not.exist');
    preview().click();
    cy.wait('@preview').its('request.body.worker_bindings').should('deep.equal', {7: {kind: 'external'}});
    commit().should('be.enabled');
    modal().find('[data-mpp-resource="9"] input[type="checkbox"]').check();
    preview().click();
    cy.wait('@preview').its('request.body.worker_bindings').should('deep.equal', {
      7: {kind: 'external'}, 9: {kind: 'external'},
    });
    commit().should('be.enabled');
  });

  it('requires a new preview after a definitive rejection', () => {
    cy.intercept('POST', api('preview'), {
      body: {message: {canCommit: true, previewToken: 'verified-preview', issues: []}},
    }).as('preview');
    preview().click();
    cy.wait('@preview');
    cy.intercept('POST', api('confirm'), {
      statusCode: 409, body: {message: {code: 'target_not_empty'}},
    }).as('commit');
    commit().click();
    cy.wait('@commit');
    commit().should('not.exist');
    preview().should('be.enabled');
    modal().find('[role="status"]').should('contain.text', 'The target project already has tasks.');
  });

  it('checks write permission on the selected project before reopening import', () => {
    modal().contains('button', 'Close').click();
    cy.get('.modal:visible input[data-mpp-source]').should('not.exist');
    cy.intercept({method: 'GET', pathname: '/api/method/frappe.client.has_permission'}, req => {
      expect(req.query).to.include({doctype: 'Project', docname: Cypress.env('project'), perm_type: 'write'});
      req.reply({body: {message: {has_permission: false}}});
    }).as('deniedProject');
    openImport();
    cy.wait('@deniedProject');
    cy.get('.modal:visible').should('contain.text', 'You do not have permission to import a schedule into this project.');
    cy.get('.modal:visible input[data-mpp-source]').should('not.exist');
  });

  it('needs only one MPP and automatically uses the single available profile', () => {
    modal().contains('button', 'Close').click();
    profileOptions([{id: 'default-profile', label: 'Default profile'}]);
    openImport();
    cy.wait('@profiles');
    profile().should('not.exist');
    modal().find('input[type="file"]').should('have.length', 1);
    modal().find('input[data-fieldname="compatibility"]').should('not.exist');
    chooseFile();
    cy.intercept('POST', api('preview'), req => {
      expect(req.headers.authorization).to.eq('Bearer cypress-import-oauth');
      expect(req.body).to.have.property('source_base64');
      expect(req.body.profile_id).to.be.null;
      expect(req.body).not.to.have.property('extraction');
      expect(req.body).not.to.have.property('compatibility_confirmed');
      req.reply({body: {message: {canCommit: true, previewToken: 'native-preview', issues: []}}});
    }).as('preview');
    preview().click();
    cy.wait('@preview');
    commit().should('be.enabled');
  });

  it('previews and applies planned changes to the selected project', () => {
    modal().contains('button', 'Close').click();
    cy.get('.modal:visible input[data-mpp-source]').should('not.exist');
    cy.intercept('GET', api('profiles') + '*', {body: {message: {
      defaultProfileId: null, profiles: [], updateExisting: true,
    }}}).as('returnProfiles');
    openImport();
    cy.wait('@returnProfiles');
    profile().should('not.exist');
    chooseFile();
    cy.intercept('POST', api('preview'), {body: {message: {
      projectId: Cypress.env('project'), updateExisting: true, canCommit: true, previewToken: 'return-preview',
      changes: [{uid: 3, name: 'Installation', field: 'durationMinutes', before: 480, after: 960}], issues: [],
    }}}).as('returnPreview');
    preview().click();
    cy.wait('@returnPreview').its('request.body.profile_id').should('be.null');
    modal().contains('tr', 'Installation').should('contain.text', 'Duration (minutes)')
      .and('contain.text', '480').and('contain.text', '960');
    commit().should('not.exist');
    cy.intercept('POST', api('confirm'), req => {
      expect(req.body).to.include({project_id: Cypress.env('project'), preview_token: 'return-preview'});
      req.reply({body: {message: {status: 'updated', projectId: Cypress.env('project')}}});
    }).as('returnConfirm');
    modal().contains('button', 'Apply MPP changes').click();
    cy.wait('@returnConfirm').its('response.statusCode').should('eq', 200);
    cy.contains('MPP changes applied.').should('be.visible');
    cy.get('.modal:visible input[data-mpp-source]').should('not.exist');
  });

  it('shows all three values for a conflict and blocks confirmation', () => {
    cy.intercept('POST', api('preview'), {body: {message: {
      projectId: Cypress.env('project'), updateExisting: true, canCommit: false, changes: [],
      issues: [
        {code: 'mpp_return_name_conflict', severity: 'block', object: {type: 'task', id: 3},
          field: 'name', base: 'Original task name', source: 'Edited in Project', expected: 'Edited in Dinext'},
        {code: 'source_schedule_changed', severity: 'warning', object: {type: 'task', id: 4},
          field: 'totalSlackMinutes', source: 0, expected: 60},
      ],
    }}}).as('returnConflict');
    preview().click();
    cy.wait('@returnConflict');
    modal().contains('tr', 'The task name changed in both Dinext and the MPP.')
      .should('contain.text', 'Original task name').and('contain.text', 'Edited in Project')
      .and('contain.text', 'Edited in Dinext');
    modal().contains('td', 'Total slack (minutes)').closest('table')
      .should('contain.text', 'Expected value').and('not.contain.text', 'Current value in Dinext');
    modal().contains('button', 'Apply MPP changes').should('not.exist');
    modal().find('[role="status"]').should('contain.text', 'Resolve the conflicts before applying the MPP changes.');
  });
});
