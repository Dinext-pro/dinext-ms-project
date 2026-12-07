describe('Initial MPP import from the task tree', () => {
  const modal = () => cy.get('.modal:visible').filter(':has(input[data-mpp-source])');
  const api = name => `**/api/method/dinext_msproject.api.mpp.${name}`;
  const preview = () => modal().contains('button', 'Preview import');
  const commit = () => modal().contains('button', 'Create draft from MPP');
  const profile = () => modal().find('input[data-fieldname="profile_id"]');

  function chooseFiles() {
    modal().find('input[data-mpp-source]').selectFile({
      contents: Cypress.Buffer.from('browser-state test only'), fileName: 'schedule.mpp',
    });
    modal().find('input[data-mpp-report]').selectFile({
      contents: Cypress.Buffer.from('{"schemaVersion":1}'), fileName: 'report.json',
    });
  }

  beforeEach(() => {
    cy.request('POST', '/api/method/login', {
      usr: Cypress.env('username') || 'msp-browser@example.test',
      pwd: Cypress.env('password'),
    }).its('status').should('eq', 200);
    cy.visit('/app/tree/Task?project=' + encodeURIComponent(Cypress.env('project')));
    cy.window({timeout: 90000}).its('frappe.views.trees.Task.page.fields_dict.project', {timeout: 90000})
      .should(field => expect(field.get_value()).to.eq(Cypress.env('project')));
    cy.contains('button', 'Import from MPP', {timeout: 90000}).click({waitForAnimations: false});
    cy.window().its('cur_dialog.display').should('eq', true);
    chooseFiles();
  });

  it('shows minute differences and blocks a rejected preview', () => {
    cy.intercept('POST', api('preview_import'), { body: {message: {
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
    cy.intercept('POST', api('preview_import'), req => {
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
    cy.intercept('POST', api('preview_import'), {
      body: {message: {canCommit: true, previewToken: 'verified-preview', issues: []}},
    }).as('preview');
    preview().click();
    cy.wait('@preview');
    commit().should('be.enabled');
    profile().type('another-profile');
    commit().should('not.exist');
    profile().blur();
    preview().click();
    cy.wait('@preview');
    let firstBody;
    cy.intercept('POST', api('commit_import'), req => {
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
    modal().find('[role="status"]').should('contain.text', 'The server response was lost');
    commit().click();
    cy.wait('@commit').its('response.statusCode').should('eq', 200);
    cy.get('.modal:visible input[data-mpp-source]').should('not.exist');
  });

  it('sends separate mapping choices for resources that share a name', () => {
    const resources = [7, 9].map(sourceResourceId => ({sourceResourceId, sourceName: 'Survey team'}));
    cy.intercept('POST', api('preview_import'), {body: {message: {
      canCommit: true, previewToken: 'verified-preview', resources, issues: [],
    }}}).as('preview');
    preview().click();
    cy.wait('@preview');
    commit().should('not.exist');
    modal().find('[data-mpp-resource="7"] input[type="checkbox"]').check();
    preview().click();
    cy.wait('@preview').its('request.body.worker_bindings').should('deep.equal', {7: {kind: 'external'}});
    commit().should('not.exist');
    modal().find('[data-mpp-resource="9"] input[type="checkbox"]').check();
    preview().click();
    cy.wait('@preview').its('request.body.worker_bindings').should('deep.equal', {
      7: {kind: 'external'}, 9: {kind: 'external'},
    });
    commit().should('be.enabled');
  });

  it('requires a new preview after a definitive rejection', () => {
    cy.intercept('POST', api('preview_import'), {
      body: {message: {canCommit: true, previewToken: 'verified-preview', issues: []}},
    }).as('preview');
    preview().click();
    cy.wait('@preview');
    cy.intercept('POST', api('commit_import'), {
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
    cy.contains('button', 'Import from MPP').click();
    cy.wait('@deniedProject');
    cy.get('.modal:visible').should('contain.text', 'You do not have permission to import a schedule into this project.');
    cy.get('.modal:visible input[data-mpp-source]').should('not.exist');
  });

  it('creates a new project with the entered details and selects it in the same tree', () => {
    modal().contains('button', 'Close').click();
    cy.get('.modal:visible input[data-mpp-source]').should('not.exist');
    const actions = '.inner-group-button[data-label="Actions"]';
    cy.get(actions).find('button').click();
    cy.get(actions).contains('a', 'New project from MPP').click();
    cy.window().its('cur_dialog.display').should('eq', true);
    cy.intercept('POST', '**/api/method/frappe.client.validate_link', {
      body: {message: {name: 'Synthetic company'}},
    });
    modal().find('input[data-fieldname="new_project_name"]').type('Schedule from MPP');
    cy.window().then(win => win.cur_dialog.set_value('new_company', 'Synthetic company'));
    chooseFiles();

    cy.intercept('POST', api('preview_new_project_import'), req => {
      expect(req.body.project_intent).to.include({projectName: 'Schedule from MPP', company: 'Synthetic company'});
      expect(req.body).not.to.have.property('project_id');
      req.reply({body: {message: {canCommit: true, previewToken: 'new-project-preview', issues: []}}});
    }).as('newPreview');
    cy.intercept('POST', api('commit_new_project_import'), {
      body: {message: {status: 'draft', projectId: 'fresh-mpp-project'}},
    }).as('newCommit');
    cy.window().its('frappe.views.trees.Task.page.fields_dict.project').then(field => {
      cy.stub(field, 'set_value').resolves().as('selectProject');
    });
    preview().click();
    cy.wait('@newPreview');
    commit().click();
    cy.wait('@newCommit');
    cy.get('@selectProject').should('have.been.calledWith', 'fresh-mpp-project');
    cy.location('pathname').should('include', '/tree/Task');
  });
});
