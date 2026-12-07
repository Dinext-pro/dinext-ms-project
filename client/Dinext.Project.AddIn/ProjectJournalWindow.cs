using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Dinext.Project.Protocol;
using Dinext.Project.Sync;

namespace Dinext.Project.AddIn
{
    internal sealed class ProjectJournalWindow : Form
    {
        private readonly ProjectJournalHost host;
        private readonly ComboBox tasks = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        private readonly TextBox title = new TextBox { Dock = DockStyle.Fill, MaxLength = 280 };
        private readonly Label taskTypeLabel = new Label { Text = "Тип задачи", AutoSize = true, Visible = false };
        private readonly ComboBox taskType = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, Visible = false };
        private readonly Label status = new Label { AutoSize = true, MaximumSize = new Size(600, 0) };
        private readonly Label queue = new Label { AutoSize = true };
        private readonly Button rename;
        private readonly Button renameRange;
        private readonly Button save;
        private readonly Button publish;
        private readonly Button resolve;
        private readonly Button discardAssignment;
        private readonly Button discardDuration;
        private readonly Button discardTaskMove;
        private readonly Button undo;
        private readonly Button redo;

        public ProjectJournalWindow(ProjectJournalHost host)
        {
            this.host = host;
            Text = "Журнал правок Dinext";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(640, 433);
            MinimumSize = new Size(600, 405);
            ShowInTaskbar = false;

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(16) };
            Controls.Add(layout);
            var access = Buttons();
            var online = Button("Получить снимок", () => Open(offline: false));
            var offline = Button("Открыть без сети", () => Open(offline: true));
            access.Controls.AddRange(new Control[] { online, offline });
            layout.Controls.Add(access);
            layout.Controls.Add(status);
            layout.Controls.Add(queue);
            layout.Controls.Add(new Label { Text = "Задача Project", AutoSize = true });
            layout.Controls.Add(tasks);
            layout.Controls.Add(new Label { Text = "Название", AutoSize = true });
            layout.Controls.Add(title);
            layout.Controls.Add(taskTypeLabel);
            layout.Controls.Add(taskType);
            tasks.SelectedIndexChanged += (sender, args) => Run(() =>
            {
                taskType.Items.Clear();
                taskType.Visible = taskTypeLabel.Visible = false;
                if (tasks.SelectedItem is KeyValuePair<int, string> chosen)
                {
                    title.Text = chosen.Value;
                    var options = host.EditableTaskTypes(chosen.Key);
                    if (options.Count == 0)
                        return;
                    var selected = host.CurrentTaskType(chosen.Key);
                    taskType.DisplayMember = nameof(CatalogEntry.Code);
                    taskType.Items.Add(new CatalogEntry { Id = "", Code = "Без типа" });
                    taskType.Items.AddRange(options.Cast<object>().ToArray());
                    taskType.SelectedIndex = selected == null ? 0 : Array.FindIndex(options.ToArray(), entry => entry.Id == selected) + 1;
                    taskType.Visible = taskTypeLabel.Visible = true;
                }
            });

            var commands = Buttons();
            rename = Button("Применить правки", () =>
            {
                if (!(tasks.SelectedItem is KeyValuePair<int, string> chosen))
                    throw new InvalidOperationException("Выберите задачу.");
                var proposedType = taskType.SelectedItem is CatalogEntry entry && entry.Id.Length > 0 ? entry.Id : null;
                if (taskType.Items.Count != 0 && proposedType != host.CurrentTaskType(chosen.Key))
                    host.SetTaskType(chosen.Key, proposedType, title.Text);
                else
                    host.Rename(chosen.Key, title.Text);
                status.Text = "Правка применена. Сохраните MPP через журнал.";
                LoadTasks(chosen.Key);
            });
            renameRange = Button("Вставить правки", RenameRange);
            save = Button("Сохранить MPP", () =>
            {
                host.Save();
                status.Text = "MPP сохранён. Правки готовы к отправке.";
            });
            publish = Button("Отправить в Dinext", Publish);
            resolve = Button("Разрешить конфликт", Resolve);
            discardAssignment = Button("Отменить черновик назначения", DiscardAssignment);
            discardAssignment.Visible = false;
            discardDuration = Button("Отменить правку длительности", DiscardDuration);
            discardDuration.Visible = false;
            discardTaskMove = Button("Отменить перенос", DiscardTaskMove);
            discardTaskMove.Visible = false;
            commands.Controls.AddRange(new Control[] { rename, renameRange, save, publish, resolve,
                discardAssignment, discardDuration, discardTaskMove });
            layout.Controls.Add(commands);

            var history = Buttons();
            undo = Button("Отменить сохранённую правку", () => ApplyHistory(redo: false));
            redo = Button("Повторить отменённую правку", () => ApplyHistory(redo: true));
            history.Controls.AddRange(new Control[] { undo, redo });
            layout.Controls.Add(history);
            Shown += (sender, args) => Run(() =>
            {
                if (!host.CanEdit)
                    Open(offline: true);
                else
                {
                    status.Text = host.Offline ? "Работа без сети." : "Журнал открыт.";
                    LoadTasks();
                    CheckAssignmentCapacities();
                }
            });
        }

        private void Open(bool offline)
        {
            var ready = host.Open(offline);
            status.Text = ready
                ? (offline ? "Работа без сети по сохранённому снимку." : "Снимок Dinext получен.")
                : ExplainOfflineFailure(host.OfflineFailure);
            if (ready)
            {
                LoadTasks();
                CheckAssignmentCapacities();
            }
        }

        internal static string ExplainOfflineFailure(string reason) => reason switch
        {
            "snapshot_expired" => "Срок действия сохранённого снимка истёк. Получите снимок Dinext для правок.",
            "offline_boot_unverified" => "После перезапуска Windows время снимка требует сверки с Dinext.",
            "snapshot_invalidated" => "Снимок отозван. Получите снимок Dinext для правок.",
            _ => "Нет действующего сохранённого снимка. Получите снимок Dinext для правок.",
        };

        private void CheckAssignmentCapacities()
        {
            try { host.CheckAssignmentCapacities((_, capacity) => ProjectJournalAssignmentWindow.ShowExcess(capacity, this)); }
            catch (Exception error) when (error is ExchangeException || error is HttpRequestException || error is TaskCanceledException)
            {
                status.Text = "Проверка дневного фонда для сохранённого назначения пока недоступна. " + Explain(error);
            }
        }

        private void LoadTasks(int? selected = null)
        {
            var values = host.Tasks();
            tasks.Items.Clear();
            tasks.DisplayMember = "Value";
            tasks.Items.AddRange(values.Cast<object>().ToArray());
            var index = selected.HasValue ? values.ToList().FindIndex(pair => pair.Key == selected.Value) : 0;
            if (values.Count != 0)
                tasks.SelectedIndex = index < 0 ? 0 : index;
        }

        private void RenameRange()
        {
            using var dialog = new ProjectJournalTitleRangeWindow(host);
            if (dialog.ShowDialog(this) != DialogResult.OK)
                return;
            LoadTasks();
            status.Text = dialog.ChangedTasks == 0
                ? "В MPP уже указаны эти значения."
                : $"Изменено задач — {dialog.ChangedTasks}. Сохраните MPP через журнал.";
        }

        private void Publish()
        {
            if (host.PendingTaskMove != null)
            {
                if (host.Open(offline: false) && host.PendingTaskMove == null)
                {
                    LoadTasks();
                    status.Text = "Задача перенесена в рабочем MPP и Dinext.";
                }
                return;
            }
            if (host.PendingDuration != null)
            {
                if (host.Open(offline: false) && host.PendingDuration == null)
                    status.Text = "Длительность и рассчитанные даты сохранены в MPP и Dinext.";
                return;
            }
            var batch = host.Batch ?? host.Freeze();
            var outcome = batch.State == BatchState.Pending ? host.Deliver().Status : (ManagedTitleDeliveryStatus?)null;
            batch = host.Batch;
            if (batch?.State == BatchState.ReceiptStored)
            {
                host.Confirm();
                status.Text = "Dinext подтвердил пакет. Правки сверены с MPP.";
            }
            else if (batch?.State == BatchState.Conflict)
                status.Text = $"Dinext отклонил пакет. Причина — {batch.ConflictCode}.";
            else
            {
                status.Text = outcome switch
                {
                    ManagedTitleDeliveryStatus.AuthenticationRequired =>
                        "Войдите в Dinext через «Привязать MPP». Пакет сохранён в журнале.",
                    ManagedTitleDeliveryStatus.AccessDenied => "Dinext отклонил доступ. Пакет сохранён в журнале.",
                    _ => "Связь с Dinext пока недоступна. Пакет сохранён в журнале.",
                };
            }
        }

        private void DiscardDuration()
        {
            if (MessageBox.Show(this, "Отменить отклонённую правку длительности?", "Dinext", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            host.DiscardDurationConflict();
            status.Text = "Черновик длительности отменён.";
        }

        private void DiscardTaskMove()
        {
            if (MessageBox.Show(this, "Отменить перенос, который отклонил Dinext?", "Dinext", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            host.DiscardRejectedTaskMove();
            status.Text = "Черновик переноса отменён.";
        }

        private void Resolve()
        {
            if (host.PendingDuration?.ConflictCode != null)
            {
                ResolveDuration();
                return;
            }
            if (host.PendingAssignment?.ConflictCode != null)
            {
                var preview = host.PreviewAssignmentConflict();
                var task = host.Tasks().Single(item => item.Key == preview.TaskUid);
                using var assignmentDialog = new ProjectJournalAssignmentConflictWindow(task.Value, preview);
                if (assignmentDialog.ShowDialog(this) == DialogResult.OK &&
                    host.ResolveAssignmentConflict(preview, assignmentDialog.KeepCurrent) != null)
                {
                    status.Text = "Сверенное назначение сохранено в MPP и Dinext.";
                    CheckAssignmentCapacities();
                }
                return;
            }
            var conflict = host.PreviewConflict();
            using var dialog = new ProjectJournalConflictWindow(conflict, conflict.TaskTypeOptions);
            if (dialog.ShowDialog(this) != DialogResult.OK)
                return;
            var replacement = host.ResolveConflict(conflict, dialog.Choices());
            LoadTasks();
            status.Text = replacement == null
                ? "Версия Dinext сохранена в MPP."
                : "Решение сохранено в MPP. Новый пакет готов к отправке.";
        }

        private void ResolveDuration()
        {
            if (host.PendingDuration.Resolution != null)
            {
                host.Open(offline: false);
                LoadTasks();
                status.Text = host.PendingDuration == null
                    ? "Выбранная редакция сохранена."
                    : "Посмотрите новый конфликт длительности в журнале.";
                return;
            }
            var preview = host.PreviewDurationConflict();
            using var dialog = new ProjectJournalDurationConflictWindow(host.DurationConflictTaskTitle(preview), preview);
            if (dialog.ShowDialog(this) != DialogResult.OK)
                return;
            var outcome = host.ResolveDurationConflict(preview, dialog.UseLocal);
            if (outcome == "ready")
                LoadTasks();
            status.Text = outcome switch
            {
                "ready" when dialog.UseLocal => "Ваша длительность пересчитана и сохранена в MPP и Dinext.",
                "ready" => "Текущая редакция Dinext сохранена в рабочем MPP.",
                "pending" => "Dinext проверяет текущий MPP. Нажмите «Разрешить конфликт» после проверки.",
                "waiting_project" => "Закройте Project, чтобы Dinext смог проверить MPP. Затем откройте журнал и повторите выбор.",
                "unavailable" => "Текущая редакция пока недоступна. Черновик сохранён в журнале.",
                "recalculated_pending" => "Редакция снова изменилась. Пересчитанный черновик сохранён в журнале.",
                _ => status.Text,
            };
        }

        private void DiscardAssignment()
        {
            var assignment = host.PendingAssignment;
            if (assignment?.ConflictCode == null || MessageBox.Show(this, "Отменить отклонённый черновик назначения?",
                "Конфликт назначения", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            host.DiscardAssignmentConflict(assignment.BatchId);
            status.Text = "Черновик назначения отменён.";
        }

        private void Run(Action action)
        {
            try
            {
                UseWaitCursor = true;
                action();
            }
            catch (Exception error)
            {
                status.Text = Explain(error);
            }
            finally
            {
                UseWaitCursor = false;
                var assignment = host.PendingAssignment;
                var duration = host.PendingDuration;
                var move = host.PendingTaskMove;
                var available = host.CanEdit && assignment == null && duration == null && move == null;
                tasks.Enabled = title.Enabled = rename.Enabled = renameRange.Enabled = save.Enabled = available;
                taskType.Enabled = available;
                var batch = host.Batch;
                publish.Enabled = duration != null && duration.RequestJson != null && duration.ConflictCode == null ||
                    move != null && move.RequestJson != null && move.ConflictCode == null ||
                    available && batch?.State != BatchState.Conflict;
                resolve.Enabled = duration?.ConflictCode != null || assignment?.ConflictCode != null ||
                    available && batch?.State == BatchState.Conflict;
                discardAssignment.Visible = assignment?.ConflictCode != null;
                discardDuration.Visible = duration?.ConflictCode != null && duration.Resolution == null;
                discardTaskMove.Visible = move?.ConflictCode != null;
                var history = available ? host.SavedHistory : SavedTitleHistoryAction.None;
                undo.Enabled = history == SavedTitleHistoryAction.Undo;
                redo.Enabled = history == SavedTitleHistoryAction.Redo;
                var edits = host.Edits;
                queue.Text = $"Сохранено для отправки — {edits.Count(edit => edit.State == EditState.Saved || edit.State == EditState.Queued)}. " +
                    $"Требуют сохранения — {edits.Count(edit => edit.State == EditState.Prepared || edit.State == EditState.Applied)}.";
                if (assignment?.ConflictCode != null)
                    queue.Text += "\nDinext отклонил черновик назначения. Откройте конфликт в журнале.";
                else if (assignment?.QueuedOffline == true)
                    queue.Text += "\nНазначение ожидает подтверждения Dinext.";
                if (duration?.RequestJson != null)
                {
                    var details = host.ReadPendingDurationDetails();
                    queue.Text += details.ConflictCode == null
                        ? $"\nДлительность {details.Minutes} мин ожидает отправки в Dinext."
                        : $"\nDinext отклонил правку длительности {details.Minutes} мин. Черновик сохранён в журнале.";
                }
                if (move?.RequestJson != null)
                    queue.Text += move.ConflictCode == null
                        ? "\nПеренос задачи ждёт подтверждения Dinext."
                        : "\nDinext отклонил перенос. Черновик доступен в журнале.";
            }
        }

        private void ApplyHistory(bool redo)
        {
            var selected = tasks.SelectedItem is KeyValuePair<int, string> chosen ? (int?)chosen.Key : null;
            if (redo)
                host.RedoSavedTitles();
            else
                host.UndoSavedTitles();
            status.Text = redo ? "Правка повторена и сохранена в MPP." : "Правка отменена и сохранена в MPP.";
            LoadTasks(selected);
        }

        internal static string Explain(Exception error)
        {
            var message = error switch
            {
                JournalException journal when journal.Code == "snapshot_expired" => "Срок действия снимка истёк. Получите новый снимок Dinext.",
                JournalException journal when journal.Code == "snapshot_invalidated" => "Снимок отозван. Получите новый снимок Dinext.",
                JournalException journal when journal.Code == "offline_edit_forbidden" => "Снимок не даёт права на эту правку задачи.",
                JournalException journal when journal.Code == "invalid_title" => "Введите название задачи длиной до 140 символов в одной строке.",
                JournalException journal when journal.Code == "value_not_allowed" => "Значение запрещено правилами Dinext.",
                JournalException journal when journal.Code == "type_id_invalid" => "Выберите тип задачи из справочника Dinext.",
                JournalException journal when journal.Code == "duplicate_title_task" => "UID задачи повторяется.",
                JournalException journal when journal.Code == "batch_too_large" => "В одном пакете может быть до 100 строк.",
                JournalException journal when journal.Code == "title_undo_unavailable" => "В журнале нет сохранённой правки для отмены.",
                JournalException journal when journal.Code == "title_redo_unavailable" => "В журнале нет отменённой правки для повтора.",
                JournalException journal when journal.Code == "task_deletion_edits_pending" =>
                    "Завершите обмен сохранёнными правками перед удалением задачи.",
                JournalException journal when journal.Code == "task_creation_edits_pending" =>
                    "Завершите обмен сохранёнными правками перед созданием задачи.",
                JournalException journal when journal.Code == "task_move_edits_pending" =>
                    "Отправьте сохранённые правки перед переносом задачи.",
                JournalException journal when journal.Code == "task_move_pending" =>
                    "Откройте журнал, чтобы завершить перенос задачи.",
                JournalException journal when journal.Code == "assignment_edits_pending" =>
                    "Завершите обмен сохранёнными правками перед назначением ресурса.",
                JournalException journal when journal.Code == "assignment_pending" =>
                    "Откройте журнал, чтобы завершить сохранение назначения.",
                JournalException journal when journal.Code == "duration_edits_pending" =>
                    "Отправьте сохранённые правки перед изменением длительности.",
                JournalException journal when journal.Code == "duration_change_pending" =>
                    "Завершите отправку изменения длительности в журнале.",
                JournalException journal when journal.Code == "duration_resolution_pending" =>
                    "Выбранная редакция сохранена в журнале. Завершите её установку.",
                MppCalendarChangedException _ => "Календарь MPP изменился. Сверьте его с последней сохранённой редакцией, чтобы продолжить работу с журналом.",
                MppTaskLookupChangedException _ => "Список значений текстового поля MPP изменился. Сверьте его с сохранённой редакцией, чтобы продолжить работу с журналом.",
                MppTaskTypeMismatchException type => $"У задачи UID {type.TaskUid} разные типы в MPP и снимке Dinext.",
                MppTaskTypeCatalogChangedException _ => "Сопоставление типа задачи или код справочника изменились. Требуется сверка привязки MPP.",
                ExchangeException exchange when exchange.Code == "journal_oauth_unconfigured" =>
                    "На этом сайте Dinext пока недоступен вход из Microsoft Project.",
                ExchangeException exchange when exchange.Code == "journal_oauth_declined" =>
                    "Вход в Dinext отменён. Его можно начать снова.",
                ExchangeException exchange when exchange.Code == "journal_oauth_required" || exchange.StatusCode == 401 =>
                    "Войдите в Dinext через «Привязать MPP», чтобы подключить журнал.",
                ExchangeException exchange when exchange.Code == "working_mpp_not_found" =>
                    "Скачайте внутренний MPP из дерева задач Dinext под своей учётной записью и откройте его для привязки.",
                ExchangeException exchange when exchange.Code == "working_mpp_stale" =>
                    "Редакция графика изменилась. Скачайте текущий внутренний MPP из Dinext.",
                ExchangeException exchange when exchange.Code == "working_mpp_ambiguous" =>
                    "Dinext нашёл несколько редакций для этого файла. Скачайте текущий внутренний MPP из проекта.",
                ExchangeException exchange when exchange.Code == "profile_not_available" =>
                    "Для этого проекта требуется опубликованный профиль управляемого плана по умолчанию.",
                ExchangeException exchange when exchange.Code == "task_deletion_disabled" =>
                    "Опубликованный профиль Dinext запрещает удаление задач.",
                ExchangeException exchange when exchange.Code == "task_creation_disabled" =>
                    "Опубликованный профиль Dinext запрещает создание задач.",
                ExchangeException exchange when exchange.Code == "task_move_disabled" =>
                    "Опубликованный профиль Dinext запрещает перенос задач.",
                ExchangeException exchange when exchange.Code == "task_move_unchanged" =>
                    "Задача уже на выбранной позиции.",
                ExchangeException exchange when exchange.Code == "task_move_invalid_parent" =>
                    "Выберите группу задач или верхний уровень.",
                ExchangeException exchange when exchange.Code == "stale_tree_order" =>
                    "Порядок задач в Dinext расходится с минутной редакцией рабочего MPP.",
                ExchangeException exchange when exchange.Code == "assignment_command_disabled" =>
                    "Опубликованный профиль Dinext запрещает назначение ресурсов.",
                ExchangeException exchange when exchange.Code == "duration_change_disabled" =>
                    "Опубликованный профиль Dinext запрещает изменение длительности.",
                ExchangeException exchange when exchange.Code == "duration_assignment_effect_unsupported" =>
                    "Пересчёт затронул назначение сотрудника. Черновик доступен в журнале.",
                ExchangeException exchange when exchange.Code == "duration_conflict_changed" ||
                    exchange.Code == "duration_conflict_source_mismatch" =>
                    "Редакция снова изменилась. Откройте конфликт повторно, чтобы увидеть текущие значения.",
                ExchangeException exchange when exchange.Code == "assignment_options_changed" ||
                    exchange.Code == "stale_schedule_revision" =>
                    "Минутная редакция или профиль изменились. Обновите снимок Dinext и повторите выбор ресурса.",
                ExchangeException exchange when exchange.Code == "task_creation_forbidden" =>
                    "Для создания задачи нужны права в Dinext.",
                ExchangeException exchange when exchange.Code == "task_deletion_protected" || exchange.Code == "task_not_deletable" =>
                    "Dinext защищает эту задачу от удаления. Проверьте права, состояние задачи и связанные записи.",
                ExchangeException exchange when exchange.Code == "plan_identity_mismatch" =>
                    "Вход выполнен с другим пользователем или на другом сайте Dinext.",
                ExchangeException exchange => $"Dinext отклонил запрос. Код — {exchange.Code}.",
                HttpRequestException _ => "Связь с Dinext недоступна.",
                TaskCanceledException _ => "Dinext не ответил вовремя.",
                _ => error.Message,
            };
            return error is JournalException rejected && rejected.Row is int row ? $"Строка {row}. {message}" : message;
        }

        private Button Button(string label, Action action)
        {
            var button = new Button { Text = label, AutoSize = true };
            button.Click += (sender, args) => Run(action);
            return button;
        }

        private static FlowLayoutPanel Buttons() =>
            new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
    }

    internal sealed class ProjectJournalSetup : Form
    {
        private readonly TextBox site = new TextBox();
        private readonly Button signIn = new Button { Text = "Войти через Dinext", AutoSize = true };
        private readonly Label signInStatus = new Label { AutoSize = true, MaximumSize = new Size(470, 0) };
        private CancellationTokenSource signInCancellation;

        public string SiteAddress => site.Text.Trim();
        public JournalOAuthTokens Tokens { get; private set; }
        public JournalOAuthAccount Account { get; private set; }

        public ProjectJournalSetup(ProjectJournalConnection previous)
        {
            Text = previous == null ? "Привязать MPP к Dinext" : "Повторно войти в Dinext";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(515, 170);
            ShowInTaskbar = false;
            site.Text = previous?.Site ?? "";
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(14) };
            Controls.Add(layout);
            if (previous == null)
                Add(layout, "Адрес сайта Dinext", site);
            else
                layout.Controls.Add(new Label { Text = $"Пользователь {previous.UserId}", AutoSize = true });
            layout.Controls.Add(signInStatus);
            var commands = new FlowLayoutPanel { AutoSize = true };
            var cancel = new Button { Text = "Отмена", DialogResult = DialogResult.Cancel, AutoSize = true };
            commands.Controls.AddRange(new Control[] { signIn, cancel });
            layout.Controls.Add(commands);
            signIn.Click += SignIn;
            FormClosed += (_, __) => signInCancellation?.Cancel();
            AcceptButton = signIn;
            CancelButton = cancel;
        }

        private async void SignIn(object sender, EventArgs args)
        {
            if (!Uri.TryCreate(SiteAddress, UriKind.Absolute, out var address))
            {
                signInStatus.Text = "Укажите полный адрес сайта Dinext.";
                return;
            }

            using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            signInCancellation = cancellation;
            SetSignInBusy(true);
            signInStatus.Text = "Подключение к Dinext…";
            try
            {
                using var http = ProjectJournalServer.CreateHttp(address);
                var client = new JournalOAuthClient(http, address);
                var attempt = await client.StartAsync(cancellation.Token);
                using var callback = new JournalOAuthLoopback(attempt);
                signInStatus.Text = "Войдите в Dinext в открывшемся браузере.";
                using var browser = Process.Start(new ProcessStartInfo(attempt.AuthorizationUri.AbsoluteUri)
                    { UseShellExecute = true });
                var result = await callback.ReceiveAsync(cancellation.Token);
                Tokens = await client.CompleteAsync(attempt, result, cancellation.Token);
                Account = await client.GetAccountAsync(Tokens.AccessToken, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                DialogResult = DialogResult.OK;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                if (!IsDisposed)
                    signInStatus.Text = "Вход завершён без подключения. Его можно начать снова.";
            }
            catch (Exception error)
            {
                if (!IsDisposed && !cancellation.IsCancellationRequested)
                    signInStatus.Text = error is SocketException
                        ? "Не удалось открыть окно возврата. Закройте другой вход в Dinext и повторите."
                        : ProjectJournalWindow.Explain(error);
            }
            finally
            {
                signInCancellation = null;
                if (!IsDisposed)
                    SetSignInBusy(false);
            }
        }

        private void SetSignInBusy(bool busy)
        {
            signIn.Enabled = !busy;
            site.ReadOnly = busy;
        }

        private static void Add(TableLayoutPanel layout, string label, TextBox input)
        {
            layout.Controls.Add(new Label { Text = label, AutoSize = true });
            input.Dock = DockStyle.Top;
            layout.Controls.Add(input);
        }
    }
}
