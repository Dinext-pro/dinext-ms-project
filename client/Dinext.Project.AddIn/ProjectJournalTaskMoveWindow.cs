using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace Dinext.Project.AddIn
{
    internal sealed class ProjectJournalTaskMoveWindow : Form
    {
        private readonly ComboBox parents = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly ComboBox positions = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };

        internal ProjectJournalTaskMoveWindow(string taskTitle, IReadOnlyList<TaskMoveTarget> tasks)
        {
            Text = "Перенос задачи";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            ShowInTaskbar = false;
            MaximizeBox = MinimizeBox = false;
            ClientSize = new Size(515, 178);

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1 };
            Controls.Add(layout);
            layout.Controls.Add(new Label { Text = taskTitle, AutoEllipsis = true, Dock = DockStyle.Fill });
            layout.Controls.Add(new Label { Text = "Родитель", AutoSize = true });
            layout.Controls.Add(parents);
            layout.Controls.Add(new Label { Text = "Позиция в ветви", AutoSize = true });
            layout.Controls.Add(positions);

            var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
            var move = new Button { Text = "Перенести", AutoSize = true, Enabled = false, DialogResult = DialogResult.OK };
            var cancel = new Button { Text = "Отмена", AutoSize = true, DialogResult = DialogResult.Cancel };
            buttons.Controls.AddRange(new Control[] { cancel, move });
            layout.Controls.Add(buttons);
            AcceptButton = move;
            CancelButton = cancel;

            parents.DisplayMember = positions.DisplayMember = nameof(KeyValuePair<string, string>.Value);
            parents.Items.Add(new KeyValuePair<string, string>(null, "Верхний уровень"));
            parents.Items.AddRange(tasks.Where(task => task.CanBeParent).Select(task =>
                (object)new KeyValuePair<string, string>(task.TaskId, task.Outline + "  " + task.Title)).ToArray());
            positions.Enabled = false;
            parents.SelectedIndexChanged += (_, __) =>
            {
                positions.Items.Clear();
                positions.Enabled = parents.SelectedItem is KeyValuePair<string, string>;
                if (parents.SelectedItem is KeyValuePair<string, string> parent)
                {
                    positions.Items.Add(new KeyValuePair<string, string>(null, "В конец ветви"));
                    positions.Items.AddRange(tasks.Where(task => task.ParentTaskId == parent.Key).Select(task =>
                        (object)new KeyValuePair<string, string>(task.TaskId, "Перед " + task.Outline + "  " + task.Title)).ToArray());
                    positions.SelectedIndex = 0;
                }
            };
            positions.SelectedIndexChanged += (_, __) =>
                move.Enabled = parents.SelectedIndex >= 0 && positions.SelectedIndex >= 0;
        }

        internal (string ParentTaskId, string BeforeTaskId)? Selection =>
            parents.SelectedItem is KeyValuePair<string, string> parent &&
            positions.SelectedItem is KeyValuePair<string, string> position
                ? (parent.Key, position.Key) : ((string, string)?)null;
    }
}
