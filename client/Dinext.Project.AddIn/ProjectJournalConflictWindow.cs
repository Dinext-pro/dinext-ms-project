using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Dinext.Project.Protocol;
using Dinext.Project.Sync;

namespace Dinext.Project.AddIn
{
    internal sealed class ProjectJournalConflictWindow : Form
    {
        private const string Keep = "Оставить Project";
        private const string Server = "Взять Dinext";
        private const string Correct = "Указать значение";
        private const int DecisionColumn = 5;
        private const int CorrectedColumn = 6;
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

        public ProjectJournalConflictWindow(ManagedTitleConflict conflict, IReadOnlyList<CatalogEntry> taskTypes)
        {
            Text = "Разрешить конфликт задач";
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
                Column("Задача Dinext"), Column("Поле"), Column("Было"), Column("В Project"), Column("В Dinext"), choice,
                new DataGridViewTextBoxColumn { HeaderText = "Исправленное значение" });
            grid.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            var options = new[] { new CatalogEntry { Id = "", Code = "Без типа" } }.Concat(taskTypes).ToArray();
            string TypeLabel(string id) => id == null ? options[0].Code
                : taskTypes.FirstOrDefault(entry => entry.Id == id)?.Code ?? id;
            foreach (var item in conflict.Entries)
            {
                if (item.HasTitle)
                    grid.Rows.Add(item.TaskId, "Название", item.BaseTitle, item.LocalTitle, item.ServerTitle);
                if (item.TaskType is { } types)
                {
                    var index = grid.Rows.Add(item.TaskId, "Тип", TypeLabel(types.BaseTypeId), TypeLabel(types.LocalTypeId),
                        TypeLabel(types.ServerTypeId));
                    var row = grid.Rows[index];
                    row.Tag = types;
                    row.Cells[CorrectedColumn] = new DataGridViewComboBoxCell
                    {
                        DataSource = options, DisplayMember = nameof(CatalogEntry.Code), ValueMember = nameof(CatalogEntry.Id),
                    };
                }
            }
            layout.Controls.Add(grid);

            var buttons = new FlowLayoutPanel { AutoSize = true };
            var apply = new Button { Text = "Применить", AutoSize = true };
            var cancel = new Button { Text = "Отложить", DialogResult = DialogResult.Cancel, AutoSize = true };
            apply.Click += (sender, args) =>
            {
                grid.EndEdit();
                if (grid.Rows.Cast<DataGridViewRow>().Any(row =>
                    row.Cells[DecisionColumn].Value == null || Equals(row.Cells[DecisionColumn].Value, Correct) &&
                    (row.Tag is ManagedTaskTypeConflictValues ? row.Cells[CorrectedColumn].Value == null
                        : string.IsNullOrWhiteSpace(row.Cells[CorrectedColumn].Value as string))))
                {
                    MessageBox.Show(this, "Выберите решение для каждого поля и заполните исправленные значения.", Text);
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
            grid.Rows.Cast<DataGridViewRow>().GroupBy(row => (string)row.Cells[0].Value, StringComparer.Ordinal).Select(rows =>
            {
                var title = rows.SingleOrDefault(row => row.Tag == null);
                var type = rows.SingleOrDefault(row => row.Tag is ManagedTaskTypeConflictValues);
                ManagedTaskTypeConflictChoice taskType = null;
                if (type != null)
                {
                    var decision = Decision(type);
                    var corrected = (string)type.Cells[CorrectedColumn].Value;
                    taskType = new ManagedTaskTypeConflictChoice(decision,
                        decision == TitleConflictResolution.UseCorrected && !string.IsNullOrEmpty(corrected) ? corrected : null);
                }
                var titleDecision = title == null ? TitleConflictResolution.UseServer : Decision(title);
                return new ManagedTitleConflictChoice(rows.Key, titleDecision,
                    titleDecision == TitleConflictResolution.UseCorrected ? (string)title.Cells[CorrectedColumn].Value : null, taskType);
            }).ToArray();

        private static TitleConflictResolution Decision(DataGridViewRow row) => (string)row.Cells[DecisionColumn].Value switch
        {
            Keep => TitleConflictResolution.KeepLocal,
            Server => TitleConflictResolution.UseServer,
            Correct => TitleConflictResolution.UseCorrected,
            _ => throw new InvalidOperationException("Выберите решение для каждого поля."),
        };

        private static DataGridViewTextBoxColumn Column(string title) =>
            new DataGridViewTextBoxColumn { HeaderText = title, ReadOnly = true };
    }
}
