describe('Task move policy in a managed Project profile', () => {
  const endpoint = '/api/method/dinext_msproject.api.profiles.';
  const dialog = () => cy.get('.modal:visible').last();
  const field = name => dialog().find(`[data-fieldname="${name}"] input:visible`);

  it('reviews, publishes and removes permission to move tasks', () => {
    const id = `${Cypress.env('taskMoveProfilePrefix') || 'task-move-profile-'}${Date.now()}`;
    cy.request({
      method: 'POST',
      url: '/api/method/login',
      body: {usr: Cypress.env('profileAdmin') || 'msp-profile-admin@example.test', pwd: Cypress.env('password')},
      log: false,
    });
    cy.intercept('GET', '**/dinext_msproject.api.profiles.catalog*').as('catalog');
    cy.visit('/app/ms-project-profiles');
    cy.wait('@catalog').its('response.body.message.canEdit').should('eq', true);
    cy.contains('button', 'New profile').click();
    field('profile_id').type(id);
    field('profile_label').type('Synthetic Project task move policy');
    field('allow_task_move').should('not.be.checked').check();

    cy.intercept('POST', '**/dinext_msproject.api.profiles.save_draft').as('save');
    cy.intercept('POST', '**/dinext_msproject.api.profiles.publish').as('publish');
    function saveAndPublish(change) {
      dialog().contains('button', 'Save draft').click();
      cy.wait('@save').its('response.body.message.profileId').should('eq', id);
      cy.contains('button', 'Preview draft').click();
      dialog().find('[data-profile-task-move]').should('contain.text', change);
      dialog().contains('button', 'Publish').click();
      cy.wait('@publish').its('response.statusCode').should('eq', 200);
    }
    const effective = () => cy.request({
      url: endpoint + 'resolve',
      qs: {project_id: Cypress.env('project'), purpose: 'managed-plan', profile_id: id},
    }).its('body.message.profile');

    saveAndPublish('Task moves blocked → Task moves allowed');
    effective().its('allowTaskMove').should('eq', true);

    cy.contains('button', 'Edit draft').click();
    field('allow_task_move').should('be.checked').uncheck();
    saveAndPublish('Task moves allowed → Task moves blocked');
    effective().should('not.have.property', 'allowTaskMove');
  });
});
