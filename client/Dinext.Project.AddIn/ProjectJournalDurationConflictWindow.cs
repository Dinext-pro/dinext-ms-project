using System.Drawing;
using System.Windows.Forms;
using Dinext.Project.Protocol;

namespace Dinext.Project.AddIn
{
    internal sealed class ProjectJournalDurationConflictWindow : Form
    {
        internal bool UseLocal { get; private set; }

        internal ProjectJournalDurationConflictWindow(string title, DurationConflictPreview conflict)
        {
            Text = "Конфликт длительности";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(605, 136);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(12) };
            layout.Controls.Add(new Label { Text = title, AutoSize = true, MaximumSize = new Size(570, 20), AutoEllipsis = true });
            layout.Controls.Add(new Label { Text = $"Ваш черновик — {conflict.LocalMinutes} мин", AutoSize = true });
            layout.Controls.Add(new Label
            {
                Text = conflict.CurrentMinutes.HasValue
                    ? $"Сохранено в Dinext — {conflict.CurrentMinutes.Value} мин"
                    : "В текущей редакции Dinext нет длительности для этой задачи",
                AutoSize = true,
            });
            var current = new Button { Text = "Взять редакцию Dinext", AutoSize = true, DialogResult = DialogResult.OK };
            var local = new Button
            {
                Text = "Пересчитать мою правку",
                Enabled = conflict.CanUseLocal && conflict.LocalMinutes != conflict.CurrentMinutes,
                AutoSize = true,
                DialogResult = DialogResult.OK,
            };
            local.Click += (sender, args) => UseLocal = true;
            var close = new Button { Text = "Закрыть", AutoSize = true, DialogResult = DialogResult.Cancel };
            var commands = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
            commands.Controls.AddRange(new Control[] { current, local, close });
            layout.Controls.Add(commands);
            Controls.Add(layout);
            CancelButton = close;
        }
    }
}
