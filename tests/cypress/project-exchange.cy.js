describe('Dinext MS Project exchange on a Frappe site', () => {
  const project = Cypress.env('project');
  const receipt = Cypress.env('receipt');
  const username = 'msp-browser@example.test';

  beforeEach(() => {
    cy.request('POST', '/api/method/login', {
      usr: username,
      pwd: Cypress.env('password'),
    }).its('status').should('eq', 200);
  });

  it('opens and saves the ordinary Project form after app installation', () => {
    cy.visit('/app/project/' + encodeURIComponent(project));
    cy.window().its('cur_frm.doc.name').should('eq', project);
    const title = 'MS Project Cypress ' + Date.now();
    cy.get('[data-fieldname="project_name"] input:visible').first().clear().type(title).blur();
    cy.window().its('cur_frm.doc.project_name').should('eq', title);
    cy.intercept('POST', '**/frappe.desk.form.save.savedocs').as('save');
    cy.get('body').type('{ctrl}s');
    cy.wait('@save').its('response.statusCode').should('eq', 200);
    cy.request('/api/resource/Project/' + encodeURIComponent(project))
      .its('body.data.project_name').should('eq', title);
  });

  it('denies Desk users a real technical receipt through the standard resource API', () => {
    cy.request({
      url: '/api/resource/MS%20Project%20Exchange%20Receipt/' + encodeURIComponent(receipt),
      failOnStatusCode: false,
    }).then(({ status, body }) => {
      expect(status).to.be.oneOf([403, 404]);
      expect(body).not.to.have.property('data');
    });
  });
});
