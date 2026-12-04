using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Dinext.Project.Sync;

namespace Dinext.Project.AddIn
{
    internal sealed class ProjectJournalConflictWindow : Form
    {
        private const string Keep = "Оставить Project";
        private const string Server = "Взять Dinext";
        private const string Correct = "Ввести название";
        private readonly DataGridView grid = new DataGridView
        {
            Dock = DockStyle.Fill,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells,
            RowHeadersVisible = false,
            MultiSelect = false,
        };

        public ProjectJournalConflictWindow(ManagedTitleConflict conflict)
        {
            Text = "Разрешить конфликт названий";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(1040, 385);
            MinimumSize = new Size(810, 320);
            ShowInTaskbar = false;

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(14) };
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(layout);
            var choice = new DataGridViewComboBoxColumn { HeaderText = "Решение" };
            choice.Items.AddRange(Keep, Server, Correct);
            grid.Columns.AddRange(
                Column("Задача Dinext"), Column("Было"), Column("В Project"), Column("В Dinext"), choice,
                new DataGridViewTextBoxColumn { HeaderText = "Исправленное название" });
            grid.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            foreach (var item in conflict.Entries)
                grid.Rows.Add(item.TaskId, item.BaseTitle, item.LocalTitle, item.ServerTitle, null, null);
            layout.Controls.Add(grid);

            var buttons = new FlowLayoutPanel { AutoSize = true };
            var apply = new Button { Text = "Применить", AutoSize = true };
            var cancel = new Button { Text = "Отложить", DialogResult = DialogResult.Cancel, AutoSize = true };
            apply.Click += (sender, args) =>
            {
                grid.EndEdit();
                if (grid.Rows.Cast<DataGridViewRow>().Any(row =>
                    row.Cells[4].Value == null || Equals(row.Cells[4].Value, Correct) &&
                    string.IsNullOrWhiteSpace(row.Cells[5].Value as string)))
                {
                    MessageBox.Show(this, "Выберите решение для каждой задачи и заполните исправленные названия.", Text);
                    return;
                }
                DialogResult = DialogResult.OK;
            };
            buttons.Controls.AddRange(new Control[] { apply, cancel });
            layout.Controls.Add(buttons);
            AcceptButton = apply;
            CancelButton = cancel;
        }

        public IReadOnlyList<ManagedTitleConflictChoice> Choices() =>
            grid.Rows.Cast<DataGridViewRow>().Select(row =>
            {
                var decision = (string)row.Cells[4].Value switch
                {
                    Keep => TitleConflictResolution.KeepLocal,
                    Server => TitleConflictResolution.UseServer,
                    Correct => TitleConflictResolution.UseCorrected,
                    _ => throw new InvalidOperationException("Выберите решение для каждой задачи."),
                };
                return new ManagedTitleConflictChoice((string)row.Cells[0].Value, decision,
                    decision == TitleConflictResolution.UseCorrected ? (string)row.Cells[5].Value : null);
            }).ToArray();

        private static DataGridViewTextBoxColumn Column(string title) =>
            new DataGridViewTextBoxColumn { HeaderText = title, ReadOnly = true };
    }
}
