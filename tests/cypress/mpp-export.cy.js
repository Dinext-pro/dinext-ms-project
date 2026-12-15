describe('OAuth MPP export from the task tree', () => {
  Cypress.on('uncaught:exception', error => {
    if (error.message.includes('ResizeObserver loop completed with undelivered notifications.')) return false;
  });
  const api = name => '/api/method/dinext_msproject.api.automatic_mpp_export.' + name;
  const oauth = name => '/api/method/frappe.integrations.oauth2.' + name;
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

  function visitTree() {
    configureOAuth();
    cy.request('POST', '/api/method/login', {
      usr: Cypress.env('username') || 'msp-browser@example.test', pwd: Cypress.env('password'),
    });
    cy.visit('/app/tree/Task?project=' + encodeURIComponent(Cypress.env('project')));
    cy.window().its('frappe.views.trees.Task.page.fields_dict.project', {timeout: 90000})
      .should(field => expect(field.get_value()).to.eq(Cypress.env('project')));
  }

  const group = () => cy.get('.inner-group-button[data-label="MS%20Project"]', {timeout: 90000});
  function download() {
    group().find('button').click();
    group().contains('a', 'Export to MPP').click();
  }

  it('downloads the current project directly with one command and a personal OAuth request', () => {
    cy.intercept('POST', '**' + api('download_current'), req => {
      expect(req.headers.authorization).to.eq('Bearer ' + token);
      expect(req.body).to.deep.equal({project_id: Cypress.env('project')});
      req.reply({headers: {'content-disposition': 'attachment; filename="current-schedule.mpp"',
        'content-type': 'application/octet-stream'}, body: 'current MPP'});
    }).as('download');
    ['choices', 'status', 'start', 'retry'].forEach(method => {
      cy.intercept('**' + api(method) + '*', () => { throw new Error('Unexpected export polling or history request'); });
    });
    visitTree();
    group().find('button svg').should('exist');
    group().find('button').click();
    group().should('contain.text', 'Import from MPP');
    group().contains('a', 'Export to MPP').click();
    cy.wait('@download').its('response.statusCode').should('eq', 200);
    cy.readFile(Cypress.config('downloadsFolder') + '/current-schedule.mpp', 'utf8').should('eq', 'current MPP');
    cy.get('.modal:visible').should('not.exist');
  });

  it('shows the server denial without opening an export dialog', () => {
    cy.intercept('POST', '**' + api('download_current'), {
      statusCode: 403, body: {message: {code: 'forbidden'}},
    }).as('download');
    visitTree();
    download();
    cy.wait('@download');
    cy.contains('You do not have permission to export this schedule.').should('be.visible');
    cy.get('[data-label="MPP%20export%20options"]').should('not.exist');
  });
});
