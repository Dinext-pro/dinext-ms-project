frappe.ui.form.on("Project Workload Assignment", {
  after_save(frm) {
    const { name, modified } = frm.doc;
    const stillCurrent = () => window.cur_frm === frm && frm.doc.name === name && frm.doc.modified === modified;
    frappe.call({
      method: "dinext_msproject.api.assignment_capacity.daily_warning",
      type: "GET",
      args: { assignment_id: name },
      silent: true,
      callback(response) {
        if (!stillCurrent() || !response.message?.days?.length) return;
        const formatHours = hours => frappe.format(
          hours, { fieldtype: "Float", precision: 2 }, { inline: true }
        );
        const messages = response.message.days.map(day => frappe.utils.escape_html(
          __("On {0}, assigned {1} h of {2} h. Excess {3} h.", [
            frappe.datetime.str_to_user(day.date), formatHours(day.assignedHours),
            formatHours(day.capacityHours), formatHours(day.excessHours),
          ])
        ));
        if (messages.length === 1) {
          frappe.show_alert({ message: messages[0], indicator: "orange" }, 8);
        } else {
          frappe.msgprint({
            title: __("Assignment saved with workload excess"),
            message: messages,
            as_list: true,
            indicator: "orange",
          });
        }
      },
      error() {
        if (stillCurrent()) {
          frappe.show_alert({ message: __("Assignment saved. Workload could not be refreshed."), indicator: "orange" }, 8);
        }
      },
    });
  },
});
