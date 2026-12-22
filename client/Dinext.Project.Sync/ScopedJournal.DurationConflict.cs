using System;
using Dinext.Project.Protocol;
using Microsoft.Data.Sqlite;

namespace Dinext.Project.Sync;

public sealed class DurationConflictResolution
{
    public Guid Id { get; }
    public Guid ScheduleRevisionId { get; }
    public string SourceRevision { get; }
    public string ExportId { get; }
    public string ArtifactSha256 { get; }
    public PlanCheckpoint CurrentCheckpoint { get; }
    public string CurrentSha256 { get; }
    public PlanCheckpoint? RecalculatedCheckpoint { get; }
    public string? RecalculatedSha256 { get; }
    public string? RecalculatedCommand { get; }

    public DurationConflictResolution(Guid id, Guid scheduleRevisionId, string sourceRevision, string exportId,
        string artifactSha256, PlanCheckpoint currentCheckpoint, string currentSha256, PlanCheckpoint? recalculatedCheckpoint = null,
        string? recalculatedSha256 = null, string? recalculatedCommand = null)
    {
        Id = JournalValue.Required(id, nameof(id));
        ScheduleRevisionId = JournalValue.Required(scheduleRevisionId, nameof(scheduleRevisionId));
        SourceRevision = sourceRevision;
        ExportId = exportId;
        ArtifactSha256 = artifactSha256;
        CurrentCheckpoint = currentCheckpoint ?? throw new ArgumentNullException(nameof(currentCheckpoint));
        CurrentSha256 = currentSha256;
        RecalculatedCheckpoint = recalculatedCheckpoint;
        RecalculatedSha256 = recalculatedSha256;
        RecalculatedCommand = recalculatedCommand;
    }
}

public sealed partial class ScopedJournal
{
    public void StageDurationConflictResolution(Guid rejectedBatchId, DurationConflictResolution resolution)
    {
        RequireSha256(resolution.CurrentSha256);
        RequireSha256(resolution.SourceRevision);
        RequireSha256(resolution.ExportId);
        RequireSha256(resolution.ArtifactSha256);
        Write((connection, transaction) =>
        {
            var pending = RequireDurationChange(connection, transaction, rejectedBatchId);
            if (pending.Resolution is { } existing && Pack(existing) == Pack(resolution))
                return true;
            if (pending.State != DurationChangeState.Submitted || pending.ConflictCode is null ||
                pending.Receipt is not null || pending.Resolution is not null || pending.RequestJson is null ||
                ReadDurationChange(connection, transaction, resolution.Id) is not null ||
                resolution.CurrentCheckpoint.Id == pending.OriginalCheckpoint.Id ||
                resolution.CurrentSha256 == pending.OriginalSha256 ||
                !ReadPlan(connection, transaction).Checkpoint.Matches(pending.OriginalCheckpoint))
                throw new JournalException("duration_conflict_changed");
            VerifyRecalculatedDuration(pending, resolution);
            Execute(connection, transaction, """
                UPDATE duration_changes SET resolution_json = $resolution WHERE scope = $scope AND batch_id = $id
                """, ("$id", Id(rejectedBatchId)), ("$resolution", Pack(resolution)));
            return true;
        });
    }

    public void ResetDurationConflictResolution(Guid rejectedBatchId, Guid resolutionId, PlanCheckpoint original) =>
        Write((connection, transaction) =>
        {
            var pending = RequireDurationChange(connection, transaction, rejectedBatchId);
            if (pending.State != DurationChangeState.Submitted || pending.ConflictCode is null ||
                pending.Resolution?.Id != resolutionId || !pending.OriginalCheckpoint.Matches(original) ||
                !ReadPlan(connection, transaction).Checkpoint.Matches(original))
                throw new JournalException("duration_conflict_changed");
            return Execute(connection, transaction, """
                UPDATE duration_changes SET resolution_json = NULL WHERE scope = $scope AND batch_id = $id
                """, ("$id", Id(rejectedBatchId)));
        });

    private void VerifyRecalculatedDuration(DurationChange pending, DurationConflictResolution resolution)
    {
        if (resolution.RecalculatedCommand is null)
        {
            if (resolution.RecalculatedCheckpoint is not null || resolution.RecalculatedSha256 is not null)
                throw new JournalException("duration_candidate_missing");
            return;
        }
        if (resolution.RecalculatedCheckpoint is not { } candidate || resolution.RecalculatedSha256 is not { } digest)
            throw new JournalException("duration_candidate_missing");
        RequireSha256(digest);
        var original = ExchangeClient.ReadDurationIntent(Scope.ProjectId, ManagedPlanId, pending.BatchId, pending.RequestJson!);
        var command = ExchangeClient.ReadDurationIntent(Scope.ProjectId, ManagedPlanId, resolution.Id, resolution.RecalculatedCommand);
        if (candidate.Id == resolution.CurrentCheckpoint.Id || candidate.Fingerprint == resolution.CurrentCheckpoint.Fingerprint ||
            digest == resolution.CurrentSha256 || command.UserId != Scope.User || command.SiteId != Scope.Site ||
            command.TaskId != original.TaskId || command.DurationMinutes != original.DurationMinutes ||
            command.BaseRevision != resolution.SourceRevision || command.ScheduleRevisionId != resolution.ScheduleRevisionId)
            throw new JournalException("duration_conflict_changed");
    }

    public void CompleteDurationConflictResolution(Guid rejectedBatchId, Guid resolutionId, PlanCheckpoint observed) =>
        Write((connection, transaction) =>
        {
            var pending = RequireDurationChange(connection, transaction, rejectedBatchId);
            var resolution = pending.Resolution;
            if (resolution?.Id != resolutionId || !resolution.CurrentCheckpoint.Matches(observed))
                throw new JournalException("checkpoint_mismatch");
            if (pending.State == DurationChangeState.Discarded)
                return true;
            if (pending.State != DurationChangeState.Submitted || pending.ConflictCode is null)
                throw new JournalException("duration_conflict_changed");
            CommitStructuralCheckpoint(connection, transaction, pending.OriginalCheckpoint, observed);
            SetDurationState(connection, transaction, rejectedBatchId, DurationChangeState.Discarded);
            if (resolution.RecalculatedCommand is not null)
                InsertRecalculatedDuration(connection, transaction, resolution);
            return true;
        });

    private void InsertRecalculatedDuration(SqliteConnection connection, SqliteTransaction transaction,
        DurationConflictResolution resolution) =>
        Execute(connection, transaction, """
            INSERT INTO duration_changes (scope, batch_id, state, original_checkpoint, original_sha256,
                candidate_checkpoint, candidate_sha256, request_json)
            VALUES ($scope, $id, $state, $current, $current_hash, $candidate, $candidate_hash, $request)
            """, ("$id", Id(resolution.Id)), ("$state", DurationChangeState.CandidateSaved),
            ("$current", Pack(resolution.CurrentCheckpoint)), ("$current_hash", resolution.CurrentSha256),
            ("$candidate", Pack(resolution.RecalculatedCheckpoint)), ("$candidate_hash", resolution.RecalculatedSha256),
            ("$request", resolution.RecalculatedCommand));

    private const string DurationConflictMigration = """
        ALTER TABLE duration_changes ADD COLUMN resolution_json TEXT;
        PRAGMA user_version = 13;
        """;
}
