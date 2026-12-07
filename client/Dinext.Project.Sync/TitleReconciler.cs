using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Dinext.Project.Protocol;

namespace Dinext.Project.Sync;

public enum TitleDisposition
{
    AdoptServer,
    Converged,
    ProposeLocal,
    ConcurrentConflict,
    Unavailable,
    AwaitingReceipt,
    ReconciliationRequired,
}

public sealed class TitleDecision
{
    public TitleDisposition Disposition { get; }
    public string? TaskId { get; }
    public string? BaseTitle { get; }
    public string? LocalTitle { get; }
    public string? ServerTitle { get; }
    public string? ServerTaskVersion { get; }
    public IReadOnlyList<Guid> OperationIds { get; }

    internal TitleDecision(TitleDisposition disposition, Guid[] operationIds, TaskValue? server = null,
        string? baseTitle = null, string? localTitle = null)
    {
        Disposition = disposition;
        TaskId = server?.TaskId;
        BaseTitle = baseTitle;
        LocalTitle = localTitle;
        ServerTitle = server?.Title;
        ServerTaskVersion = server?.Version;
        OperationIds = Array.AsReadOnly(operationIds);
    }
}

public sealed class TitleReconciliation
{
    public string CurrentRevision { get; }
    public IReadOnlyList<TitleDecision> Decisions { get; }

    internal TitleReconciliation(string currentRevision, List<TitleDecision> decisions)
    {
        CurrentRevision = currentRevision;
        Decisions = decisions.AsReadOnly();
    }
}

public static class TitleReconciler
{
    private const string TitleField = "task.title";

    /// <summary>
    /// Compares snapshots for the same authenticated scope and journal entries in save order.
    /// A proposed local value needs current business validation before it can be published.
    /// </summary>
    public static TitleReconciliation Preview(PlanScope scope, ProjectSnapshot confirmed,
        ProjectSnapshot current, IReadOnlyList<JournalEdit> edits)
    {
        var baseline = TaskIndex(scope, confirmed);
        var server = TaskIndex(scope, current);
        var local = LocalTitles(scope, edits);
        var decisions = new List<TitleDecision>();

        foreach (var task in server.Values.OrderBy(task => task.TaskId, StringComparer.Ordinal))
        {
            baseline.TryGetValue(task.TaskId, out var original);
            if (local.TryGetValue(task.TaskId, out var pending))
                decisions.Add(Compare(original, confirmed.Revision, task, pending));
            else if (original?.Title != task.Title || original?.Version != task.Version)
                decisions.Add(new TitleDecision(TitleDisposition.AdoptServer, Array.Empty<Guid>(), task, original?.Title));
        }

        // The permission-filtered snapshot cannot distinguish deletion from loss of access.
        // Order redacted entries by their local operation IDs rather than the hidden task IDs.
        foreach (var operations in local.Where(pair => !server.ContainsKey(pair.Key))
                     .Select(pair => OperationIds(pair.Value)).OrderBy(ids => ids[0]))
            decisions.Add(new TitleDecision(TitleDisposition.Unavailable, operations));

        return new TitleReconciliation(current.Revision, decisions);
    }

    private static TitleDecision Compare(TaskValue? original, string baseRevision, TaskValue server, JournalEdit[] pending)
    {
        var operations = OperationIds(pending);
        var localTitle = ReadLocalTitle(original, baseRevision, pending);
        if (pending.Any(edit => edit.State == EditState.Queued && edit.FrozenBatchState != BatchState.Conflict))
            return new TitleDecision(TitleDisposition.AwaitingReceipt, operations, server, original?.Title, localTitle);
        if (original is null || localTitle is null)
            return new TitleDecision(TitleDisposition.ReconciliationRequired, operations, server, original?.Title);
        if (localTitle == server.Title)
            return new TitleDecision(TitleDisposition.Converged, operations, server, original.Title, localTitle);
        if (localTitle == original.Title)
            return new TitleDecision(TitleDisposition.AdoptServer, operations, server, original.Title, localTitle);
        var disposition = original.Title == server.Title ? TitleDisposition.ProposeLocal : TitleDisposition.ConcurrentConflict;
        return new TitleDecision(disposition, operations, server, original.Title, localTitle);
    }

    private static string? ReadLocalTitle(TaskValue? original, string baseRevision, JournalEdit[] pending)
    {
        if (original is null)
            return null;

        var title = original.Title;
        foreach (var edit in pending)
        {
            // A title-only publisher must leave an operation with other fields intact.
            if (edit.Change.Fields.Count != 1 || edit.Snapshot.Revision != baseRevision ||
                edit.Change.ExpectedEntityVersion != original.Version)
                return null;

            var field = edit.Change.Fields[0];
            if (ReadTitle(field.OriginalJson) != title || ReadTitle(field.ProposedJson) is not { } proposed)
                return null;
            title = proposed;
        }
        return title;
    }

    private static string? ReadTitle(string? json)
    {
        if (json is null)
            return null;
        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind == JsonValueKind.String ? document.RootElement.GetString() : null;
    }

    private static Dictionary<string, JournalEdit[]> LocalTitles(PlanScope scope, IReadOnlyList<JournalEdit> edits)
    {
        var eligible = edits.Where(edit => (edit.State is EditState.Saved or EditState.Queued) &&
            edit.Change.EntityType == "Task" && edit.Change.Fields.Any(field => field.FieldKey == TitleField)).ToArray();
        var scopeKey = scope.Key;
        if (eligible.Any(edit => edit.Snapshot.Scope.Key != scopeKey))
            throw new JournalException("reconciliation_scope_mismatch");
        return eligible.GroupBy(edit => edit.Change.EntityId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
    }

    private static Dictionary<string, TaskValue> TaskIndex(PlanScope scope, ProjectSnapshot snapshot)
    {
        if (snapshot.ProjectId != scope.ProjectId)
            throw new JournalException("reconciliation_scope_mismatch");
        if (snapshot.SchemaVersion != 1 || string.IsNullOrWhiteSpace(snapshot.Revision) || snapshot.Tasks is null)
            throw new JournalException("reconciliation_snapshot_invalid");

        var index = new Dictionary<string, TaskValue>(StringComparer.Ordinal);
        foreach (var task in snapshot.Tasks)
        {
            if (task is null || string.IsNullOrWhiteSpace(task.TaskId) || string.IsNullOrWhiteSpace(task.Version) ||
                task.Title is null || index.ContainsKey(task.TaskId))
                throw new JournalException("reconciliation_snapshot_invalid");
            index.Add(task.TaskId, task);
        }
        return index;
    }

    private static Guid[] OperationIds(JournalEdit[] pending) => pending.Select(edit => edit.Change.OpId).ToArray();
}
