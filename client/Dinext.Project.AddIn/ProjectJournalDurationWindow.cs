using System;
using System.Drawing;
using System.Windows.Forms;

namespace Dinext.Project.AddIn
{
    internal sealed class ProjectJournalDurationWindow : Form
    {
        private readonly NumericUpDown duration = new NumericUpDown
        {
            Minimum = 1, Maximum = int.MaxValue, ThousandsSeparator = true, Width = 130,
        };

        public int Minutes => decimal.ToInt32(duration.Value);

        public ProjectJournalDurationWindow(string task, int minutes)
        {
            Text = "Изменить длительность";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(420, 154);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(12) };
            layout.Controls.Add(new Label { Text = task, AutoEllipsis = true, Dock = DockStyle.Fill });
            layout.Controls.Add(new Label { Text = "Длительность в минутах", AutoSize = true });
            duration.Value = Math.Max(1, minutes);
            layout.Controls.Add(duration);
            var save = new Button { Text = "Пересчитать", AutoSize = true, DialogResult = DialogResult.OK, Enabled = false };
            var cancel = new Button { Text = "Отмена", AutoSize = true, DialogResult = DialogResult.Cancel };
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
            buttons.Controls.AddRange(new Control[] { save, cancel });
            layout.Controls.Add(buttons);
            Controls.Add(layout);
            AcceptButton = save;
            CancelButton = cancel;
            duration.ValueChanged += (_, __) => save.Enabled = Minutes != minutes;
        }
    }
}
