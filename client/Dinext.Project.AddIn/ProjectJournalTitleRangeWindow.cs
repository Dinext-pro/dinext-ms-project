using System;
using System.Drawing;
using System.Windows.Forms;

namespace Dinext.Project.AddIn
{
    internal sealed class ProjectJournalTitleRangeWindow : Form
    {
        public int ChangedTasks { get; private set; }

        public ProjectJournalTitleRangeWindow(ProjectJournalHost host)
        {
            Text = "Вставить правки задач";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(570, 286);
            MinimumSize = new Size(520, 300);
            ShowInTaskbar = false;

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(12) };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(layout);
            var guidance = "Вставьте UID и название в двух столбцах.";
            if (host.CanEditTaskTypes)
                guidance += " В третьем укажите код типа. Пустой третий столбец очищает тип. Пустое название в строке с типом сохраняет название.";
            layout.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(480, 0), Text = guidance });
            var input = new TextBox { Dock = DockStyle.Fill, Multiline = true, WordWrap = false,
                ScrollBars = ScrollBars.Both, AcceptsReturn = true, AcceptsTab = true };
            layout.Controls.Add(input);
            var status = new Label { AutoSize = true, ForeColor = Color.DarkRed, MaximumSize = new Size(535, 0) };
            layout.Controls.Add(status);
            var commands = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
            var apply = new Button { Text = "Применить", AutoSize = true };
            var cancel = new Button { Text = "Отмена", AutoSize = true, DialogResult = DialogResult.Cancel };
            commands.Controls.AddRange(new Control[] { apply, cancel });
            layout.Controls.Add(commands);
            CancelButton = cancel;
            apply.Click += (sender, args) =>
            {
                try
                {
                    ChangedTasks = host.EditTasks(input.Text);
                    DialogResult = DialogResult.OK;
                }
                catch (Exception error)
                {
                    status.Text = ProjectJournalWindow.Explain(error);
                }
            };
        }
    }
}
