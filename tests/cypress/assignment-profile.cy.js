describe('Assignment policy in a managed Project profile', () => {
  const endpoint = '/api/method/dinext_msproject.api.profiles.';
  const project = Cypress.env('project');
  const dialog = () => cy.get('.modal:visible').last();
  const field = name => dialog().find(`[data-fieldname="${name}"] input:visible`);

  it('publishes and revokes permission to record assignments', () => {
    const id = `${Cypress.env('assignmentProfilePrefix') || 'assignment-profile-'}${Date.now()}`;
    cy.request({
      method: 'POST',
      url: '/api/method/login',
      body: {
        usr: Cypress.env('assignmentProfileAdmin') || 'msp-profile-admin@example.test',
        pwd: Cypress.env('password'),
      },
      log: false,
    });
    cy.intercept('GET', '**/dinext_msproject.api.profiles.catalog*').as('catalog');
    cy.visit('/app/ms-project-profiles');
    cy.wait('@catalog').its('response.body.message.canEdit').should('eq', true);
    cy.contains('button', 'New profile').click();
    field('profile_id').type(id);
    field('profile_label').type('Synthetic assignment policy');
    field('allow_assignments').should('not.be.checked').check();

    cy.intercept('POST', '**/dinext_msproject.api.profiles.save_draft').as('save');
    cy.intercept('POST', '**/dinext_msproject.api.profiles.publish').as('publish');
    function saveAndPublish(change) {
      dialog().contains('button', 'Save draft').click();
      cy.wait('@save').its('response.body.message.profileId').should('eq', id);
      cy.contains('button', 'Preview draft').click();
      dialog().find('[data-profile-assignments]').should('contain.text', change);
      dialog().contains('button', 'Publish').click();
      cy.wait('@publish').its('response.statusCode').should('eq', 200);
    }
    const effective = () => cy.request({
      url: endpoint + 'resolve', qs: {project_id: project, purpose: 'managed-plan', profile_id: id},
    }).its('body.message.profile');

    saveAndPublish('Assignments blocked → Assignments allowed');
    effective().its('allowAssignments').should('eq', true);

    cy.contains('button', 'Edit draft').click();
    field('allow_assignments').should('be.checked').uncheck();
    saveAndPublish('Assignments allowed → Assignments blocked');
    effective().should('not.have.property', 'allowAssignments');
  });
});
