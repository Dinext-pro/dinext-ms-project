describe('OAuth MPP export from the task tree', () => {
  const api = name => '/api/method/dinext_msproject.api.automatic_mpp_export.' + name;
  const oauth = name => '/api/method/frappe.integrations.oauth2.' + name;
  const dialog = () => cy.contains('.modal:visible .modal-title', /^Export MPP$/, {timeout: 20000}).closest('.modal');
  const footer = () => dialog().find('.modal-footer');
  const revision = {
    id: '6fd80a85-5062-4257-a625-5b77af20fcff',
    sourceRevision: 'saved-schedule-fingerprint',
    createdAt: '2026-12-05 09:30:00',
  };
  const exportId = 'a'.repeat(64);
  const token = 'cypress-mpp-oauth-user';

  function configureOAuth() {
    const callback = new URL('/api/method/frappe.auth.get_logged_user', Cypress.config('baseUrl'));
    cy.intercept('GET', '**' + api('oauth_config'), {body: {message: {
      clientId: 'mpp-desk', redirectUri: callback.href, scope: 'mpp-export',
    }}});
    cy.intercept({method: 'GET', pathname: oauth('authorize')}, req => {
      expect(req.query).to.include({client_id: 'mpp-desk', code_challenge_method: 'S256', scope: 'mpp-export'});
      expect(req.query.code_challenge).to.match(/^[a-zA-Z0-9_-]{43}$/);
      const destination = new URL(callback.href);
      destination.searchParams.set('code', 'oauth-code');
      destination.searchParams.set('state', req.query.state);
      req.redirect(destination.href);
    });
    cy.intercept({method: 'POST', pathname: oauth('get_token')}, req => {
      const body = new URLSearchParams(req.body);
      expect(body.get('code')).to.eq('oauth-code');
      expect(body.get('code_verifier')).to.match(/^[a-zA-Z0-9_-]{43}$/);
      expect(body.has('client_secret')).to.be.false;
      req.reply({body: {access_token: token, expires_in: 120, token_type: 'Bearer'}});
    });
  }

  function visitTaskTree() {
    cy.request('POST', '/api/method/login', {
      usr: Cypress.env('username') || 'msp-browser@example.test',
      pwd: Cypress.env('password'),
    }).its('status').should('eq', 200);
    cy.visit('/app/tree/Task?project=' + encodeURIComponent(Cypress.env('project')));
    cy.window({timeout: 90000}).its('frappe.views.trees.Task.page.fields_dict.project', {timeout: 90000})
      .should(field => expect(field.get_value()).to.eq(Cypress.env('project')));
    cy.contains('button', 'Export MPP', {timeout: 90000}).should('be.visible');
  }

  function openExport({options = false, slowOpening = false} = {}) {
    configureOAuth();
    visitTaskTree();
    if (slowOpening) {
      cy.document().then(document => {
        const style = document.createElement('style');
        style.textContent = '.modal-backdrop.fade { transition-duration: 2s !important; }';
        document.head.append(style);
      });
    }
    if (options) {
      const group = '.inner-group-button[data-label="Actions"]';
      cy.get(group).find('button').click();
      cy.get(group).find('a[data-label="MPP%20export%20options"]').click();
    } else {
      cy.contains('button', 'Export MPP').click({waitForAnimations: false});
    }
  }

  function noCurrentSchedule() {
    cy.intercept('POST', '**' + api('start'), {
      statusCode: 409, body: {message: {code: 'no_current_schedule'}},
    });
  }

  it('loads choices using the current user’s OAuth token', () => {
    noCurrentSchedule();
    cy.intercept({method: 'GET', pathname: api('choices')}, req => {
      expect(req.headers.authorization).to.eq('Bearer ' + token);
      req.reply({body: {message: {revision: null, purposes: [], recentJobs: []}}});
    }).as('choices');
    openExport();
    cy.wait('@choices');
    dialog().should('contain.text', 'There is no saved schedule available for export with your permissions.');
    footer().contains('button', 'Export internal MPP').should('not.exist');
  });

  it('automatically verifies the current internal schedule and downloads it under OAuth', () => {
    let verified = false;
    cy.intercept('POST', '**' + api('start'), req => {
      expect(req.headers.authorization).to.eq('Bearer ' + token);
      expect(req.body).to.include({purpose: 'internal-export', download_if_ready: true});
      expect(req.body.project_id).to.eq(Cypress.env('project'));
      expect(req.body).not.to.have.property('schedule_revision_id');
      req.reply({body: {message: {exportId}}});
    }).as('start');
    cy.intercept({method: 'GET', pathname: api('status')}, req => {
      req.reply({body: {message: {state: verified ? 'ready' : 'pending'}}});
    }).as('status');
    cy.intercept({method: 'GET', pathname: api('download')}, req => {
      expect(req.headers.authorization).to.eq('Bearer ' + token);
      expect(req.query).to.deep.eq({export_id: exportId, purpose: 'internal-export', part: 'mpp'});
      req.reply({headers: {'content-disposition': 'attachment; filename="schedule.mpp"', 'content-type': 'application/octet-stream'}, body: 'mpp'});
    }).as('download');
    openExport({slowOpening: true});
    cy.wait('@start');
    cy.wait('@status');
    dialog().should('contain.text', 'Awaiting Project verification');
    dialog().contains('button', 'Download MPP').should('not.exist');
    dialog().contains('button', 'Copy export request ID').should('not.exist');
    cy.then(() => { verified = true; });
    cy.wait('@download', {timeout: 25000});
    cy.get('body').should('not.contain.text', 'Download verification report');
  });

  it('downloads the already verified MPP in the response to the export button', () => {
    cy.intercept({method: 'GET', pathname: api('choices')}, {statusCode: 500}).as('choices');
    cy.intercept({method: 'GET', pathname: api('status')}, {statusCode: 500}).as('status');
    cy.intercept('POST', '**' + api('start'), req => {
      expect(req.headers.authorization).to.eq('Bearer ' + token);
      expect(req.body).to.include({project_id: 'another-project', purpose: 'internal-export', download_if_ready: true});
      req.reply({headers: {'content-disposition': 'attachment; filename="mpp-ready-regression.mpp"',
        'content-type': 'application/octet-stream'}, body: 'verified mpp'});
    }).as('readyFile');
    configureOAuth();
    visitTaskTree();
    cy.window().its('frappe.views.trees.Task.page.fields_dict.project').then(field => {
      cy.stub(field, 'get_value').returns('another-project');
    });
    cy.contains('button', 'Export MPP').click({waitForAnimations: false});
    cy.wait('@readyFile');
    cy.readFile(`${Cypress.config('downloadsFolder')}/mpp-ready-regression.mpp`).should('eq', 'verified mpp');
    cy.get('@choices.all').should('have.length', 0);
    cy.get('@status.all').should('have.length', 0);
  });

  it('follows a pending export after reopening the dialog without a current revision', () => {
    noCurrentSchedule();
    let verified = false;
    const saved = {...revision, purposes: ['internal-export']};
    cy.intercept({method: 'GET', pathname: api('choices')}, req => {
      req.reply({body: {message: {
        revision: null, purposes: [], savedRevisions: [saved], recentJobs: [{
          exportId, purpose: 'internal-export', scheduleRevisionId: saved.id,
          state: verified ? 'ready' : 'pending', createdAt: saved.createdAt,
        }],
      }}});
    });
    cy.intercept({method: 'GET', pathname: api('status')}, req => {
      expect(req.query).to.include({export_id: exportId, purpose: 'internal-export'});
      verified = true;
      req.reply({body: {message: {state: 'ready'}}});
    }).as('archivedStatus');
    openExport({slowOpening: true});
    cy.wait('@archivedStatus');
    dialog().find(`[data-export-id="${exportId}"]`).contains('button', 'Download MPP').should('be.visible');
    dialog().contains('button', 'Download verification report').should('not.exist');
    footer().contains('button', 'Refresh').should('be.visible');
    dialog().find('select').select(saved.id);
    footer().contains('button', 'Export internal MPP').should('have.class', 'btn-primary');
  });

  it('uses the selected saved revision and withholds download when verification fails', () => {
    const saved = {
      id: '22e3f086-cb6e-442b-b43e-5473398ff4f4',
      sourceRevision: 'older-schedule-fingerprint',
      createdAt: '2026-12-04 09:30:00',
      purposes: ['internal-export'],
    };
    cy.intercept({method: 'GET', pathname: api('choices')}, {body: {message: {
      revision, purposes: ['internal-export', 'contractor-export'], savedRevisions: [saved], recentJobs: [],
    }}}).as('choices');
    cy.intercept('POST', '**' + api('start'), {body: {message: {exportId}}}).as('start');
    cy.intercept('POST', '**' + api('retry'), {body: {message: {exportId}}}).as('retry');
    cy.intercept({method: 'GET', pathname: api('status')}, {body: {message: {state: 'unavailable'}}});
    openExport({options: true});
    cy.wait('@choices');
    footer().contains('button', 'Export contractor MPP').should('exist');
    dialog().contains('label', 'Schedule revision').find('select').select(saved.id);
    footer().contains('button', 'Export contractor MPP').should('not.exist');
    footer().contains('button', 'Export internal MPP').click();
    cy.wait('@start').its('request.body').should('include', {
      schedule_revision_id: saved.id, source_revision: saved.sourceRevision, use_saved_revision: true,
    });
    cy.wait('@retry').its('request.body').should('deep.eq', {export_id: exportId, purpose: 'internal-export'});
    dialog().find('[role="status"]').should('contain.text', 'Project could not verify this MPP.');
    dialog().contains('button', 'Download MPP').should('not.exist');
  });

  it('acknowledges a contractor request and displays access errors', () => {
    cy.intercept({method: 'GET', pathname: api('choices')}, {body: {message: {
      revision, purposes: ['contractor-export'], recentJobs: [],
    }}}).as('choices');
    cy.intercept('POST', '**' + api('start'), {
      statusCode: 403, body: {message: {code: 'forbidden'}},
    }).as('start');
    openExport({options: true});
    cy.wait('@choices');
    footer().contains('button', 'Export internal MPP').should('not.exist');
    footer().contains('button', 'Export contractor MPP').click();
    cy.contains('.modal:visible', 'Request an MPP for the contractor?').contains('button', 'Yes')
      .click({waitForAnimations: false});
    cy.wait('@start').its('request.body').should('include', {
      confirmed_draft: true, purpose: 'contractor-export', schedule_revision_id: revision.id,
    });
    cy.contains('.modal:visible .modal-title', /^Confirm$/).should('not.exist');
    dialog().find('[role="status"]').should('contain.text', 'You do not have permission to export this schedule.');
    dialog().contains('button', 'Download MPP').should('not.exist');
  });

  if (Cypress.env('nativeMpp')) {
    it('authorizes through Dinext and downloads a native Project 2019 file from the live project', () => {
      cy.intercept({method: 'POST', pathname: oauth('get_token')}).as('liveToken');
      cy.intercept({method: 'POST', pathname: api('start')}).as('liveStart');
      cy.intercept({method: 'GET', pathname: api('download'), query: {part: 'mpp'}}).as('liveMpp');

      function checkMpp(response) {
        expect(response.statusCode).to.eq(200);
        const filename = response.headers['content-disposition'].match(/filename="([^"]+\.mpp)"/)[1];
        cy.readFile(`${Cypress.config('downloadsFolder')}/${filename}`, null, {timeout: 15000}).then(file => {
          expect(Cypress.Buffer.from(file).subarray(0, 8).toString('hex')).to.eq('d0cf11e0a1b11ae1');
        });
      }

      function verifyDownload(purpose) {
        cy.wait('@liveStart').then(({request, response}) => {
          expect(request.headers.authorization).to.match(/^Bearer /);
          expect(request.body.purpose).to.eq(purpose);
          if (response.headers['content-disposition']) {
            checkMpp(response);
            return;
          }
          const frozen = response.body.message;
          expect(frozen.exportId).to.match(/^[a-f0-9]{64}$/);
          cy.wait('@liveMpp', {timeout: 150000}).then(({request: download, response: mpp}) => {
            expect(download.query.export_id).to.eq(frozen.exportId);
            checkMpp(mpp);
          });
        });
      }

      visitTaskTree();
      cy.contains('button', 'Export MPP').click({waitForAnimations: false});
      cy.wait('@liveToken').its('response.statusCode').should('eq', 200);
      verifyDownload('internal-export');
      const actions = '.inner-group-button[data-label="Actions"]';
      cy.get(actions).find('button').click();
      cy.get(actions).find('a[data-label="MPP%20export%20options"]').click();
      dialog().contains('button', 'Download verification report').should('not.exist');
      footer().contains('button', 'Export contractor MPP').click();
      cy.contains('.modal:visible', 'Request an MPP for the contractor?').contains('button', 'Yes').click();
      verifyDownload('contractor-export');
    });
  }
});
