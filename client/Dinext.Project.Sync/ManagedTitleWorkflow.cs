using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Dinext.Project.Protocol;

namespace Dinext.Project.Sync;

public sealed partial class ManagedTitleWorkflow
{
    private const string TitleField = "task.title";
    private const string TypeField = OfflineSnapshot.TaskTypeField;
    private const int MaxTitleCharacters = 140;
    internal const int MaximumBatchSize = 100;
    private readonly ScopedJournal _journal;
    private readonly VerifiedServerClock _clock;
    private readonly DateTimeOffset _snapshotServerTime;
    private readonly Guid _snapshotGeneration;
    private readonly ManagedPlanSnapshot _authorization;
    private readonly Dictionary<string, TaskValue> _tasks;
    private readonly Dictionary<string, CatalogSnapshot?> _subjectMappings;
    private readonly Dictionary<string, CatalogSnapshot> _taskTypeMappings;
    private readonly Dictionary<string, string?> _taskTypeIds;
    private readonly CatalogSnapshot? _editableTypeCatalog;
    private readonly OfflineSnapshot? _typedPolicy;
    private readonly ProfileRule[] _rules;
    private readonly bool _typeRuleContextRequired;

    public OfflineSnapshot Policy { get; }
    public IReadOnlyList<CatalogEntry> TaskTypeOptions =>
        _editableTypeCatalog?.Entries.Select(entry => new CatalogEntry { Id = entry.Id, Code = entry.Code }).ToArray()
        ?? Array.Empty<CatalogEntry>();

    /// <summary>The authorization comes from the authenticated client's managed snapshot endpoint.</summary>
    public ManagedTitleWorkflow(ScopedJournal journal, ManagedPlanSnapshot snapshot, VerifiedServerClock clock,
        bool enableTaskType = false)
    {
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        var scope = ScopeFor(snapshot);
        if (!_journal.IsForScope(scope))
            throw new JournalException("snapshot_scope_mismatch");
        if (snapshot.EditableTaskIds is null)
            throw new JournalException("snapshot_incomplete");
        ExchangeClient.ValidateManagedSnapshot(snapshot, scope.ProjectId, snapshot.PlanId);
        _snapshotServerTime = snapshot.ServerTime;
        _snapshotGeneration = _journal.SnapshotGeneration();

        var project = snapshot.Snapshot;
        var profile = snapshot.EffectiveProfile;
        var subjectMappings = profile.Profile.Mappings.Where(mapping => mapping.Source.Field == "subject").ToArray();
        var canWriteTitle = snapshot.CanWriteProject &&
            subjectMappings.Any(mapping => mapping.Direction is "import" or "both");
        var taskGrants = canWriteTitle
            ? snapshot.EditableTaskIds.OrderBy(id => id, StringComparer.Ordinal).ToArray()
            : Array.Empty<string>();
        var catalogs = profile.Catalogs.ToDictionary(entry => entry.Key, entry => CopyCatalog(entry.Value), StringComparer.Ordinal);
        var typeGrants = snapshot.TaskTypes?.EditableTaskIds.OrderBy(id => id, StringComparer.Ordinal).ToArray();
        var titleFields = canWriteTitle ? new[] { TitleField } : Array.Empty<string>();
        var versions = catalogs.ToDictionary(entry => entry.Key, entry => entry.Value.Version, StringComparer.Ordinal);
        var stamp = new ProfileStamp(profile.ProfileId, profile.ProfileVersion, profile.TemplateVersion, profile.ProfileHash);
        OfflineSnapshot CreatePolicy(IReadOnlyList<string> fields, IReadOnlyList<string>? writableTypes = null) =>
            new(scope, project.SchemaVersion, project.Revision, profile.RulesVersion, stamp,
                snapshot.ValidFrom, snapshot.ValidUntil, complete: true, fields, versions, taskGrants, writableTypes);
        _typedPolicy = typeGrants is { Length: > 0 } ? CreatePolicy(titleFields.Append(TypeField).ToArray(), typeGrants) : null;
        Policy = enableTaskType && _typedPolicy is not null ? _typedPolicy : CreatePolicy(titleFields);

        _tasks = project.Tasks.ToDictionary(task => task.TaskId, CopyTask, StringComparer.Ordinal);
        _subjectMappings = subjectMappings.ToDictionary(mapping => mapping.Key,
            mapping => mapping.CatalogAlias is { } alias ? catalogs[alias] : null, StringComparer.Ordinal);
        _taskTypeMappings = profile.Profile.Mappings
            .Where(mapping => mapping.Source.Field == "type" && mapping.CatalogAlias is not null)
            .ToDictionary(mapping => mapping.Key, mapping => catalogs[mapping.CatalogAlias!], StringComparer.Ordinal);
        _taskTypeIds = snapshot.TaskTypes?.Values.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal)
            ?? new Dictionary<string, string?>(StringComparer.Ordinal);
        _editableTypeCatalog = snapshot.TaskTypes is { } taskTypes ? catalogs[taskTypes.Catalog] : null;
        _rules = profile.Profile.Rules.Select(CopyRule).ToArray();
        _typeRuleContextRequired = _rules.Any(rule => rule.Severity == "block" &&
            (_taskTypeMappings.ContainsKey(rule.Field) || rule.Operator == "requiredWhen" &&
             _taskTypeMappings.ContainsKey(rule.Parameters.GetProperty("field").GetString()!)));

        _authorization = new ManagedPlanSnapshot
        {
            PlanId = snapshot.PlanId, SiteId = scope.Site, UserId = scope.User,
            Snapshot = new ProjectSnapshot
            {
                ProjectId = scope.ProjectId, Revision = project.Revision, SchemaVersion = project.SchemaVersion,
                Tasks = _tasks.Values.ToArray(),
            },
            EffectiveProfile = new EffectiveProfile
            {
                ProfileId = profile.ProfileId, ProfileVersion = profile.ProfileVersion, TemplateVersion = profile.TemplateVersion,
                ProfileHash = profile.ProfileHash, RulesVersion = profile.RulesVersion, Catalogs = catalogs,
            },
        };
    }

    public static PlanScope ScopeFor(ManagedPlanSnapshot snapshot)
    {
        if (snapshot is null)
            throw new ArgumentNullException(nameof(snapshot));
        if (snapshot.PlanId == Guid.Empty || snapshot.Snapshot is null ||
            string.IsNullOrWhiteSpace(snapshot.SiteId) || string.IsNullOrWhiteSpace(snapshot.UserId) ||
            string.IsNullOrWhiteSpace(snapshot.Snapshot.ProjectId))
            throw new JournalException("snapshot_incomplete");
        return new PlanScope(snapshot.SiteId, snapshot.UserId, snapshot.Snapshot.ProjectId, snapshot.PlanId.ToString("D"));
    }

    /// <summary>Activates the policy after the caller anchors the clock from a fresh authenticated server response.</summary>
    public void AcceptSnapshot() => _journal.StoreManagedSnapshot(Policy, _clock, _snapshotServerTime, _snapshotGeneration);

    /// <summary>Persists the authorized intent before the caller allows a native mutation.</summary>
    public Guid Prepare(Guid sessionId, string taskId, string originalTitle, string proposedTitle,
        string beforeFingerprint, string expectedAfterFingerprint) =>
        PrepareTitles(sessionId, new[] { new ManagedTitleProposal(taskId, originalTitle, proposedTitle,
            beforeFingerprint, expectedAfterFingerprint) }).Single();

    internal Guid[] PrepareTitles(Guid sessionId, IReadOnlyList<ManagedTitleProposal> proposals)
    {
        ScopedJournal.EnsureFresh(Policy, _clock.UtcNow);
        return _journal.PrepareManagedTitles(sessionId, _clock, Policy, _snapshotGeneration, _snapshotServerTime,
            edits => proposals.Select(proposal => ValidateTitle(proposal, edits)).ToArray());
    }

    private (LocalChange Change, string Before, string After) ValidateTitle(ManagedTitleProposal proposal,
        IReadOnlyList<JournalEdit> edits)
    {
        try
        {
            var task = EditableTask(proposal.TaskId);
            var typeId = ReadTypeForTitleRules(task, edits, proposal.NativeTaskTypes);
            CheckRules(task.TaskId, proposal.ProposedTitle, typeId);
            if (proposal.OriginalTitle != ReadCurrentLocalTitle(task, edits))
                throw new JournalException("title_baseline_mismatch");
            if (proposal.OriginalTitle == proposal.ProposedTitle)
                throw new JournalException("title_unchanged");

            return (CreateTitleChange(task, proposal.OriginalTitle, proposal.ProposedTitle),
                proposal.BeforeFingerprint, proposal.AfterFingerprint);
        }
        catch (JournalException error) when (proposal.Row.HasValue)
        {
            throw new JournalException(error.Code, proposal.Row);
        }
    }

    private static LocalChange CreateTitleChange(TaskValue task, string originalTitle, string proposedTitle) =>
        new(Guid.NewGuid(), "Task", task.TaskId, task.Version, new[] { ChangeField(TitleField, originalTitle, proposedTitle) });

    internal Guid PrepareTaskType(Guid sessionId, string taskId, string? originalType, string? proposedType,
        string originalTitle, string proposedTitle, string beforeFingerprint, string afterFingerprint)
    {
        ScopedJournal.EnsureFresh(Policy, _clock.UtcNow);
        return _journal.PrepareManagedTitles(sessionId, _clock, Policy, _snapshotGeneration, _snapshotServerTime, edits =>
        {
            var task = EditableTask(taskId, TypeField);
            CheckTypeId(proposedType);
            if (ReadCurrentLocalType(task, edits) != originalType)
                throw new JournalException("task_type_baseline_mismatch");
            if (originalType == proposedType)
                throw new JournalException("task_type_unchanged");
            if (ReadCurrentLocalTitle(task, edits) != originalTitle)
                throw new JournalException("title_baseline_mismatch");

            var fields = new List<FieldChange>();
            if (originalTitle != proposedTitle)
            {
                EditableTask(taskId);
                fields.Add(ChangeField(TitleField, originalTitle, proposedTitle));
            }
            CheckRules(taskId, proposedTitle, proposedType);
            fields.Add(ChangeField(TypeField, originalType, proposedType));
            var change = new LocalChange(Guid.NewGuid(), "Task", task.TaskId, task.Version, fields);
            return new[] { (change, beforeFingerprint, afterFingerprint) };
        }).Single();
    }

    private static FieldChange ChangeField(string field, string? before, string? after) =>
        new(field, JsonSerializer.Serialize(before), JsonSerializer.Serialize(after));

    public void MarkApplied(Guid sessionId, Guid operationId, string observedAfterFingerprint) =>
        _journal.MarkApplied(sessionId, operationId, observedAfterFingerprint);

    internal void VerifyApplyAuthority() =>
        _journal.VerifyOfflineManagedAuthority(Policy, _snapshotServerTime, _snapshotGeneration, _clock);

    public PlanCheckpoint? BeginTaskTypeActivation(Guid sessionId, PlanCheckpoint current, string typedFingerprint)
    {
        if (_typedPolicy is null || ReferenceEquals(Policy, _typedPolicy))
            throw new JournalException("task_type_context_unavailable");
        return _journal.BeginTaskTypeActivation(sessionId, current, typedFingerprint, Policy, _typedPolicy,
            _snapshotGeneration, _snapshotServerTime, _clock);
    }

    public PlanCheckpoint BeginSave(Guid sessionId, string observedFingerprint) =>
        _journal.BeginSave(sessionId, observedFingerprint);

    /// <summary>The supplied checkpoint must be observed after a successful native save.</summary>
    public void CompleteSave(Guid sessionId, PlanCheckpoint persistedCheckpoint) =>
        _journal.CompleteSave(sessionId, persistedCheckpoint);

    /// <summary>The caller must hold the managed file exclusively and read its persisted checkpoint.</summary>
    public RecoveryResult Recover(PlanCheckpoint persistedCheckpoint) => _journal.Recover(persistedCheckpoint);

    internal RecoveryResult OpenDocument(ScopedJournal journal, PlanCheckpoint persistedCheckpoint, bool promoteActivationAuthority)
    {
        if (!ReferenceEquals(_journal, journal))
            throw new JournalException("journal_mismatch");
        return _journal.InitializeOrRecover(persistedCheckpoint, promoteActivationAuthority);
    }

    public TitleReconciliation Preview(ProjectSnapshot confirmed) =>
        TitleReconciler.Preview(Policy.Scope, confirmed, _authorization.Snapshot, _journal.ReadEdits());

    /// <summary>Freezes complete saved title changes whose original values and policy are still compatible.</summary>
    public FrozenBatch FreezeSaved(Guid batchId, IReadOnlyList<Guid> operationIds)
    {
        var ids = operationIds.ToArray();
        return _journal.FreezeManagedTitleBatch(batchId, ids, _clock, Policy, edits => BuildRequest(batchId, ids, edits));
    }

    /// <summary>Queues the oldest saved tasks up to the request limit, taking each selected task's full edit chain.</summary>
    public FrozenBatch? FreezeNextSaved(Guid batchId)
    {
        var saved = _journal.ReadEdits().Where(edit => edit.State == EditState.Saved).ToArray();
        if (saved.Length == 0)
            return null;

        var taskIds = new HashSet<string>(saved.Select(edit => edit.Change.EntityId)
            .Distinct(StringComparer.Ordinal).Take(MaximumBatchSize), StringComparer.Ordinal);
        var operations = saved.Where(edit => taskIds.Contains(edit.Change.EntityId)).Select(edit => edit.Change.OpId).ToArray();
        return FreezeSaved(batchId, operations);
    }

    /// <summary>Explicitly replaces a rejected version after a fresh snapshot confirms compatible titles and policy.</summary>
    public FrozenBatch RetryRejected(Guid rejectedBatchId, Guid replacementBatchId) =>
        _journal.RetryRejectedManagedTitleBatch(rejectedBatchId, replacementBatchId, _clock, Policy, (rejected, edits) =>
        {
            using var request = JsonDocument.Parse(rejected.RequestJson);
            var batch = request.RootElement;
            if (!ScopedJournal.PropertyStringMatches(batch, "siteId", Policy.Scope.Site) ||
                !ScopedJournal.PropertyStringMatches(batch, "userId", Policy.Scope.User) ||
                !ScopedJournal.PropertyStringMatches(batch, "planId", Policy.Scope.PlanId) ||
                !batch.TryGetProperty("baseRevision", out var revision) || revision.ValueKind != JsonValueKind.String)
                throw new JournalException("managed_batch_scope_mismatch");
            if (revision.GetString() == Policy.Revision)
                throw new JournalException("retry_requires_current_snapshot");
            return BuildRequest(replacementBatchId, rejected.OperationIds, edits, allowLaterEdits: true);
        });

    /// <summary>Use the client authenticated for the same site and user as the managed snapshot.</summary>
    public ManagedTitleOutbox CreateOutbox(ExchangeClient client) => new(_journal, client, _authorization);

    private string BuildRequest(Guid batchId, IReadOnlyList<Guid> operationIds, IReadOnlyList<JournalEdit> edits,
        bool allowLaterEdits = false)
    {
        var selected = new HashSet<Guid>(operationIds);
        var activeByTask = edits.Where(edit => edit.State is EditState.Prepared or EditState.Applied or EditState.Saved or EditState.Queued)
            .GroupBy(edit => edit.Change.EntityId, StringComparer.Ordinal);
        var operations = new List<Dictionary<string, object?>>();
        foreach (var taskEdits in activeByTask.Where(group => group.Any(edit => selected.Contains(edit.Change.OpId))))
        {
            var prefix = taskEdits.TakeWhile(edit => selected.Contains(edit.Change.OpId)).ToArray();
            if (taskEdits.Skip(prefix.Length).Any(edit => !allowLaterEdits || selected.Contains(edit.Change.OpId) ||
                    edit.State == EditState.Queued))
                throw new JournalException("reconciliation_required");
            operations.Add(CollapseTaskChanges(taskEdits.Key, prefix));
        }
        if (operations.Count > MaximumBatchSize)
            throw new JournalException("batch_too_large");
        return ExchangeClient.PrepareManagedTaskBatch(_authorization, batchId, Policy.Revision, operations);
    }

    private Dictionary<string, object?> CollapseTaskChanges(string taskId, IReadOnlyList<JournalEdit> taskEdits)
    {
        if (!_tasks.TryGetValue(taskId, out var task))
            throw new JournalException("offline_edit_forbidden");
        var first = taskEdits[0];
        var originalVersion = first.Change.ExpectedEntityVersion;
        if (string.IsNullOrWhiteSpace(originalVersion) ||
            (first.Snapshot.Revision == Policy.Revision && originalVersion != task.Version))
            throw new JournalException("reconciliation_required");
        var title = task.Title;
        _taskTypeIds.TryGetValue(taskId, out var typeId);
        var includesTitle = false;
        var includesType = false;
        var operationId = Guid.Empty;
        foreach (var edit in taskEdits)
        {
            if (!edit.Snapshot.SamePolicy(Policy))
                throw new JournalException("policy_changed");
            if (edit.Snapshot.Revision != first.Snapshot.Revision || edit.Change.ExpectedEntityVersion != originalVersion)
                throw new JournalException("reconciliation_required");
            foreach (var field in ManagedFields(edit))
            {
                EditableTask(taskId, field.FieldKey);
                if (field.FieldKey == TitleField)
                {
                    if (ReadTitle(field.OriginalJson) != title)
                        throw new JournalException("reconciliation_required");
                    title = ReadTitle(field.ProposedJson);
                    includesTitle = true;
                }
                else
                {
                    if (ReadType(field.OriginalJson) != typeId)
                        throw new JournalException("reconciliation_required");
                    typeId = ReadType(field.ProposedJson);
                    CheckTypeId(typeId);
                    includesType = true;
                }
            }
            operationId = edit.Change.OpId;
        }
        CheckRules(taskId, title, typeId);
        return BuildTaskOperation(operationId, task, includesTitle ? title : null, includesType, typeId);
    }

    private static Dictionary<string, object?> BuildTaskOperation(Guid operationId, TaskValue task, string? title,
        bool includesType, string? typeId)
    {
        var operation = new Dictionary<string, object?>
        {
            ["opId"] = operationId,
            ["taskId"] = task.TaskId,
            ["expectedVersion"] = task.Version,
        };
        if (title is not null)
            operation.Add("title", title);
        if (includesType)
            operation.Add("typeId", typeId);
        return operation;
    }

    private void CheckRules(string taskId, string proposedTitle, string? typeId)
    {
        if (!IsTitle(proposedTitle))
            throw new JournalException("invalid_title");

        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var availableRules = new List<ProfileRule>();
        foreach (var rule in _rules)
        {
            var dependent = rule.Operator == "requiredWhen" ? rule.Parameters.GetProperty("field").GetString() : null;
            if (!HasRuleInput(rule.Field, taskId) || (dependent is not null && !HasRuleInput(dependent, taskId)))
            {
                if (rule.Severity == "block")
                    throw new JournalException("rule_context_missing");
                continue;
            }
            AddRuleInput(values, rule.Field, proposedTitle, typeId);
            if (dependent is not null)
                AddRuleInput(values, dependent, proposedTitle, typeId);
            availableRules.Add(rule);
        }
        var issue = ProfileRuleEvaluator.Evaluate(availableRules, values, online: false).FirstOrDefault(item => item.Severity == "block");
        if (issue is not null)
            throw new JournalException(issue.Code);
    }

    private TaskValue EditableTask(string taskId, string field = TitleField)
    {
        if (!Policy.EditableFields.Contains(field, StringComparer.Ordinal) ||
            !Policy.TaskGrantsFor(field)!.Contains(taskId, StringComparer.Ordinal) || !_tasks.TryGetValue(taskId, out var task))
            throw new JournalException("offline_edit_forbidden");
        return task;
    }

    private void CheckTypeId(string? id)
    {
        if (_editableTypeCatalog is null || (id is not null &&
            !_editableTypeCatalog.Entries.Any(entry => entry.Id == id)))
            throw new JournalException("type_id_invalid");
    }

    private bool HasRuleInput(string field, string taskId) => _subjectMappings.ContainsKey(field) ||
        (_taskTypeMappings.ContainsKey(field) && _taskTypeIds.ContainsKey(taskId));

    private void AddRuleInput(Dictionary<string, JsonElement> values, string field, string title, string? typeId)
    {
        if (values.ContainsKey(field))
            return;
        var code = _subjectMappings.TryGetValue(field, out var catalog)
            ? ResolveCode(catalog, title)
            : ResolveCode(_taskTypeMappings[field], typeId);
        values.Add(field, JsonSerializer.SerializeToElement(code));
    }

    private string ReadCurrentLocalTitle(TaskValue task, IReadOnlyList<JournalEdit> edits) =>
        ReadCurrentLocalValue(task, edits, TitleField, task.Title, ReadTitle)!;

    private string? ReadCurrentLocalType(TaskValue task, IReadOnlyList<JournalEdit> edits) =>
        ReadCurrentLocalValue(task, edits, TypeField, _taskTypeIds[task.TaskId], ReadType);

    private string? ReadTypeForTitleRules(TaskValue task, IReadOnlyList<JournalEdit> edits,
        IReadOnlyDictionary<string, string?>? nativeTaskTypes)
    {
        var hasBaseline = _taskTypeIds.ContainsKey(task.TaskId);
        var typeId = hasBaseline ? ReadCurrentLocalType(task, edits) : null;
        if (_typeRuleContextRequired && nativeTaskTypes is not null &&
            (!hasBaseline || !nativeTaskTypes.TryGetValue(task.TaskId, out var observed) || observed != typeId))
            throw new JournalException("task_type_baseline_mismatch");
        return typeId;
    }

    private string? ReadCurrentLocalValue(TaskValue task, IReadOnlyList<JournalEdit> edits, string fieldKey,
        string? serverValue, Func<string?, string?> read)
    {
        var last = edits.LastOrDefault(edit => edit.Change.EntityId == task.TaskId &&
            (edit.State is EditState.Applied or EditState.Saved or EditState.Queued or EditState.Acknowledged) &&
            edit.Change.Fields.Any(field => field.FieldKey == fieldKey));
        if (last is null)
            return serverValue;
        var proposedValue = read(ManagedFields(last).Single(field => field.FieldKey == fieldKey).ProposedJson);
        if (last.State == EditState.Acknowledged)
        {
            if (last.Snapshot.Revision != Policy.Revision ||
                (last.Change.ExpectedEntityVersion == task.Version && proposedValue == serverValue))
                return serverValue;
            throw new JournalException("reconciliation_required");
        }
        if (last.Snapshot.Revision != Policy.Revision ||
            !last.Snapshot.SamePolicy(Policy) || last.Change.ExpectedEntityVersion != task.Version)
            throw new JournalException("reconciliation_required");
        return proposedValue;
    }

    private static IReadOnlyList<FieldChange> ManagedFields(JournalEdit edit)
    {
        var change = edit.Change;
        if (change.EntityType != "Task" || change.Fields.Any(field => field.FieldKey is not (TitleField or TypeField)))
            throw new JournalException("reconciliation_required");
        return change.Fields;
    }

    private static string? ResolveCode(CatalogSnapshot? catalog, string? value)
    {
        try
        {
            return catalog is null ? value : catalog.Lookup(value, importToDinext: false);
        }
        catch (ExchangeException error)
        {
            throw new JournalException(error.Code);
        }
    }

    private static string? ReadField(string field, string? json) => field == TitleField ? ReadTitle(json) : ReadType(json);

    private static string ReadTitle(string? json)
    {
        if (json is not null)
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.String)
                return document.RootElement.GetString()!;
        }
        throw new JournalException("reconciliation_required");
    }

    private static string? ReadType(string? json)
    {
        if (json is not null)
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Null)
                return null;
            if (document.RootElement.ValueKind == JsonValueKind.String && document.RootElement.GetString() is { Length: > 0 } typeId)
                return typeId;
        }
        throw new JournalException("reconciliation_required");
    }

    private static bool IsTitle(string? title)
    {
        if (title is null || title.All(character => char.IsWhiteSpace(character) || character is >= '\u001c' and <= '\u001f'))
            return false;
        var length = 0;
        for (var index = 0; index < title.Length; index++)
        {
            var character = title[index];
            if (++length > MaxTitleCharacters || character is '\r' or '\n' or '\0')
                return false;
            if (char.IsHighSurrogate(character) && index + 1 < title.Length && char.IsLowSurrogate(title[index + 1]))
                index++;
            else if (char.IsSurrogate(character))
                return false;
        }
        return true;
    }

    private static TaskValue CopyTask(TaskValue task) => new() { TaskId = task.TaskId, Title = task.Title, Version = task.Version };

    private static CatalogSnapshot CopyCatalog(CatalogSnapshot catalog) => new()
    {
        Version = catalog.Version,
        Entries = catalog.Entries.Select(entry => new CatalogEntry { Id = entry.Id, Code = entry.Code }).ToArray(),
    };

    private static ProfileRule CopyRule(ProfileRule rule) => new()
    {
        Id = rule.Id, Field = rule.Field, Operator = rule.Operator, Version = rule.Version, Severity = rule.Severity,
        Parameters = rule.Parameters.Clone(),
    };
}
