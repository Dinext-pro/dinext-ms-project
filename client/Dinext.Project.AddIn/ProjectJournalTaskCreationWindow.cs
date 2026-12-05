using System.Drawing;
using System.Windows.Forms;

namespace Dinext.Project.AddIn
{
    internal sealed class ProjectJournalTaskCreationWindow : Form
    {
        private readonly TextBox title = new TextBox { Dock = DockStyle.Fill, MaxLength = 140 };

        public string TaskTitle => title.Text;

        public ProjectJournalTaskCreationWindow()
        {
            Text = "Создать задачу в рабочем графике";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(420, 115);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(12) };
            layout.Controls.Add(new Label { Text = "Название задачи", AutoSize = true });
            layout.Controls.Add(title);
            var create = new Button { Text = "Создать", AutoSize = true, Enabled = false, DialogResult = DialogResult.OK };
            var cancel = new Button { Text = "Отмена", AutoSize = true, DialogResult = DialogResult.Cancel };
            var commands = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
            commands.Controls.AddRange(new Control[] { create, cancel });
            layout.Controls.Add(commands);
            Controls.Add(layout);
            AcceptButton = create;
            CancelButton = cancel;
            title.TextChanged += (_, __) => create.Enabled = !string.IsNullOrWhiteSpace(title.Text);
        }
    }
}
