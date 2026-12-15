describe('Microsoft Project add-in in the task tree', () => {
  const endpoint = '/api/method/dinext_msproject.api.addin_release.download';
  const command = 'Download add-in';
  const filename = 'Dinext-Project-AddIn-0.1.2.exe';
  const actions = '.inner-group-button[data-label="MS%20Project"]';

  Cypress.on('uncaught:exception', error => {
    if (error.message.includes('ResizeObserver loop completed with undelivered notifications.')) return false;
  });

  function visitTaskTree(showAddIn) {
    const user = Cypress.env('username') || 'msp-browser@example.test';
    const project = Cypress.env('project');
    cy.session(user, () => {
      cy.request({method: 'POST', url: '/api/method/login', log: false,
        body: {usr: user, pwd: Cypress.env('password')},
      }).its('status').should('eq', 200);
    }, {
      validate() {
        cy.request('/api/method/frappe.auth.get_logged_user').its('body.message').should('eq', user);
      },
    });
    cy.intercept('GET', '/app/task/view/tree?*', req => {
      req.continue(res => {
        const flag = /("dinext_msproject_show_addin_download"\s*:\s*)(?:true|false)/;
        expect(res.body).to.match(flag);
        res.body = res.body.replace(flag, (_, key) => key + showAddIn);
      });
    });
    cy.visit('/app/task/view/tree?project=' + encodeURIComponent(project));
    cy.window().its('frappe.views.trees.Task.page.fields_dict.project', {timeout: 90000})
      .should(field => expect(field.get_value()).to.eq(project));
    cy.get(actions, {timeout: 90000}).find('button').should('be.visible');
  }

  function downloadFromMenu() {
    cy.get(actions).find('button').click();
    cy.get(actions).find('a.dropdown-item').should(items => {
      const labels = Array.from(items, item => item.textContent.trim());
      expect(labels.filter(label => label.includes('add-in'))).to.deep.eq([command]);
    });
    cy.get(actions).contains('a.dropdown-item', command).click();
  }

  it('offers only the file commands when the add-in menu setting is disabled', () => {
    visitTaskTree(false);
    cy.get(actions).find('button').click();
    cy.get(actions).find('a.dropdown-item').should(items => {
      expect(Array.from(items, item => item.textContent.trim())).to.have.members(['Export to MPP', 'Import from MPP']);
    });
  });

  it('downloads the published installer through the MS Project menu', () => {
    cy.intercept({method: 'GET', pathname: endpoint}, {
      headers: {'Content-Disposition': 'attachment; filename="' + filename + '"', 'Content-Type': 'application/octet-stream'},
      body: 'signed installer fixture',
    }).as('installer');
    visitTaskTree(true);
    cy.window().then(win => win.frappe.ui.set_theme('dark'));
    downloadFromMenu();
    cy.wait('@installer');
    cy.readFile(Cypress.config('downloadsFolder') + '/' + filename).should('eq', 'signed installer fixture');
  });

  it('tells the user when the installer is not yet available', () => {
    cy.intercept({method: 'GET', pathname: endpoint}, {statusCode: 404}).as('unpublished');
    visitTaskTree(true);
    cy.window().then(win => win.frappe.ui.set_theme('light'));
    downloadFromMenu();
    cy.wait('@unpublished');
    cy.contains('.modal:visible', 'The Microsoft Project add-in is not available for download yet.').should('be.visible');
  });

  if (Cypress.env('liveAddInSha256')) {
    it('downloads the exact published installer using a personal Desk session', () => {
      cy.request({url: endpoint, failOnStatusCode: false}).its('status').should('be.oneOf', [401, 403]);
      cy.intercept({method: 'GET', pathname: endpoint}).as('published');
      visitTaskTree(true);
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
