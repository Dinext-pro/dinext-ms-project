using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Dinext.Project.Protocol;

namespace Dinext.Project.AddIn
{
    internal static class AssignmentCapacityNotice
    {
        internal static void ShowExcess(AssignmentCapacity capacity, IWin32Window owner = null)
        {
            if (capacity.Days.Count == 0)
                return;
            using var window = new Form
            {
                Text = "Назначение сохранено. Превышен дневной фонд",
                StartPosition = FormStartPosition.CenterParent,
                ClientSize = new Size(540, 205), ShowInTaskbar = false, MinimizeBox = false,
            };
            var rows = new TextBox
            {
                Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
                Lines = capacity.Days.Select(day => $"{day.Date} · назначено {day.AssignedHours:0.######} ч из " +
                    $"{day.CapacityHours:0.######} ч · превышение {day.ExcessHours:0.######} ч").ToArray(),
            };
            var close = new Button { Text = "ОК", DialogResult = DialogResult.OK, Dock = DockStyle.Bottom };
            window.Controls.Add(rows);
            window.Controls.Add(close);
            window.AcceptButton = close;
            window.CancelButton = close;
            window.ShowDialog(owner);
        }
    }

    internal sealed class ProjectJournalAssignmentConflictWindow : Form
    {
        internal bool KeepCurrent { get; private set; }

        internal ProjectJournalAssignmentConflictWindow(string title, AssignmentConflictPreview conflict)
        {
            Text = "Конфликт назначения";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(565, 155);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(12) };
            layout.Controls.Add(new Label { Text = title, AutoSize = true, MaximumSize = new Size(520, 20), AutoEllipsis = true });
            layout.Controls.Add(new Label { Text = "Исходная редакция — назначения нет", AutoSize = true });
            layout.Controls.Add(new Label { Text = $"Ваш черновик — {conflict.LocalWorkMinutes} мин", AutoSize = true });
            layout.Controls.Add(new Label
            {
                Text = conflict.CurrentAssignment == null
                    ? "Dinext не вернул доступное назначение для этой пары"
                    : $"Сохранено в Dinext — {conflict.CurrentAssignment.WorkMinutes} мин",
                AutoSize = true,
            });

            var current = new Button { Text = "Взять минуты Dinext", Enabled = conflict.CanUseCurrent, AutoSize = true,
                DialogResult = DialogResult.OK };
            current.Click += (sender, args) => KeepCurrent = true;
            var local = new Button { Text = "Сохранить мои минуты", Enabled = conflict.CanUseLocal, AutoSize = true,
                DialogResult = DialogResult.OK };
            local.Click += (sender, args) => KeepCurrent = false;
            var close = new Button { Text = "Закрыть", AutoSize = true, DialogResult = DialogResult.Cancel };
            var commands = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
            commands.Controls.AddRange(new Control[] { current, local, close });
            layout.Controls.Add(commands);
            Controls.Add(layout);
            CancelButton = close;
        }
    }
}
