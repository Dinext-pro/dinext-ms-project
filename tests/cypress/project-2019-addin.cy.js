describe('Project 2019 add-in in the task tree', () => {
  const endpoint = '/api/method/dinext_msproject.api.addin_release.download';
  const command = 'Download add-in for Project 2019';
  const filename = 'Dinext-Project-2019-0.1.2.exe';
  const actions = '.inner-group-button[data-label="Actions"]';

  Cypress.on('uncaught:exception', error => {
    if (error.message.includes('ResizeObserver loop completed with undelivered notifications.')) return false;
  });

  function visitTaskTree() {
    const user = Cypress.env('username') || 'msp-browser@example.test';
    cy.session(user, () => {
      cy.request({method: 'POST', url: '/api/method/login', log: false,
        body: {usr: user, pwd: Cypress.env('password')},
      }).its('status').should('eq', 200);
    });
    cy.visit('/app/tree/Task?project=' + encodeURIComponent(Cypress.env('project')));
    cy.get(actions, {timeout: 90000}).find('button').should('be.visible');
  }

  function downloadFromMenu() {
    cy.get(actions).find('button').click();
    cy.get(actions).contains('a', command).click();
  }

  it('downloads the published installer through the standard Actions menu', () => {
    cy.intercept({method: 'GET', pathname: endpoint}, {
      headers: {'Content-Disposition': 'attachment; filename="' + filename + '"', 'Content-Type': 'application/octet-stream'},
      body: 'signed installer fixture',
    }).as('installer');
    visitTaskTree();
    cy.window().then(win => { win.frappe.ui.set_theme('dark'); });
    downloadFromMenu();
    cy.wait('@installer');
    cy.readFile(Cypress.config('downloadsFolder') + '/' + filename).should('eq', 'signed installer fixture');
  });

  it('tells the user when the installer is not yet available', () => {
    cy.intercept({method: 'GET', pathname: endpoint}, {statusCode: 404}).as('unpublished');
    visitTaskTree();
    cy.window().then(win => { win.frappe.ui.set_theme('light'); });
    downloadFromMenu();
    cy.wait('@unpublished');
    cy.contains('.modal:visible', 'The Project 2019 add-in is not available for download yet.').should('be.visible');
  });

  if (Cypress.env('liveAddInSha256')) {
    it('downloads the exact published installer using a personal Desk session', () => {
      cy.request({url: endpoint, failOnStatusCode: false}).its('status').should('be.oneOf', [401, 403]);
      cy.intercept({method: 'GET', pathname: endpoint}).as('published');
      visitTaskTree();
      downloadFromMenu();
      cy.wait('@published').its('response').then(response => {
        expect(response.statusCode).to.eq(200);
        const publishedName = response.headers['content-disposition'].match(/filename="([^"]+\.exe)"/)[1];
        cy.readFile(Cypress.config('downloadsFolder') + '/' + publishedName, null).then(bytes => {
          cy.window().then(async browser => {
            const digest = await browser.crypto.subtle.digest('SHA-256', new Uint8Array(bytes));
            expect(Cypress.Buffer.from(digest).toString('hex')).to.eq(Cypress.env('liveAddInSha256'));
          });
        });
      });
    });
  }
});
