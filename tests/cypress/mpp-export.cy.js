describe('Protected MPP export from a Project form', () => {
  const api = name => '/api/method/dinext_msproject.api.mpp_export.' + name;
  const dialog = () => cy.contains('.modal:visible .modal-title', /^Export MPP$/).closest('.modal');
  const revision = {
    id: '6fd80a85-5062-4257-a625-5b77af20fcff',
    sourceRevision: 'saved-schedule-fingerprint',
    createdAt: '2026-12-05 09:30:00',
  };
  const requestId = 'a'.repeat(64);

  function openExport() {
    cy.request('POST', '/api/method/login', {
      usr: Cypress.env('username') || 'msp-browser@example.test',
      pwd: Cypress.env('password'),
    }).its('status').should('eq', 200);
    cy.visit('/app/project/' + encodeURIComponent(Cypress.env('project')));
    cy.contains('button', 'Export MPP', {timeout: 90000}).click({waitForAnimations: false});
  }

  it('uses the authenticated, non-cacheable export context for a Project without a saved schedule', () => {
    cy.intercept({method: 'GET', pathname: api('project_schedule_exports')}).as('exports');
    openExport();
    cy.wait('@exports').then(({response}) => {
      expect(response.statusCode).to.eq(200);
      expect(response.headers['cache-control']).to.include('no-store');
      expect(response.body.message).to.deep.eq({revision: null, purposes: [], recentJobs: []});
    });
    dialog().should('contain.text', 'There is no saved schedule available for export with your permissions.');
    dialog().contains('button', 'Internal MPP').should('not.exist');
    dialog().contains('button', 'Contractor draft MPP').should('not.exist');
  });

  it('requests a protected internal copy and offers both verified downloads', () => {
    let jobs = [];
    cy.intercept({method: 'GET', pathname: api('project_schedule_exports')}, req => {
      req.reply({body: {message: {revision, purposes: ['internal-export'], recentJobs: jobs}}});
    }).as('exports');
    cy.intercept('POST', '**' + api('start_internal_schedule_export'), req => {
      expect(req.body.schedule_revision_id).to.eq(revision.id);
      expect(req.body.source_revision).to.eq(revision.sourceRevision);
      jobs = [{exportId: requestId, purpose: 'internal-export', state: 'pending', createdAt: revision.createdAt}];
      req.reply({body: {message: {exportId: requestId}}});
    }).as('start');
    openExport();
    cy.wait('@exports');
    dialog().contains('button', 'Contractor draft MPP').should('not.exist');
    dialog().contains('button', 'Internal MPP').click();
    cy.wait('@start');
    cy.wait('@exports');
    dialog().should('contain.text', 'Awaiting Project verification');
    dialog().contains('a', 'Download MPP').should('not.exist');
    cy.then(() => { jobs[0].state = 'ready'; });
    dialog().contains('button', 'Refresh').click();
    cy.wait('@exports');
    dialog().contains('a', 'Download MPP').should('have.attr', 'href',
      api('download_internal_export') + '?export_id=' + requestId + '&part=mpp');
    dialog().contains('a', 'Download verification report').should('have.attr', 'href',
      api('download_internal_export') + '?export_id=' + requestId + '&part=report');
    cy.then(() => {
      jobs[0].state = 'unavailable';
      jobs[0].code = 'schedule_source_forbidden';
    });
    dialog().contains('button', 'Refresh').click();
    cy.wait('@exports');
    dialog().should('contain.text', 'You do not have access to the source schedule.');
    dialog().contains('a', 'Download MPP').should('not.exist');
  });

  it('requires confirmation and sends a protected contractor draft request', () => {
    cy.intercept({method: 'GET', pathname: api('project_schedule_exports')}, {body: {message: {
      revision, purposes: ['contractor-export'], recentJobs: [],
    }}}).as('exports');
    cy.intercept('POST', '**' + api('start_contractor_schedule_export'), {
      statusCode: 403, body: {message: {code: 'forbidden'}},
    }).as('start');
    openExport();
    cy.wait('@exports');
    dialog().contains('button', 'Internal MPP').should('not.exist');
    cy.document().then(doc => {
      const style = doc.createElement('style');
      style.textContent = '.modal.fade .modal-dialog {transition-duration: 1s !important; transform: none !important;}';
      doc.head.append(style);
    });
    dialog().contains('button', 'Contractor draft MPP').click();
    cy.contains('.modal:visible', 'Request a draft MPP for the contractor?').contains('button', 'Yes')
      .click({waitForAnimations: false});
    cy.wait('@start').its('request.body').should('include', {
      confirmed_draft: true, require_verified: true, schedule_revision_id: revision.id,
    });
    cy.contains('.modal:visible .modal-title', /^Confirm$/).should('not.exist');
    dialog().find('[role="status"]').should('contain.text', 'You do not have permission to export this schedule.');
    dialog().contains('a', 'Download MPP').should('not.exist');
  });
});
