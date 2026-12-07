describe('Assignment warning after a committed Desk save', () => {
  const assignment = Cypress.env('capacityAssignment');
  const resource = '/api/resource/Project%20Workload%20Assignment/' + encodeURIComponent(assignment);

  beforeEach(function () {
    if (!assignment) this.skip();
    cy.request({
      method: 'POST',
      url: '/api/method/login',
      body: { usr: Cypress.env('capacityManager'), pwd: Cypress.env('capacityPassword') },
      log: false,
    });
    cy.request('PUT', resource, { wl_value: 2 });
  });

  it('saves the overload and then shows the committed daily excess', () => {
    cy.visit('/app/project-workload-assignment/' + encodeURIComponent(assignment));
    cy.get('[data-fieldname="wl_value"] input:visible', { timeout: 30000 }).should('exist');
    cy.window().its('cur_frm.doc.name').should('eq', assignment);
    cy.get('[data-fieldname="wl_value"] input:visible').first().clear().type('4').blur();
    cy.window().its('cur_frm.doc.wl_value').should(value => expect(Number(value)).to.eq(4));
    cy.intercept('POST', '**/frappe.desk.form.save.savedocs').as('saved');
    cy.intercept('GET', '**/dinext_msproject.api.assignment_capacity.daily_warning*').as('warning');
    cy.get('body').type('{ctrl}s');
    cy.wait('@saved').its('response.statusCode').should('eq', 200);
    cy.wait('@warning').its('response.body.message.days').should('deep.eq', [
      { date: '2030-06-10', capacityHours: 8, assignedHours: 10, excessHours: 2 },
    ]);
    cy.contains(/Excess 2(?:[.,]00)? h|Превышение 2(?:[.,]00)? ч/).should('be.visible');
    cy.request(resource).its('body.data.wl_value').should(value => expect(Number(value)).to.eq(4));
  });
});
