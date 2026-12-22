using System.Text.Json;
using Dinext.Project.Protocol;
using Xunit;

namespace Dinext.Project.Sync.Tests;

public sealed partial class ManagedTitleDocumentSessionTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-04T10:00:00Z");
    private readonly string _directory = Directory.CreateTempSubdirectory("dinext-managed-document-").FullName;
    private readonly ManagedPlanSnapshot _snapshot = new()
    {
        PlanId = Guid.NewGuid(), SiteId = "test.dinext", UserId = "manager", CanWriteProject = true,
        EditableTaskIds = ["T1", "T2"], ServerTime = Now, ValidFrom = Now, ValidUntil = Now.AddHours(1),
        Snapshot = new ProjectSnapshot
        {
            ProjectId = "P1", SchemaVersion = 1, Revision = "revision-1",
            Tasks =
            [
                new() { TaskId = "T1", Title = "Original", Version = "task-version" },
                new() { TaskId = "T2", Title = "Another task", Version = "other-task-version" },
            ],
        },
        EffectiveProfile = new EffectiveProfile
        {
            ProjectId = "P1", ProfileId = "operations", ProfileVersion = 1, TemplateVersion = 1,
            ProfileHash = new string('a', 64), RulesVersion = new string('b', 64),
            Profile = new ProfileDefinition
            {
                SchemaVersion = 1, Template = new() { Id = "managed-plan", Version = 1 },
                Mappings =
                [
                    new()
                    {
                        Key = "task.caption", Source = new() { Doctype = "Task", Field = "subject" },
                        Target = new() { Entity = "Task", Field = "pjTaskText7" }, Direction = "both",
                    },
                ],
            },
        },
    };

    private ScopedJournal Journal => new(Path.Combine(_directory, "journal.sqlite"), ManagedTitleWorkflow.ScopeFor(_snapshot));

    [Fact]
    public void CapturedTitlesAreUnaffectedByLaterNativeChanges()
    {
        var document = NewDocument();
        var captured = document.Capture();
        document.Rename("T1", "Revised");

        Assert.Equal("Original", captured.Titles["T1"]);
        Assert.Equal("Revised", document.Capture().Titles["T1"]);
    }

    [Fact]
    public void NativeTitleAndTypeAreJournaledWithoutEditingTheProjectAgain()
    {
        var document = NewTaskTypeDocument();
        var (session, workflow) = Open(document);
        document.Rename("T1", "Revised");
        document.SetTaskType("T1", "work-restricted");
        document.BeforeRename = () => throw new InvalidOperationException("Project already applied the title.");
        document.BeforeTypeChange = () => throw new InvalidOperationException("Project already applied the type.");

        Assert.True(session.TryRecordNativeTaskEdits());
        Assert.Equal(EditState.Applied, Assert.Single(Journal.ReadEdits()).State);
        Assert.Null(workflow.FreezeNextSaved(Guid.NewGuid()));
        session.Save();

        Assert.Equal("Revised", document.Reopen().Title);
        Assert.Equal("work-restricted", document.Reopen().Capture().TaskTypes!["T1"]);
        Assert.NotNull(workflow.FreezeNextSaved(Guid.NewGuid()));
    }

    [Fact]
    public void MixedNativeTitleAndScheduleChangesLeaveTheJournalAndFileUntouched()
    {
        var document = NewDocument();
        var (session, _) = Open(document);
        document.Rename("T1", "Revised");
        document.Structure = "unapproved schedule";

        Assert.False(session.TryRecordNativeTaskEdits());
        Assert.Empty(Journal.ReadEdits());
        Assert.Equal("Original", document.Reopen().Title);
    }

    [Fact]
    public void UnauthorizedNativeTitleLeavesTheJournalAndFileUntouched()
    {
        _snapshot.EditableTaskIds = ["T2"];
        var document = NewDocument();
        var (session, _) = Open(document);
        document.Rename("T1", "Revised");

        AssertCode("offline_edit_forbidden", () => session.TryRecordNativeTaskEdits());
        Assert.Empty(Journal.ReadEdits());
        Assert.Equal("Original", document.Reopen().Title);
    }

    [Fact]
    public void ColdSessionUsesTheIndependentlyReadSavedStateForANativeTitle()
    {
        var document = NewDocument();
        Open(document);
        document.Rename("T1", "Cold native edit");
        var journal = Journal;
        var clock = new VerifiedServerClock();
        clock.SetServerTime(_snapshot.ServerTime);
        var workflow = new ManagedTitleWorkflow(journal, _snapshot, clock);

        AssertCode("checkpoint_mismatch", () => new ManagedTitleDocumentSession(journal, workflow, document,
            document.PersistedCheckpoint, verifiedSavedState: document.Capture()));
        var recovered = new ManagedTitleDocumentSession(journal, workflow, document, document.PersistedCheckpoint,
            verifiedSavedState: document.Reopen().Capture());
        workflow.AcceptSnapshot();

        Assert.True(recovered.TryRecordNativeTaskEdits());
        recovered.Save();
        Assert.Equal("Cold native edit", document.Reopen().Title);
    }

    [Theory]
    [InlineData(false, "Revised", "offline_edit_forbidden")]
    [InlineData(true, "", "invalid_title")]
    public void RejectedTitleNeverReachesNativeMutation(bool projectWriteGrant, string title, string code)
    {
        _snapshot.CanWriteProject = projectWriteGrant;
        if (!projectWriteGrant)
            _snapshot.EditableTaskIds = [];
        var document = NewDocument();
        var (session, _) = Open(document);

        AssertCode(code, () => session.Rename("T1", title));

        Assert.Equal("Original", document.Title);
        Assert.Empty(Journal.ReadEdits());
    }

    [Fact]
    public void TwoRenamesArePreparedBeforeNativeWritesAndBecomeSavedTogether()
    {
        var document = NewDocument();
        var (session, workflow) = Open(document);
        document.BeforeRename = () => Assert.Equal(EditState.Prepared, Journal.ReadEdits().Last().State);
        session.Rename("T1", "First");
        session.Rename("T1", "Final");
        var operations = Journal.ReadEdits().Select(edit => edit.Change.OpId).ToArray();
        document.BeforeSave = () => AssertCode("edit_not_saved", () => workflow.FreezeSaved(Guid.NewGuid(), operations));

        var saved = session.Save();

        Assert.Equal(saved.Id, document.PersistedCheckpoint.Id);
        Assert.Equal("Final", document.Reopen().Title);
        Assert.Collection(Journal.ReadEdits(),
            first => Assert.Equal(EditState.Saved, first.State),
            second => Assert.Equal(EditState.Saved, second.State));
        var batch = workflow.FreezeSaved(Guid.NewGuid(), operations);
        using var request = JsonDocument.Parse(batch.RequestJson);
        var operation = Assert.Single(request.RootElement.GetProperty("operations").EnumerateArray());
        Assert.Equal("Final", operation.GetProperty("title").GetString());
    }

    [Fact]
    public void ManagedTaskTypeAndTitleUseOneSavedTaskVersion()
    {
        var document = NewTaskTypeDocument();
        var (session, workflow) = Open(document);
        document.BeforeTypeChange = () =>
        {
            var prepared = Assert.Single(Journal.ReadEdits());
            Assert.Equal(EditState.Prepared, prepared.State);
            Assert.Equal(new[] { "task.title", "task.type" }, prepared.Change.Fields.Select(field => field.FieldKey));
        };

        session.SetTaskType("T1", "work-restricted", "Revised");
        session.Save();

        var reopened = document.Reopen();
        Assert.Equal("work-restricted", reopened.Capture().TaskTypes!["T1"]);
        Assert.Equal("Revised", reopened.Title);
        var batch = workflow.FreezeNextSaved(Guid.NewGuid())!;
        using var request = JsonDocument.Parse(batch.RequestJson);
        var operation = Assert.Single(request.RootElement.GetProperty("operations").EnumerateArray());
        Assert.Equal("task-version", operation.GetProperty("expectedVersion").GetString());
        Assert.Equal("Revised", operation.GetProperty("title").GetString());
        Assert.Equal("work-restricted", operation.GetProperty("typeId").GetString());
    }

    [Fact]
    public void TypeGrantIsIndependentAndClearIsARealPatch()
    {
        var document = NewTaskTypeDocument();
        _snapshot.EditableTaskIds = ["T2"];
        var (session, workflow) = Open(document);

        AssertCode("offline_edit_forbidden", () => session.SetTaskType("T2", "work-restricted"));
        AssertCode("offline_edit_forbidden", () => session.SetTaskType("T1", null, "Revised"));
        AssertCode("type_id_invalid", () => session.SetTaskType("T1", "Restricted"));
        Assert.Empty(Journal.ReadEdits());
        Assert.Equal("work-allowed", document.Capture().TaskTypes!["T1"]);

        session.SetTaskType("T1", null);
        session.Save();
        var batch = workflow.FreezeNextSaved(Guid.NewGuid())!;
        using var request = JsonDocument.Parse(batch.RequestJson);
        var operation = Assert.Single(request.RootElement.GetProperty("operations").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, operation.GetProperty("typeId").ValueKind);
        Assert.False(operation.TryGetProperty("title", out _));
        Assert.Null(document.Reopen().Capture().TaskTypes!["T1"]);
    }

    [Fact]
    public void TypeChangeChecksTheFinalTitleAndLaterTitlesUseTheLocalType()
    {
        var document = NewTaskTypeDocument();
        _snapshot.EffectiveProfile.Profile.Rules =
        [
            new() { Id = "title-domain", Field = "task.caption", Operator = "oneOf", Version = 1,
                Severity = "block", Parameters = JsonSerializer.SerializeToElement(new { values = new[] { "Original", "Revised" } }) },
            new() { Id = "type-domain", Field = "task.workType", Operator = "oneOf", Version = 1,
                Severity = "block", Parameters = JsonSerializer.SerializeToElement(new { values = new[] { "Allowed", "Restricted" } }) },
        ];
        var (session, workflow) = Open(document);

        AssertCode("value_not_allowed", () => session.SetTaskType("T1", "work-restricted", "Forbidden"));
        Assert.Empty(Journal.ReadEdits());
        session.SetTaskType("T1", "work-restricted");
        session.Rename("T1", "Revised");
        session.Save();
        Assert.NotNull(workflow.FreezeNextSaved(Guid.NewGuid()));
    }

    [Fact]
    public void CompoundEditChecksTypeAndTitleTogether()
    {
        var document = NewTaskTypeDocument();
        _snapshot.EffectiveProfile.Profile.Rules =
        [
            new() { Id = "type-required", Field = "task.workType", Operator = "requiredWhen", Version = 1,
                Severity = "block", Parameters = JsonSerializer.SerializeToElement(new { field = "task.caption", equals = "Revised" }) },
        ];
        var (session, _) = Open(document);
        session.SetTaskType("T1", null);

        AssertCode("required", () => session.Rename("T1", "Revised"));
        Assert.Equal("Original", document.Title);
        Assert.Single(Journal.ReadEdits());

        session.SetTaskType("T1", "work-restricted", "Revised");
        session.Save();
        Assert.Equal("Revised", document.Reopen().Title);
        Assert.Equal("work-restricted", document.Reopen().Capture().TaskTypes!["T1"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TypeActivationRecoversFromTheCheckpointFormatThatReachedDisk(bool newCheckpointSaved)
    {
        var document = NewTaskTypeDocument();
        var typeValues = document.TaskTypes;
        var newFingerprint = document.Capture().Fingerprint;
        document.TaskTypes = null;
        var original = document.SaveCheckpoint(new PlanCheckpoint(Guid.NewGuid(), document.Capture().Fingerprint));
        var journal = Journal;
        var (_, workflow) = Open(document, journal: journal, enableTaskType: false);
        var pending = workflow.BeginTaskTypeActivation(Guid.NewGuid(), original, newFingerprint)!;
        if (newCheckpointSaved)
        {
            document.TaskTypes = typeValues;
            document.SaveCheckpoint(pending);
        }

        var reopened = document.Reopen();
        var (session, _) = Open(reopened, journal: journal, enableTaskType: newCheckpointSaved);
        Assert.Equal(newCheckpointSaved ? RecoveryResult.SaveCompleted : RecoveryResult.Unchanged, session.Recovery);
        Assert.Equal(newCheckpointSaved ? pending.Id : original.Id, session.Checkpoint.Id);
        Assert.Empty(journal.ReadEdits());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TypeActivationOnlyPromotesStillAuthorizedOfflineCredentials(bool revokeBeforeRecovery)
    {
        var document = NewTaskTypeDocument();
        var newFingerprint = document.Capture().Fingerprint;
        document.TaskTypes = null;
        var original = document.SaveCheckpoint(new PlanCheckpoint(Guid.NewGuid(), document.Capture().Fingerprint));
        var journal = Journal;
        var (_, legacy) = Open(document, journal: journal, enableTaskType: false);
        var pending = legacy.BeginTaskTypeActivation(Guid.NewGuid(), original, newFingerprint)!;
        var clock = new VerifiedServerClock();
        clock.SetServerTime(_snapshot.ServerTime);
        var typed = new ManagedTitleWorkflow(journal, _snapshot, clock, enableTaskType: true);
        var generation = journal.ReadManagedAuthorityGeneration(legacy.Policy, _snapshot.ServerTime, clock);
        AssertCode("snapshot_changed", () =>
            journal.VerifyOfflineManagedAuthority(typed.Policy, _snapshot.ServerTime, generation, clock));
        Assert.False(journal.RecoverTaskTypeActivation(original));
        if (revokeBeforeRecovery)
            journal.InvalidateSnapshot();

        Assert.True(journal.RecoverTaskTypeActivation(pending));
        Assert.Equal(RecoveryResult.Unchanged, journal.Recover(pending));
        if (revokeBeforeRecovery)
            AssertCode("snapshot_invalidated", () =>
                journal.VerifyOfflineManagedAuthority(typed.Policy, _snapshot.ServerTime, generation, clock));
        else
            journal.VerifyOfflineManagedAuthority(typed.Policy, _snapshot.ServerTime, generation, clock);
    }

    [Fact]
    public void OnlineRecoveryCompletesTheCheckpointWithoutPromotingSupersededAuthority()
    {
        var document = NewTaskTypeDocument();
        var typed = document.TaskTypes;
        var fingerprint = document.Capture().Fingerprint;
        document.TaskTypes = null;
        var original = document.SaveCheckpoint(new PlanCheckpoint(Guid.NewGuid(), document.Capture().Fingerprint));
        var journal = Journal;
        var (_, legacy) = Open(document, journal: journal, enableTaskType: false);
        var staged = legacy.BeginTaskTypeActivation(Guid.NewGuid(), original, fingerprint)!;
        document.TaskTypes = typed;
        document.SaveCheckpoint(staged);
        _snapshot.ServerTime = Now.AddMinutes(1);
        _snapshot.ValidFrom = _snapshot.ServerTime;
        _snapshot.TaskTypes!.EditableTaskIds = [];
        var clock = new VerifiedServerClock();
        clock.SetServerTime(_snapshot.ServerTime);
        var fresh = new ManagedTitleWorkflow(journal, _snapshot, clock, enableTaskType: true);

        var reopened = new ManagedTitleDocumentSession(journal, fresh, document.Reopen(), staged,
            promoteActivationAuthority: false);

        Assert.Equal(RecoveryResult.SaveCompleted, reopened.Recovery);
        Assert.DoesNotContain("task.type", journal.ReadSnapshot()!.EditableFields);
        fresh.AcceptSnapshot();
        AssertCode("offline_edit_forbidden", () => reopened.SetTaskType("T1", null));
    }

    [Fact]
    public void TypeActivationPreservesAQueuedLegacyEdit()
    {
        var document = NewTaskTypeDocument();
        var newFingerprint = document.Capture().Fingerprint;
        document.TaskTypes = null;
        document.SaveCheckpoint(new PlanCheckpoint(Guid.NewGuid(), document.Capture().Fingerprint));
        var (session, workflow) = Open(document, enableTaskType: false);
        session.Rename("T1", "Already queued");
        var saved = session.Save();
        var batch = workflow.FreezeNextSaved(Guid.NewGuid());

        Assert.Null(workflow.BeginTaskTypeActivation(Guid.NewGuid(), saved, newFingerprint));
        Assert.Equal(batch!.BatchId, Journal.ReadOpenBatch()?.BatchId);
    }

    [Fact]
    public void CompoundTypeEditCanBeUndoneAndRedoneAsOneSavedMutation()
    {
        var document = NewTaskTypeDocument();
        var (session, workflow) = Open(document);
        session.SetTaskType("T1", "work-restricted", "Revised");
        session.Save();

        Assert.Equal(1, session.UndoSavedTitles());
        Assert.Equal("work-allowed", document.Reopen().Capture().TaskTypes!["T1"]);
        Assert.Equal("Original", document.Reopen().Title);
        Assert.Null(workflow.FreezeNextSaved(Guid.NewGuid()));
        Assert.Equal(1, session.RedoSavedTitles());
        Assert.Equal("work-restricted", document.Reopen().Capture().TaskTypes!["T1"]);
        Assert.Equal("Revised", document.Reopen().Title);
        Assert.NotNull(workflow.FreezeNextSaved(Guid.NewGuid()));
    }

    [Theory]
    [InlineData(TitleConflictResolution.KeepLocal, null, "work-restricted")]
    [InlineData(TitleConflictResolution.UseServer, null, null)]
    [InlineData(TitleConflictResolution.UseCorrected, "work-allowed", "work-allowed")]
    public void ResolvesLocalTypeAgainstNewServerValue(TitleConflictResolution resolution, string? corrected, string? expected)
    {
        var document = NewTaskTypeDocument();
        _snapshot.EditableTaskIds = ["T2"];
        var journal = Journal;
        var (session, workflow) = Open(document, journal: journal);
        session.SetTaskType("T1", "work-restricted");
        session.Save();
        var rejected = workflow.FreezeNextSaved(Guid.NewGuid())!;
        journal.RecordConflict(rejected.BatchId, "stale_revision");
        _snapshot.TaskTypes!.Values = new Dictionary<string, string?> { ["T1"] = null, ["T2"] = null };
        var fresh = Refresh(journal);
        var preview = session.PreviewConflict(fresh, rejected.BatchId);
        var entry = Assert.Single(preview.Entries);
        Assert.False(entry.HasTitle);
        var types = Assert.IsType<ManagedTaskTypeConflictValues>(entry.TaskType);
        Assert.Equal(("work-allowed", "work-restricted", null), (types.BaseTypeId, types.LocalTypeId, types.ServerTypeId));

        var replacement = session.ResolveConflict(fresh, preview, [new("T1", TitleConflictResolution.UseServer,
            taskType: new ManagedTaskTypeConflictChoice(resolution, corrected))]);

        Assert.Equal(expected, document.Reopen().Capture().TaskTypes!["T1"]);
        Assert.Equal("Original", document.Reopen().Title);
        Assert.Equal(EditState.Retired, journal.ReadEdits()[0].State);
        if (resolution == TitleConflictResolution.UseServer)
        {
            Assert.Null(replacement);
        }
        else
        {
            using var request = JsonDocument.Parse(Assert.IsType<FrozenBatch>(replacement).RequestJson);
            var operation = Assert.Single(request.RootElement.GetProperty("operations").EnumerateArray());
            Assert.Equal(expected, operation.GetProperty("typeId").GetString());
            Assert.False(operation.TryGetProperty("title", out _));
        }
    }

    [Fact]
    public void ATitleConflictDoesNotChangeTheTypeWithoutAnAuthorizedTypeChoice()
    {
        var document = NewTaskTypeDocument();
        _snapshot.TaskTypes!.EditableTaskIds = [];
        var (journal, session, rejected) = RejectTitle(document);
        _snapshot.TaskTypes.Values = new Dictionary<string, string?> { ["T1"] = "work-restricted", ["T2"] = null };
        var fresh = Refresh(journal);
        var preview = session.PreviewConflict(fresh, rejected.BatchId);
        Assert.Null(Assert.Single(preview.Entries).TaskType);

        var replacement = session.ResolveConflict(fresh, preview, [new("T1", TitleConflictResolution.KeepLocal)]);

        Assert.Equal("work-allowed", document.Reopen().Capture().TaskTypes!["T1"]);
        using var request = JsonDocument.Parse(Assert.IsType<FrozenBatch>(replacement).RequestJson);
        Assert.False(request.RootElement.GetProperty("operations")[0].TryGetProperty("typeId", out _));
    }

    [Fact]
    public void ATitleRuleCannotUseAServerTypeThatDiffersFromTheNativeType()
    {
        var document = NewTaskTypeDocument();
        _snapshot.TaskTypes!.Values = new Dictionary<string, string?> { ["T1"] = "work-restricted", ["T2"] = null };
        _snapshot.EffectiveProfile.Profile.Rules =
        [
            new() { Id = "type-domain", Field = "task.workType", Operator = "oneOf", Version = 1,
                Severity = "block", Parameters = JsonSerializer.SerializeToElement(new { values = new[] { "Restricted" } }) },
        ];
        var (session, _) = Open(document);

        AssertCode("task_type_baseline_mismatch", () => session.Rename("T1", "Revised"));
        Assert.Equal("Original", document.Title);
        Assert.Empty(Journal.ReadEdits());
    }

    [Fact]
    [Trait("CaseId", "U02")]
    public void InvalidMiddleRowRejectsTheRangeBeforeAnyNativeOrJournalWrite()
    {
        var document = NewRangeDocument();
        _snapshot.EffectiveProfile.Profile.Rules =
        [
            new() { Id = "allowed-title", Field = "task.caption", Operator = "oneOf", Version = 1,
                Severity = "block", Parameters = JsonSerializer.SerializeToElement(new { values = new[] { "A", "B", "C" } }) },
        ];
        var (session, _) = Open(document);
        var before = document.Capture().Fingerprint;
        document.BeforeRename = () => throw new InvalidOperationException("A rejected range reached the native model.");

        var error = Assert.Throws<JournalException>(() => session.RenameMany(
            [new("T1", "A"), new("T2", "Forbidden"), new("T3", "C")]));

        Assert.Equal("value_not_allowed", error.Code);
        Assert.Equal(2, error.Row);
        Assert.Equal(before, document.Capture().Fingerprint);
        Assert.Empty(Journal.ReadEdits());
    }

    [Fact]
    [Trait("CaseId", "U02")]
    public void InvalidTypeInTheMiddlePreventsEveryNativeEdit()
    {
        var document = NewTaskTypeRangeDocument();
        var (session, _) = Open(document);
        var before = document.Capture().Fingerprint;
        document.BeforeRename = () => throw new InvalidOperationException("A rejected range reached the native model.");
        document.BeforeTypeChange = document.BeforeRename;

        var error = Assert.Throws<JournalException>(() => session.EditTasks(
        [
            new("T1", "work-restricted", "First"),
            new("T2", "outside-catalog", null),
            new("T3", "Third"),
        ]));

        Assert.Equal("type_id_invalid", error.Code);
        Assert.Equal(2, error.Row);
        Assert.Equal(before, document.Capture().Fingerprint);
        Assert.Empty(Journal.ReadEdits());
    }

    [Fact]
    [Trait("CaseId", "U02")]
    public void MixedRangeStagesAllChangesBeforeWritingAndSavesOneCheckpoint()
    {
        var document = NewTaskTypeRangeDocument();
        var (session, workflow) = Open(document);
        document.BeforeTypeChange = () =>
        {
            var edits = Journal.ReadEdits();
            Assert.Equal(3, edits.Count);
            Assert.Equal(EditState.Prepared, edits.Last().State);
        };
        Assert.Equal(3, session.EditTasks(
        [
            new("T1", "work-restricted", "First"),
            new("T2", null, null),
            new("T3", "Third"),
        ]));
        var checkpoint = session.Save();
        var reopened = document.Reopen().Capture();
        Assert.Equal("work-restricted", reopened.TaskTypes!["T1"]);
        Assert.Equal("First", reopened.Titles["T1"]);
        Assert.Null(reopened.TaskTypes["T2"]);
        Assert.Equal("Another task", reopened.Titles["T2"]);
        Assert.Equal("Third", reopened.Titles["T3"]);
        Assert.Equal(checkpoint.Id, document.PersistedCheckpoint.Id);

        var batch = workflow.FreezeNextSaved(Guid.NewGuid())!;
        using var request = JsonDocument.Parse(batch.RequestJson);
        var operations = request.RootElement.GetProperty("operations").EnumerateArray()
            .ToDictionary(item => item.GetProperty("taskId").GetString()!);
        Assert.Equal("work-restricted", operations["T1"].GetProperty("typeId").GetString());
        Assert.Equal(JsonValueKind.Null, operations["T2"].GetProperty("typeId").ValueKind);
        Assert.False(operations["T3"].TryGetProperty("typeId", out _));
    }

    [Fact]
    [Trait("CaseId", "U02")]
    public void AnExplicitClearCannotBeOmittedWhenTheServerTypeDiffers()
    {
        var document = NewTaskTypeDocument();
        _snapshot.TaskTypes!.Values = new Dictionary<string, string?> { ["T1"] = "work-allowed", ["T2"] = "work-restricted" };
        _snapshot.TaskTypes.EditableTaskIds = ["T2"];
        var (session, _) = Open(document);

        var error = Assert.Throws<JournalException>(() => session.EditTasks([new("T2", null, "Revised")]));

        Assert.Equal("task_type_baseline_mismatch", error.Code);
        Assert.Equal(1, error.Row);
        Assert.Equal("Another task", document.Capture().Titles["T2"]);
        Assert.Empty(Journal.ReadEdits());
    }

    [Fact]
    [Trait("CaseId", "U02")]
    public void AConfirmedMatchingTypeIsValidatedWithoutAddingAWriteToTheBatch()
    {
        var document = NewTaskTypeDocument();
        var (session, _) = Open(document);

        Assert.Equal(0, session.EditTasks([new("T1", "work-allowed", null)]));
        Assert.Empty(Journal.ReadEdits());
        Assert.Equal(1, session.EditTasks([new("T1", "work-allowed", "Revised")]));
        Assert.Equal("task.title", Assert.Single(Assert.Single(Journal.ReadEdits()).Change.Fields).FieldKey);
    }

    [Fact]
    [Trait("CaseId", "U02")]
    public void RangeStagesEveryIntentBeforeTheFirstWriteAndSavesOneCheckpoint()
    {
        var document = NewRangeDocument();
        var (session, workflow) = Open(document);
        var writes = 0;
        document.BeforeRename = () =>
        {
            var state = Journal.ReadEdits().Select(edit => edit.State);
            Assert.Equal(Enumerable.Repeat(EditState.Applied, writes).Concat(Enumerable.Repeat(EditState.Prepared, 3 - writes)), state);
            writes++;
        };

        Assert.Equal(3, session.RenameMany([new("T1", "A"), new("T2", "B"), new("T3", "C")]));
        var operations = Journal.ReadEdits().Select(edit => edit.Change.OpId).ToArray();
        AssertCode("edit_not_saved", () => workflow.FreezeSaved(Guid.NewGuid(), operations));
        var checkpoint = session.Save();

        Assert.Equal(checkpoint.Id, document.PersistedCheckpoint.Id);
        Assert.Equal(new[] { "A", "B", "C" }, document.Reopen().Capture().Titles.Values);
        var batch = workflow.FreezeSaved(Guid.NewGuid(), operations);
        using var request = JsonDocument.Parse(batch.RequestJson);
        Assert.Equal(3, request.RootElement.GetProperty("operations").GetArrayLength());
    }

    [Fact]
    public void InterruptedRangeCannotSaveAndDiscardsAsOneUnsavedDraftAfterReopen()
    {
        var document = NewRangeDocument();
        var (session, _) = Open(document);
        var writes = 0;
        document.BeforeRename = () =>
        {
            if (++writes == 2)
                throw new IOException("Native write interrupted.");
        };

        Assert.Throws<IOException>(() => session.RenameMany([new("T1", "A"), new("T2", "B"), new("T3", "C")]));
        AssertCode("recovery_required", () => session.Save());

        var reopened = document.Reopen();
        var (recovered, _) = Open(reopened);
        Assert.Equal(RecoveryResult.UnsavedDiscarded, recovered.Recovery);
        Assert.Equal(new[] { "Original", "Another task", "Third task" }, reopened.Capture().Titles.Values);
        Assert.All(Journal.ReadEdits(), edit => Assert.Equal(EditState.Discarded, edit.State));
    }

    [Fact]
    public void RevokedAuthorityStopsTheRangeBeforeTheNextNativeRow()
    {
        var document = NewRangeDocument();
        var (session, _) = Open(document);
        var writes = 0;
        document.BeforeRename = () =>
        {
            if (++writes == 1)
                Journal.InvalidateSnapshot();
        };

        AssertCode("snapshot_invalidated", () => session.RenameMany(
            [new("T1", "A"), new("T2", "B"), new("T3", "C")]));

        Assert.Equal(1, writes);
        Assert.Equal("Another task", document.Capture().Titles["T2"]);
        AssertCode("recovery_required", () => session.Save());
        Assert.Equal("Original", document.Reopen().Title);
    }

    [Fact]
    public void DuplicateRangeIdentityCannotChangeTheModelAndUnchangedTitlesCreateNoEdit()
    {
        var document = NewDocument();
        var (session, _) = Open(document);

        var error = Assert.Throws<JournalException>(() => session.RenameMany([new("T1", "Revised"), new("T1", "Original")]));

        Assert.Equal("duplicate_title_task", error.Code);
        Assert.Equal(2, error.Row);
        Assert.Equal("Original", document.Title);
        Assert.Empty(Journal.ReadEdits());

        Assert.Equal(1, session.RenameMany([new("T1", "Original"), new("T2", "Revised")]));
        Assert.Equal("T2", Assert.Single(Journal.ReadEdits()).Change.EntityId);
    }

    [Fact]
    public void MoreThanOneRequestOfSavedTitlesKeepsTheRemainingTaskForTheNextPublish()
    {
        var document = NewDocument();
        var extra = Enumerable.Range(3, 99).Select(index => new TaskValue
        {
            TaskId = $"T{index}", Title = $"Original {index}", Version = $"version-{index}",
        }).ToArray();
        _snapshot.Snapshot.Tasks = [.. _snapshot.Snapshot.Tasks, .. extra];
        _snapshot.EditableTaskIds = _snapshot.Snapshot.Tasks.Select(task => task.TaskId).ToArray();
        foreach (var task in extra)
            document.Rename(task.TaskId, task.Title);
        document.SaveCheckpoint(new PlanCheckpoint(Guid.NewGuid(), document.Capture().Fingerprint));
        var (session, workflow) = Open(document);
        var firstRange = _snapshot.Snapshot.Tasks.Take(100)
            .Select(task => new KeyValuePair<string, string>(task.TaskId, $"Revised {task.TaskId}")).ToArray();
        session.RenameMany(firstRange);
        session.Rename("T101", "Revised T101");
        session.Rename("T1", "Latest title");
        session.Save();

        var batch = Assert.IsType<FrozenBatch>(workflow.FreezeNextSaved(Guid.NewGuid()));

        using var request = JsonDocument.Parse(batch.RequestJson);
        var operations = request.RootElement.GetProperty("operations").EnumerateArray().ToArray();
        Assert.Equal(100, operations.Length);
        Assert.Equal("Latest title", operations.Single(operation => operation.GetProperty("taskId").GetString() == "T1")
            .GetProperty("title").GetString());
        Assert.Equal(101, batch.OperationIds.Count);
        Assert.Equal("T101", Assert.Single(Journal.ReadEdits(), edit => edit.State == EditState.Saved).Change.EntityId);
    }

    [Fact]
    public void UnexpectedNativeMutationStopsTheSessionBeforeAnySave()
    {
        var document = NewDocument();
        var (session, _) = Open(document);
        document.BeforeRename = () => document.Structure = "unplanned schedule change";

        AssertCode("checkpoint_mismatch", () => session.Rename("T1", "Proposed"));

        Assert.Equal(EditState.Prepared, Assert.Single(Journal.ReadEdits()).State);
        AssertCode("recovery_required", () => session.Save());
        Assert.Equal("Original", document.Reopen().Title);
    }

    [Fact]
    public void UnsanctionedChangeAfterRenameVetoesTheNativeSave()
    {
        var document = NewDocument();
        var (session, _) = Open(document);
        session.Rename("T1", "Proposed");
        document.Structure = "unplanned schedule change";

        AssertCode("checkpoint_mismatch", () => session.Save());

        Assert.Equal("Original", document.Reopen().Title);
        Assert.Equal(EditState.Applied, Assert.Single(Journal.ReadEdits()).State);
    }

    [Fact]
    public void FailedSaveDiscardsOnlyTheUnsavedEditWhenTheOldFileIsReopened()
    {
        var document = NewDocument();
        var (session, workflow) = Open(document);
        session.Rename("T1", "Saved");
        session.Save();
        var saved = Assert.Single(Journal.ReadEdits()).Change.OpId;
        var batch = workflow.FreezeSaved(Guid.NewGuid(), [saved]);
        session.Rename("T1", "Unsaved");
        document.BeforeSave = () => throw new IOException("simulated disk failure");

        Assert.Throws<IOException>(() => session.Save());

        var reopened = Open(document.Reopen()).Session;
        Assert.Equal(RecoveryResult.UnsavedDiscarded, reopened.Recovery);
        Assert.Equal(batch.RequestJson, Journal.ReadOpenBatch()?.RequestJson);
        Assert.Collection(Journal.ReadEdits(),
            first => Assert.Equal(EditState.Queued, first.State),
            second => Assert.Equal(EditState.Discarded, second.State));
    }

    [Fact]
    public void UnchangedDiskCheckpointCannotProveANativeSave()
    {
        var document = NewDocument();
        var (session, _) = Open(document);
        session.Rename("T1", "Proposed");
        document.CancelSave = true;

        AssertCode("checkpoint_mismatch", () => session.Save());

        Assert.Equal(EditState.Applied, Assert.Single(Journal.ReadEdits()).State);
        Assert.Equal(RecoveryResult.UnsavedDiscarded, Open(document.Reopen()).Session.Recovery);
    }

    [Fact]
    public void ReopeningAfterASaveInterruptionRecoversThePersistedEdit()
    {
        var document = NewDocument();
        var (session, _) = Open(document);
        session.Rename("T1", "Saved before interruption");
        document.AfterSave = () => throw new IOException("simulated interruption after writing the file");
        Assert.Throws<IOException>(() => session.Save());
        Assert.Equal(EditState.Applied, Assert.Single(Journal.ReadEdits()).State);

        var reopenedDocument = document.Reopen();
        var reopened = Open(reopenedDocument).Session;

        Assert.Equal(RecoveryResult.SaveCompleted, reopened.Recovery);
        Assert.Equal(reopenedDocument.PersistedCheckpoint.Id, reopened.Checkpoint.Id);
        Assert.Equal("Saved before interruption", reopenedDocument.Title);
        Assert.Equal(EditState.Saved, Assert.Single(Journal.ReadEdits()).State);
    }

    [Fact]
    public void StaleOrUnknownCheckpointDoesNotReinitializeTheJournal()
    {
        var document = NewDocument();
        var (session, _) = Open(document);
        session.Rename("T1", "Saved");
        session.Save();

        AssertCode("reconciliation_required", () => Open(document, new PlanCheckpoint(Guid.NewGuid(), document.Capture().Fingerprint)));

        Assert.Equal(EditState.Saved, Assert.Single(Journal.ReadEdits()).State);
        Assert.Equal(RecoveryResult.Unchanged, Open(document.Reopen()).Session.Recovery);
    }

    [Fact]
    public void LiveChangesCannotEstablishAFirstCheckpoint()
    {
        var document = NewDocument();
        document.Structure = "unpersisted schedule";

        AssertCode("checkpoint_mismatch", () => Open(document));
        Assert.False(Journal.IsInitialized);
        var cleanDocument = NewDocument();
        Assert.Equal(cleanDocument.PersistedCheckpoint.Id, Open(cleanDocument).Session.Checkpoint.Id);
        Assert.True(Journal.IsInitialized);
    }

    [Theory]
    [InlineData(TitleConflictResolution.KeepLocal, null, "From Project")]
    [InlineData(TitleConflictResolution.UseCorrected, "Corrected title", "Corrected title")]
    [InlineData(TitleConflictResolution.UseServer, null, "From Dinext")]
    public void ResolvesTheFrozenValuesOnlyAfterTheNativeCheckpoint(
        TitleConflictResolution resolution, string? correctedTitle, string expectedTitle)
    {
        var document = NewDocument();
        var (journal, session, rejected) = RejectTitle(document, saveUnrelated: true);
        var other = Journal.ReadEdits().Single(edit => edit.Change.EntityId == "T2").Change.OpId;
        var fresh = Refresh(journal);
        var preview = session.PreviewConflict(fresh, rejected.BatchId);
        var task = Assert.Single(preview.Entries);
        Assert.Equal(("T1", "Original", "From Project", "From Dinext"),
            (task.TaskId, task.BaseTitle, task.LocalTitle, task.ServerTitle));
        Assert.Equal("revision-2", preview.ServerRevision);
        var priorCheckpoint = document.PersistedCheckpoint.Id;
        document.BeforeSave = () =>
        {
            Assert.Equal(rejected.BatchId, Journal.ReadOpenBatch()?.BatchId);
            Assert.Equal(EditState.Queued, Journal.ReadEdits().First().State);
        };

        var replacement = session.ResolveConflict(fresh, preview, [new("T1", resolution, correctedTitle)]);

        Assert.NotEqual(priorCheckpoint, document.PersistedCheckpoint.Id);
        Assert.Equal(document.PersistedCheckpoint.Id, session.Checkpoint.Id);
        Assert.Equal(expectedTitle, document.Reopen().Title);
        Assert.Equal("Unrelated edit", document.Reopen().Capture().Titles["T2"]);
        var edits = Journal.ReadEdits();
        Assert.All(edits.Take(2), edit =>
        {
            Assert.Equal(EditState.Retired, edit.State);
            Assert.Equal(rejected.BatchId, edit.BatchId);
        });
        Assert.Equal(rejected.RequestJson, Journal.ReadBatch(rejected.BatchId)?.RequestJson);
        Assert.Equal(BatchState.Conflict, Journal.ReadBatch(rejected.BatchId)?.State);
        Assert.Equal(other, edits[2].Change.OpId);
        Assert.Equal(EditState.Saved, edits[2].State);
        if (resolution == TitleConflictResolution.UseServer)
        {
            Assert.Null(replacement);
            Assert.Null(Journal.ReadOpenBatch());
            Assert.Equal(3, edits.Count);
            return;
        }
        var outgoing = Assert.IsType<FrozenBatch>(replacement);
        var opId = Assert.Single(outgoing.OperationIds);
        Assert.DoesNotContain(opId, rejected.OperationIds);
        Assert.NotEqual(rejected.BatchId, outgoing.BatchId);
        Assert.Equal(outgoing.RequestJson, Journal.ReadOpenBatch()?.RequestJson);
        using var request = JsonDocument.Parse(outgoing.RequestJson);
        Assert.Equal("revision-2", request.RootElement.GetProperty("baseRevision").GetString());
        var operation = request.RootElement.GetProperty("operations")[0];
        Assert.Equal(opId, operation.GetProperty("opId").GetGuid());
        Assert.Equal("task-version-2", operation.GetProperty("expectedVersion").GetString());
        Assert.Equal(expectedTitle, operation.GetProperty("title").GetString());
        Assert.Equal("\"From Dinext\"", Assert.Single(edits[3].Change.Fields).OriginalJson);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecoversAnInterruptedResolutionFromTheCheckpointOnDisk(bool saveReachedDisk)
    {
        var document = NewDocument();
        var (journal, session, rejected) = RejectTitle(document);
        var fresh = Refresh(journal);
        var preview = session.PreviewConflict(fresh, rejected.BatchId);
        void Interrupt() => throw new IOException("simulated interruption");
        if (saveReachedDisk)
            document.AfterSave = Interrupt;
        else
            document.BeforeSave = Interrupt;

        Assert.Throws<IOException>(() =>
            session.ResolveConflict(fresh, preview, [new("T1", TitleConflictResolution.UseCorrected, "Corrected title")]));
        Assert.Equal(rejected.BatchId, Journal.ReadOpenBatch()?.BatchId);
        Assert.All(Journal.ReadEdits(), edit => Assert.Equal(EditState.Queued, edit.State));

        var persisted = document.Reopen();
        var reopened = Open(persisted).Session;

        Assert.Equal(saveReachedDisk ? RecoveryResult.SaveCompleted : RecoveryResult.UnsavedDiscarded, reopened.Recovery);
        Assert.Equal(saveReachedDisk ? "Corrected title" : "From Project", persisted.Title);
        var open = Assert.IsType<FrozenBatch>(Journal.ReadOpenBatch());
        if (saveReachedDisk)
        {
            Assert.NotEqual(rejected.BatchId, open.BatchId);
            Assert.Equal(BatchState.Pending, open.State);
            Assert.Equal(EditState.Retired, Journal.ReadEdits().First().State);
        }
        else
        {
            Assert.Equal(rejected.BatchId, open.BatchId);
            Assert.All(Journal.ReadEdits(), edit => Assert.Equal(EditState.Queued, edit.State));
        }
    }

    [Fact]
    public void InvalidatedPreviewCannotMutateTheNativeFileOrRetireThePackage()
    {
        var document = NewDocument();
        var (journal, session, rejected) = RejectTitle(document);
        var fresh = Refresh(journal);
        var preview = session.PreviewConflict(fresh, rejected.BatchId);
        Journal.InvalidateSnapshot();

        Assert.Throws<JournalException>(() =>
            session.ResolveConflict(fresh, preview, [new("T1", TitleConflictResolution.UseServer)]));

        Assert.Equal("From Project", document.Title);
        Assert.Equal(rejected.BatchId, Journal.ReadOpenBatch()?.BatchId);
        Assert.All(Journal.ReadEdits(), edit => Assert.Equal(EditState.Queued, edit.State));
    }

    [Fact]
    public void RevocationDuringTheNativeSaveLeavesTheRejectedPackageOpenForReconciliation()
    {
        var document = NewDocument();
        var (journal, session, rejected) = RejectTitle(document);
        var fresh = Refresh(journal);
        var preview = session.PreviewConflict(fresh, rejected.BatchId);
        document.AfterSave = () => Journal.InvalidateSnapshot();

        AssertCode("snapshot_invalidated", () =>
            session.ResolveConflict(fresh, preview, [new("T1", TitleConflictResolution.UseServer)]));

        AssertCode("reconciliation_required", () => Open(document.Reopen()));
        Assert.Equal(rejected.BatchId, Journal.ReadOpenBatch()?.BatchId);
        Assert.All(Journal.ReadEdits(), edit => Assert.Equal(EditState.Queued, edit.State));
    }

    [Fact]
    public void KeepingAnUnchangedLocalTitleRequiresANewPersistedCheckpoint()
    {
        var document = NewDocument();
        var (journal, session, rejected) = RejectTitle(document);
        var fresh = Refresh(journal);
        var preview = session.PreviewConflict(fresh, rejected.BatchId);
        document.CancelSave = true;

        AssertCode("checkpoint_mismatch", () =>
            session.ResolveConflict(fresh, preview, [new("T1", TitleConflictResolution.KeepLocal)]));

        Assert.Equal(rejected.BatchId, Journal.ReadOpenBatch()?.BatchId);
        Assert.All(Journal.ReadEdits(), edit => Assert.Equal(EditState.Queued, edit.State));
        Assert.Equal(RecoveryResult.UnsavedDiscarded, Open(document.Reopen()).Session.Recovery);
    }

    [Fact]
    public void MixedChoicesRequireEveryTaskAndQueueOnlyTheLocalChoice()
    {
        var document = NewDocument();
        var journal = Journal;
        var (session, workflow) = Open(document, journal: journal);
        session.Rename("T1", "From Project");
        session.Rename("T2", "Other local");
        session.Save();
        var rejected = workflow.FreezeSaved(Guid.NewGuid(), journal.ReadEdits().Select(edit => edit.Change.OpId).ToArray());
        journal.RecordConflict(rejected.BatchId, "stale_revision");
        _snapshot.Snapshot.Tasks[1].Title = "Other server";
        var fresh = Refresh(journal);
        var preview = session.PreviewConflict(fresh, rejected.BatchId);

        AssertCode("invalid_conflict_choice", () =>
            session.ResolveConflict(fresh, preview, [new("T1", TitleConflictResolution.KeepLocal)]));
        Assert.Equal(rejected.BatchId, Journal.ReadOpenBatch()?.BatchId);
        Assert.Equal("Other local", document.Reopen().Capture().Titles["T2"]);

        var replacement = Assert.IsType<FrozenBatch>(session.ResolveConflict(fresh, preview,
            [new("T1", TitleConflictResolution.KeepLocal), new("T2", TitleConflictResolution.UseServer)]));

        var saved = document.Reopen().Capture().Titles;
        Assert.Equal("Other server", saved["T2"]);
        Assert.Equal("From Project", saved["T1"]);
        using var request = JsonDocument.Parse(replacement.RequestJson);
        var operation = Assert.Single(request.RootElement.GetProperty("operations").EnumerateArray());
        Assert.Equal("T1", operation.GetProperty("taskId").GetString());
        Assert.Equal("From Project", operation.GetProperty("title").GetString());
    }

    [Fact]
    public void RevokedTaskDoesNotAppearInConflictChoices()
    {
        var document = NewDocument();
        var (journal, session, rejected) = RejectTitle(document);
        _snapshot.EditableTaskIds = ["T2"];
        var fresh = Refresh(journal);

        AssertCode("offline_edit_forbidden", () => session.PreviewConflict(fresh, rejected.BatchId));

        Assert.Equal("From Project", document.Title);
        Assert.Equal(rejected.BatchId, Journal.ReadOpenBatch()?.BatchId);
    }

    [Theory]
    [InlineData(BatchState.Pending)]
    [InlineData(BatchState.ReceiptStored)]
    [InlineData(BatchState.Conflict)]
    public void BatchCannotBeResolvedWithoutADefinitiveStaleRejection(BatchState state)
    {
        var document = NewDocument();
        var (journal, session, pending) = RejectTitle(document, reject: false);
        if (state == BatchState.ReceiptStored)
            journal.RecordReceipt(pending.BatchId, JsonSerializer.Serialize(new { batchId = pending.BatchId }));
        else if (state == BatchState.Conflict)
            journal.RecordConflict(pending.BatchId, "receipt_payload_mismatch");
        var fresh = Refresh(journal);

        AssertCode("batch_resolution_forbidden", () => session.PreviewConflict(fresh, pending.BatchId));

        Assert.Equal(state, Journal.ReadOpenBatch()?.State);
    }

    [Theory]
    [InlineData(TitleConflictResolution.KeepLocal, "Later local title")]
    [InlineData(TitleConflictResolution.UseServer, "From Dinext")]
    public void ResolvesTheLatestSavedTitleOnTheRejectedTask(TitleConflictResolution resolution, string expectedTitle)
    {
        var document = NewDocument();
        var (journal, session, rejected) = RejectTitle(document, saveUnrelated: true);
        session.Rename("T1", "Later local title");
        session.Save();
        var fresh = Refresh(journal);

        var preview = session.PreviewConflict(fresh, rejected.BatchId);
        var task = Assert.Single(preview.Entries);
        Assert.Equal(("Original", "Later local title", "From Dinext"), (task.BaseTitle, task.LocalTitle, task.ServerTitle));
        document.BeforeSave = () =>
        {
            Assert.Equal(rejected.BatchId, Journal.ReadOpenBatch()?.BatchId);
            Assert.Equal(EditState.Saved, Journal.ReadEdits().Last().State);
        };

        var replacement = session.ResolveConflict(fresh, preview, [new("T1", resolution)]);

        Assert.Equal(expectedTitle, document.Reopen().Title);
        Assert.Equal(rejected.RequestJson, Journal.ReadBatch(rejected.BatchId)?.RequestJson);
        Assert.Equal(EditState.Saved, Journal.ReadEdits().Single(edit => edit.Change.EntityId == "T2").State);
        Assert.All(Journal.ReadEdits().Where(edit => edit.Change.EntityId == "T1").Take(3),
            edit => Assert.Equal(EditState.Retired, edit.State));
        if (resolution == TitleConflictResolution.UseServer)
        {
            Assert.Null(replacement);
            Assert.Null(Journal.ReadOpenBatch());
            return;
        }
        var outgoing = Assert.IsType<FrozenBatch>(replacement);
        using var request = JsonDocument.Parse(outgoing.RequestJson);
        var operation = Assert.Single(request.RootElement.GetProperty("operations").EnumerateArray());
        Assert.Equal(expectedTitle, operation.GetProperty("title").GetString());
        Assert.Equal("task-version-2", operation.GetProperty("expectedVersion").GetString());
    }

    [Fact]
    public void CancellingTheConflictSaveRetainsTheLaterSavedTitleAndItsEdit()
    {
        var document = NewDocument();
        var (journal, session, rejected) = RejectTitle(document);
        session.Rename("T1", "Later local title");
        session.Save();
        var fresh = Refresh(journal);
        var preview = session.PreviewConflict(fresh, rejected.BatchId);
        document.CancelSave = true;

        AssertCode("checkpoint_mismatch", () =>
            session.ResolveConflict(fresh, preview, [new("T1", TitleConflictResolution.UseServer)]));

        Assert.Equal(RecoveryResult.UnsavedDiscarded, Open(document.Reopen()).Session.Recovery);
        Assert.Equal(rejected.BatchId, Journal.ReadOpenBatch()?.BatchId);
        Assert.Equal("Later local title", document.Reopen().Title);
        Assert.Equal(EditState.Saved, Journal.ReadEdits().Last().State);
    }

    private (ScopedJournal Journal, ManagedTitleDocumentSession Session, FrozenBatch Batch) RejectTitle(
        TestDocument document, bool saveUnrelated = false, bool reject = true)
    {
        var journal = Journal;
        var (session, workflow) = Open(document, journal: journal);
        session.Rename("T1", "Intermediate");
        session.Rename("T1", "From Project");
        session.Save();
        var operations = journal.ReadEdits().Select(edit => edit.Change.OpId).ToArray();
        var batch = workflow.FreezeSaved(Guid.NewGuid(), operations);
        if (saveUnrelated)
        {
            session.Rename("T2", "Unrelated edit");
            session.Save();
        }
        if (reject)
            journal.RecordConflict(batch.BatchId, "stale_revision");
        return (journal, session, batch);
    }

    private ManagedTitleWorkflow Refresh(ScopedJournal journal)
    {
        _snapshot.ServerTime = Now.AddMinutes(1);
        _snapshot.ValidFrom = _snapshot.ServerTime;
        _snapshot.Snapshot.Revision = "revision-2";
        _snapshot.Snapshot.Tasks[0].Title = "From Dinext";
        _snapshot.Snapshot.Tasks[0].Version = "task-version-2";
        return Accept(journal);
    }

    private ManagedTitleWorkflow Accept(ScopedJournal journal)
    {
        var clock = new VerifiedServerClock();
        clock.SetServerTime(_snapshot.ServerTime);
        var workflow = new ManagedTitleWorkflow(journal, _snapshot, clock, enableTaskType: _snapshot.TaskTypes is not null);
        workflow.AcceptSnapshot();
        return workflow;
    }

    private TestDocument NewDocument() => TestDocument.Create(Path.Combine(_directory, "document.json"));

    private TestDocument NewTaskTypeDocument()
    {
        var document = NewDocument();
        _snapshot.EffectiveProfile.Profile.Mappings =
        [
            .. _snapshot.EffectiveProfile.Profile.Mappings,
            new() { Key = "task.workType", Source = new() { Doctype = "Task", Field = "type" },
                Target = new() { Entity = "Task", Field = "pjTaskText12" }, Direction = "both",
                Transform = JsonSerializer.SerializeToElement(new { id = "lookupByCode", version = 1, catalog = "catalog.workType" }) },
        ];
        const string entries = """[{"code":"Allowed","id":"work-allowed"},{"code":"Restricted","id":"work-restricted"}]""";
        _snapshot.EffectiveProfile.Catalogs = new Dictionary<string, CatalogSnapshot>
        {
            ["catalog.workType"] = new()
            {
                Version = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(entries))).ToLowerInvariant(),
                Entries = [new() { Id = "work-allowed", Code = "Allowed" }, new() { Id = "work-restricted", Code = "Restricted" }],
            },
        };
        document.TaskTypes = new() { ["T1"] = "work-allowed", ["T2"] = null };
        _snapshot.TaskTypes = new() { Catalog = "catalog.workType", Field = "pjTaskText12",
            Values = new Dictionary<string, string?>(document.TaskTypes), EditableTaskIds = ["T1"] };
        document.SaveCheckpoint(new PlanCheckpoint(Guid.NewGuid(), document.Capture().Fingerprint));
        return document;
    }

    private TestDocument NewTaskTypeRangeDocument()
    {
        var document = NewTaskTypeDocument();
        _snapshot.EditableTaskIds = ["T1", "T2", "T3"];
        _snapshot.Snapshot.Tasks =
            [.. _snapshot.Snapshot.Tasks, new() { TaskId = "T3", Title = "Third task", Version = "third-task-version" }];
        document.Rename("T3", "Third task");
        document.TaskTypes!["T2"] = "work-allowed";
        document.TaskTypes["T3"] = null;
        _snapshot.TaskTypes!.Values = new Dictionary<string, string?>(document.TaskTypes);
        _snapshot.TaskTypes.EditableTaskIds = ["T1", "T2", "T3"];
        document.SaveCheckpoint(new PlanCheckpoint(Guid.NewGuid(), document.Capture().Fingerprint));
        return document;
    }

    private TestDocument NewRangeDocument()
    {
        var document = NewDocument();
        _snapshot.EditableTaskIds = ["T1", "T2", "T3"];
        _snapshot.Snapshot.Tasks =
            [.. _snapshot.Snapshot.Tasks, new() { TaskId = "T3", Title = "Third task", Version = "third-task-version" }];
        document.Rename("T3", "Third task");
        document.SaveCheckpoint(new PlanCheckpoint(Guid.NewGuid(), document.Capture().Fingerprint));
        return document;
    }

    private (ManagedTitleDocumentSession Session, ManagedTitleWorkflow Workflow) Open(TestDocument document,
        PlanCheckpoint? checkpoint = null, ScopedJournal? journal = null, bool? enableTaskType = null)
    {
        journal ??= Journal;
        var clock = new VerifiedServerClock();
        clock.SetServerTime(_snapshot.ServerTime);
        var workflow = new ManagedTitleWorkflow(journal, _snapshot, clock, enableTaskType ?? _snapshot.TaskTypes is not null);
        var session = new ManagedTitleDocumentSession(journal, workflow, document, checkpoint ?? document.PersistedCheckpoint);
        workflow.AcceptSnapshot();
        return (session, workflow);
    }

    private static void AssertCode(string code, Action action) =>
        Assert.Equal(code, Assert.Throws<JournalException>(action).Code);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private sealed class TestDocument : IManagedTaskTypeDocument
    {
        private readonly string _path;
        private readonly Dictionary<string, string> _titles;

        public string Structure { get; set; }
        public string Title => _titles["T1"];
        public Action? BeforeRename { get; set; }
        public Action? BeforeTypeChange { get; set; }
        public Dictionary<string, string?>? TaskTypes { get; set; }
        public Action? BeforeSave { get; set; }
        public Action? AfterSave { get; set; }
        public bool CancelSave { get; set; }
        public PlanCheckpoint PersistedCheckpoint => ReadFile().Checkpoint;

        private TestDocument(string path, string structure, Dictionary<string, string> titles)
        {
            _path = path;
            Structure = structure;
            _titles = titles;
        }

        public static TestDocument Create(string path)
        {
            var document = new TestDocument(path, "baseline schedule", new() { ["T1"] = "Original", ["T2"] = "Another task" });
            document.SaveCheckpoint(new PlanCheckpoint(Guid.NewGuid(), document.Capture().Fingerprint));
            return document;
        }

        public ManagedTitleDocumentState Capture() => new(Structure, _titles, TaskTypes);

        public void Rename(string taskId, string title)
        {
            BeforeRename?.Invoke();
            _titles[taskId] = title;
        }

        public void SetTaskType(string taskId, string? typeId)
        {
            BeforeTypeChange?.Invoke();
            TaskTypes![taskId] = typeId;
        }

        public PlanCheckpoint SaveCheckpoint(PlanCheckpoint expected)
        {
            BeforeSave?.Invoke();
            if (!CancelSave)
                File.WriteAllText(_path, JsonSerializer.Serialize(new DocumentFile(expected, Structure, _titles, TaskTypes)));
            AfterSave?.Invoke();
            return PersistedCheckpoint;
        }

        public TestDocument Reopen()
        {
            var saved = ReadFile();
            var reordered = saved.Titles.Reverse().ToDictionary(entry => entry.Key, entry => entry.Value);
            return new TestDocument(_path, saved.Structure, reordered) { TaskTypes = saved.TaskTypes };
        }

        private DocumentFile ReadFile() => JsonSerializer.Deserialize<DocumentFile>(File.ReadAllText(_path))!;

        private sealed record DocumentFile(PlanCheckpoint Checkpoint, string Structure, Dictionary<string, string> Titles,
            Dictionary<string, string?>? TaskTypes);
    }
}
