using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Dinext.Project.Protocol;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class NativeAssignment
{
    public int UniqueId { get; set; }
    public int TaskUniqueId { get; set; }
    public int ResourceUniqueId { get; set; }
    public double Units { get; set; }
    public int WorkMinutes { get; set; }
    public int ActualWorkMinutes { get; set; }
}

public sealed class AssignmentCapacity
{
    public IReadOnlyList<AssignmentCapacityDay> Days { get; set; } = null!;
}

public sealed class AssignmentOptions
{
    public string TaskId { get; set; } = "";
    public int TaskUid { get; set; }
    public string Start { get; set; } = "";
    public string Finish { get; set; } = "";
    public Guid ScheduleRevisionId { get; set; }
    public string BaseRevision { get; set; } = "";
    public string ProfileHash { get; set; } = "";
    public IReadOnlyList<AssignmentChoice> Choices { get; set; } = null!;
}

public sealed class AssignmentChoice
{
    public int ResourceUid { get; set; }
    public string ResourceName { get; set; } = "";
    public string RoleId { get; set; } = "";
    public string? ResourceBinding { get; set; }
}

public sealed class AssignmentConflictPreview
{
    public Guid BatchId { get; set; }
    public string TaskId { get; set; } = "";
    public int TaskUid { get; set; }
    public int ResourceUid { get; set; }
    public Guid OriginalScheduleRevisionId { get; set; }
    public Guid CurrentScheduleRevisionId { get; set; }
    public string CurrentRevision { get; set; } = "";
    public int? OriginalWorkMinutes { get; set; }
    public int LocalWorkMinutes { get; set; }
    public SavedAssignment? CurrentAssignment { get; set; }
    public bool CanUseCurrent { get; set; }
    public bool CanUseLocal { get; set; }
}

public sealed class AssignmentCapacityDay
{
    public string Date { get; set; } = "";
    public double CapacityHours { get; set; }
    public double AssignedHours { get; set; }
    public double ExcessHours { get; set; }
}

public sealed partial class ExchangeClient
{
    public async Task<AssignmentOptions> GetManagedAssignmentOptionsAsync(ManagedPlanSnapshot plan, string taskId,
        CancellationToken token = default)
    {
        if (plan?.Snapshot is null)
            throw new ArgumentException("A managed plan is required.", nameof(plan));
        ValidateManagedSnapshot(plan, plan.Snapshot.ProjectId, plan.PlanId);
        if (!plan.CanWriteProject || !plan.EffectiveProfile.Profile.AllowAssignments)
            throw new ExchangeException(403, "assignment_command_disabled");
        if (!plan.Snapshot.Tasks.Any(task => task.TaskId == taskId))
            throw new ExchangeException(403, "assignment_task_mismatch");
        var query = "managed_assignment.assignment_options?project_id=" + Encode(plan.Snapshot.ProjectId) +
            "&plan_id=" + plan.PlanId.ToString("D") + "&task_id=" + Encode(taskId) +
            "&profile_id=" + Encode(plan.EffectiveProfile.ProfileId);
        var result = await SendAsync<AssignmentOptions>(HttpMethod.Get, query, null, token).ConfigureAwait(false);
        if (result.BaseRevision != plan.Snapshot.Revision || result.ProfileHash != plan.EffectiveProfile.ProfileHash)
            throw new ExchangeException(409, "assignment_options_changed");
        if (result.TaskId != taskId || !ValidAssignmentOption(result))
            throw new ExchangeException(502, "invalid_assignment_options");
        return result;
    }

    private static bool ValidAssignmentOptions(IReadOnlyList<AssignmentOptions> options, ManagedPlanSnapshot plan,
        HashSet<string> visibleTasks)
    {
        if (!plan.CanWriteProject || !plan.EffectiveProfile.Profile.AllowAssignments ||
            !ProfileDigest.IsMatch(plan.Snapshot.Revision))
            return false;
        var nativeIds = new HashSet<int>();
        var taskIds = new HashSet<string>(StringComparer.Ordinal);
        Guid? scheduleRevisionId = null;
        foreach (var option in options)
        {
            if (option is null || !visibleTasks.Contains(option.TaskId) ||
                !taskIds.Add(option.TaskId) || !nativeIds.Add(option.TaskUid) || !ValidAssignmentOption(option) ||
                option.Choices.Any(choice => choice.ResourceBinding is null) ||
                option.BaseRevision != plan.Snapshot.Revision || option.ProfileHash != plan.EffectiveProfile.ProfileHash ||
                (scheduleRevisionId is Guid prior && option.ScheduleRevisionId != prior))
                return false;
            scheduleRevisionId = option.ScheduleRevisionId;
        }
        return true;
    }

    private static bool ValidAssignmentOption(AssignmentOptions option) =>
        option.TaskUid > 0 && option.ScheduleRevisionId != Guid.Empty &&
        ReadAssignmentTime(option.Start, out var start) && ReadAssignmentTime(option.Finish, out var finish) &&
        start < finish && option.Choices is not null &&
        option.Choices.All(choice => choice is not null && choice.ResourceUid > 0 &&
            CatalogSnapshot.ValidValue(choice.ResourceName) && CatalogSnapshot.ValidValue(choice.RoleId) &&
            (choice.ResourceBinding is null || ProfileDigest.IsMatch(choice.ResourceBinding))) &&
        option.Choices.GroupBy(choice => (choice.ResourceUid, choice.RoleId)).All(group => group.Count() == 1);

    public static string PrepareManagedAssignment(ManagedPlanSnapshot plan, Guid scheduleRevisionId, Guid batchId,
        Guid operationId, string taskId, string roleId, DateTime start, DateTime finish, NativeAssignment assignment) =>
        PrepareManagedAssignment(plan, scheduleRevisionId, batchId, operationId, taskId, roleId, start, finish, assignment,
            resourceBinding: null);

    public static string PrepareManagedAssignment(ManagedPlanSnapshot plan, Guid scheduleRevisionId, Guid batchId,
        Guid operationId, string taskId, string roleId, DateTime start, DateTime finish, NativeAssignment assignment,
        string? resourceBinding)
    {
        if (plan?.Snapshot is null)
            throw new ArgumentException("A managed plan is required.", nameof(plan));
        ValidateManagedSnapshot(plan, plan.Snapshot.ProjectId, plan.PlanId);
        var profile = plan.EffectiveProfile;
        if (!plan.CanWriteProject || !profile.Profile.AllowAssignments)
            throw new ExchangeException(403, "assignment_command_disabled");
        if (!plan.Snapshot.Tasks.Any(task => task.TaskId == taskId))
            throw new ExchangeException(403, "assignment_task_mismatch");
        if (start.Ticks % TimeSpan.TicksPerMinute != 0 || finish.Ticks % TimeSpan.TicksPerMinute != 0)
            throw new ArgumentException("Assignment dates must be specified in whole minutes.");
        var intent = new AssignmentIntent
        {
            SchemaVersion = SchemaVersion, PlanId = plan.PlanId, SiteId = plan.SiteId, UserId = plan.UserId,
            ProfileId = profile.ProfileId, ProfileVersion = profile.ProfileVersion, ProfileHash = profile.ProfileHash,
            BaseRevision = plan.Snapshot.Revision, ScheduleRevisionId = scheduleRevisionId,
            BatchId = batchId, OpId = operationId, TaskId = taskId, RoleId = roleId,
            ResourceBinding = resourceBinding,
            Start = start.ToString("s", CultureInfo.InvariantCulture), Finish = finish.ToString("s", CultureInfo.InvariantCulture),
            Assignment = assignment,
        };
        ValidateAssignmentIntent(intent, plan.PlanId, batchId);
        return JsonSerializer.Serialize(intent, Json);
    }

    public async Task<BatchReceipt> ApplyManagedAssignmentAsync(string projectId, Guid planId, Guid batchId,
        string frozenCommand, CancellationToken token = default)
    {
        var intent = ReadAssignmentIntent(projectId, planId, batchId, frozenCommand);
        var body = new Dictionary<string, string> { ["project_id"] = projectId, ["command"] = frozenCommand };
        var receipt = await SendAsync<BatchReceipt>(HttpMethod.Post, "managed_assignment.apply_assignment", body, token)
            .ConfigureAwait(false);
        return ConfirmAssignmentReceipt(receipt, intent, frozenCommand);
    }

    public async Task<AssignmentConflictPreview> GetAssignmentConflictAsync(string projectId, Guid planId, Guid batchId,
        string frozenCommand, CancellationToken token = default)
    {
        var intent = ReadAssignmentIntent(projectId, planId, batchId, frozenCommand);
        var body = new Dictionary<string, string> { ["project_id"] = projectId, ["command"] = frozenCommand };
        var result = await SendAsync<AssignmentConflictPreview>(HttpMethod.Post, "managed_assignment.assignment_conflict",
            body, token).ConfigureAwait(false);
        if (!MatchesAssignmentConflict(result, intent))
            throw new ExchangeException(502, "invalid_assignment_conflict");
        return result;
    }

    public static string PrepareManagedAssignmentResolution(ManagedPlanSnapshot plan, AssignmentConflictPreview preview,
        string rejectedCommand, Guid batchId, Guid operationId, bool keepCurrent, NativeAssignment candidate)
    {
        if (plan?.Snapshot is null || preview is null || candidate is null)
            throw new ArgumentException("A current plan, a conflict preview and a candidate are required.");
        var intent = ReadAssignmentIntent(plan.Snapshot.ProjectId, plan.PlanId, preview.BatchId, rejectedCommand);
        ValidateManagedSnapshot(plan, plan.Snapshot.ProjectId, plan.PlanId);
        var profile = plan.EffectiveProfile;
        if (!MatchesAssignmentConflict(preview, intent) || preview.CurrentAssignment is not { } saved ||
            (keepCurrent ? !preview.CanUseCurrent : !preview.CanUseLocal) ||
            plan.Snapshot.Revision != preview.CurrentRevision || !plan.CanWriteProject || !profile.Profile.AllowAssignments ||
            intent.SiteId != plan.SiteId || intent.UserId != plan.UserId || intent.ProfileId != profile.ProfileId ||
            intent.ResourceBinding is null || batchId == intent.BatchId || operationId == intent.OpId ||
            candidate.TaskUniqueId != saved.TaskUid || candidate.ResourceUniqueId != saved.ResourceUid ||
            candidate.UniqueId != saved.AssignmentUid ||
            candidate.WorkMinutes != (keepCurrent ? saved.WorkMinutes : preview.LocalWorkMinutes) ||
            !plan.Snapshot.Tasks.Any(task => task.TaskId == intent.TaskId))
            throw new ArgumentException("The choice or candidate does not match the assignment conflict.");

        intent.BatchId = batchId;
        intent.OpId = operationId;
        intent.ProfileVersion = profile.ProfileVersion;
        intent.ProfileHash = profile.ProfileHash;
        intent.BaseRevision = preview.CurrentRevision;
        intent.Start = saved.Start;
        intent.Finish = saved.Finish;
        intent.Assignment = candidate;
        intent.Resolution = new AssignmentResolution
        {
            ScheduleRevisionId = preview.CurrentScheduleRevisionId, AssignmentId = saved.AssignmentId,
            ExpectedVersion = saved.Version, KeepCurrent = keepCurrent,
        };
        ValidateAssignmentIntent(intent, plan.PlanId, batchId);
        return JsonSerializer.Serialize(intent, Json);
    }

    private static bool MatchesAssignmentConflict(AssignmentConflictPreview result, AssignmentIntent intent)
    {
        var native = intent.Assignment;
        var current = result.CurrentAssignment;
        return result.BatchId == intent.BatchId && result.TaskId == intent.TaskId && result.TaskUid == native.TaskUniqueId &&
            result.ResourceUid == native.ResourceUniqueId && result.OriginalScheduleRevisionId == intent.ScheduleRevisionId &&
            result.CurrentScheduleRevisionId != Guid.Empty && ProfileDigest.IsMatch(result.CurrentRevision ?? "") &&
            result.OriginalWorkMinutes is null && result.LocalWorkMinutes == native.WorkMinutes &&
            (current is null || ComparableAssignment(current, native)) &&
            (!result.CanUseCurrent || current is not null && result.CurrentScheduleRevisionId != intent.ScheduleRevisionId) &&
            (!result.CanUseLocal || result.CanUseCurrent && current?.Start == intent.Start && current?.Finish == intent.Finish);
    }

    private static bool ComparableAssignment(SavedAssignment saved, NativeAssignment local) =>
        CatalogSnapshot.ValidValue(saved.AssignmentId) && CatalogSnapshot.ValidValue(saved.Version) && saved.AssignmentUid > 0 &&
        saved.TaskUid == local.TaskUniqueId && saved.ResourceUid == local.ResourceUniqueId && saved.WorkMinutes > 0 &&
        ReadAssignmentTime(saved.Start, out var start) && ReadAssignmentTime(saved.Finish, out var finish) && start < finish &&
        saved.DateFrom == saved.Start.Substring(0, 10) && saved.DateTo == saved.Finish.Substring(0, 10);

    public async Task<BatchReceipt?> GetManagedAssignmentReceiptAsync(string projectId, Guid planId, Guid batchId,
        string frozenCommand, CancellationToken token = default)
    {
        var intent = ReadAssignmentIntent(projectId, planId, batchId, frozenCommand);
        var receipt = await ReadManagedReceiptAsync(projectId, planId, batchId, token).ConfigureAwait(false);
        return receipt is null ? null : ConfirmAssignmentReceipt(receipt, intent, frozenCommand);
    }

    public async Task<AssignmentCapacity> GetAssignmentCapacityAsync(string assignmentId, CancellationToken token = default)
    {
        if (!CatalogSnapshot.ValidValue(assignmentId))
            throw new ArgumentException("A saved assignment ID is required.", nameof(assignmentId));
        var query = "assignment_capacity.daily_warning?assignment_id=" + Uri.EscapeDataString(assignmentId);
        var result = await SendAsync<AssignmentCapacity>(HttpMethod.Get, query, null, token).ConfigureAwait(false);
        if (result.Days is null || result.Days.Any(day => day is null ||
            !DateTime.TryParseExact(day.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
            !(day.CapacityHours >= 0 && day.AssignedHours >= day.CapacityHours && day.ExcessHours > 0 &&
              Math.Abs(day.AssignedHours - day.CapacityHours - day.ExcessHours) <= 0.000002)))
            throw new ExchangeException(502, "invalid_assignment_capacity");
        return result;
    }

    internal static AssignmentIntent ReadAssignmentIntent(string projectId, Guid planId, Guid batchId, string frozenCommand)
    {
        if (!CatalogSnapshot.ValidValue(projectId))
            throw new ArgumentException("A project ID is required.", nameof(projectId));
        var intent = JsonSerializer.Deserialize<AssignmentIntent>(frozenCommand, Json);
        ValidateAssignmentIntent(intent, planId, batchId);
        return intent!;
    }

    private static void ValidateAssignmentIntent(AssignmentIntent? intent, Guid planId, Guid batchId)
    {
        if (intent is null || intent.SchemaVersion != SchemaVersion || planId == Guid.Empty || batchId == Guid.Empty ||
            intent.PlanId != planId || intent.BatchId != batchId || intent.OpId == Guid.Empty ||
            intent.ScheduleRevisionId == Guid.Empty || !CatalogSnapshot.ValidValue(intent.SiteId) ||
            !CatalogSnapshot.ValidValue(intent.UserId) || !CatalogSnapshot.ValidValue(intent.ProfileId) ||
            intent.ProfileVersion < 1 || !ProfileDigest.IsMatch(intent.ProfileHash ?? "") ||
            !ProfileDigest.IsMatch(intent.BaseRevision ?? "") || !CatalogSnapshot.ValidValue(intent.TaskId) ||
            (intent.ResourceBinding is not null && !ProfileDigest.IsMatch(intent.ResourceBinding)) ||
            !CatalogSnapshot.ValidValue(intent.RoleId) || !ReadAssignmentTime(intent.Start, out var start) ||
            !ReadAssignmentTime(intent.Finish, out var finish) || start > finish ||
            intent.Assignment is not { } native || native.UniqueId <= 0 || native.TaskUniqueId <= 0 ||
            native.ResourceUniqueId <= 0 || native.WorkMinutes <= 0 || native.ActualWorkMinutes != 0 ||
            !(native.Units > 0 && native.Units <= int.MaxValue))
            throw new ArgumentException("The frozen assignment does not match the managed plan and batch.");
        if (intent.Resolution is { } resolution && (intent.ResourceBinding is null ||
            resolution.ScheduleRevisionId == Guid.Empty || resolution.ScheduleRevisionId == intent.ScheduleRevisionId ||
            !CatalogSnapshot.ValidValue(resolution.AssignmentId) || !CatalogSnapshot.ValidValue(resolution.ExpectedVersion)))
            throw new ArgumentException("The frozen decision does not identify the current assignment.");
    }

    private static bool ReadAssignmentTime(string value, out DateTime date) =>
        DateTime.TryParseExact(value, "s", CultureInfo.InvariantCulture, DateTimeStyles.None, out date) && date.Second == 0;

    internal static BatchReceipt ConfirmAssignmentReceipt(BatchReceipt receipt, AssignmentIntent intent, string command)
    {
        CheckManagedReceipt(receipt, intent.BatchId, command);
        var native = intent.Assignment;
        if (receipt.Applied != 1 || receipt.Revision != intent.BaseRevision || receipt.CreatedTask is not null ||
            receipt.Deletion is not null || receipt.ScheduleRevisionId is not { } revision || revision == Guid.Empty ||
            revision == intent.ScheduleRevisionId || receipt.Assignment is not { } assignment ||
            !CatalogSnapshot.ValidValue(assignment.AssignmentId) || !CatalogSnapshot.ValidValue(assignment.Version) ||
            assignment.AssignmentUid != native.UniqueId || assignment.TaskUid != native.TaskUniqueId ||
            assignment.ResourceUid != native.ResourceUniqueId || assignment.WorkMinutes != native.WorkMinutes ||
            assignment.Start != intent.Start || assignment.Finish != intent.Finish ||
            assignment.DateFrom != intent.Start.Substring(0, 10) || assignment.DateTo != intent.Finish.Substring(0, 10))
            throw new ExchangeException(409, "assignment_receipt_mismatch");
        if (intent.Resolution is { } resolution && (assignment.AssignmentId != resolution.AssignmentId ||
            (resolution.KeepCurrent
                ? revision != resolution.ScheduleRevisionId || assignment.Version != resolution.ExpectedVersion
                : revision == resolution.ScheduleRevisionId || assignment.Version == resolution.ExpectedVersion)))
            throw new ExchangeException(409, "assignment_receipt_mismatch");
        return receipt;
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class AssignmentIntent
    {
        public int SchemaVersion { get; set; }
        public Guid PlanId { get; set; }
        public string SiteId { get; set; } = "";
        public string UserId { get; set; } = "";
        public string ProfileId { get; set; } = "";
        public int ProfileVersion { get; set; }
        public string ProfileHash { get; set; } = "";
        public string BaseRevision { get; set; } = "";
        public Guid ScheduleRevisionId { get; set; }
        public Guid BatchId { get; set; }
        public Guid OpId { get; set; }
        public string TaskId { get; set; } = "";
        public string RoleId { get; set; } = "";
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ResourceBinding { get; set; }
        public string Start { get; set; } = "";
        public string Finish { get; set; } = "";
        public NativeAssignment Assignment { get; set; } = null!;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public AssignmentResolution? Resolution { get; set; }
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class AssignmentResolution
    {
        public Guid ScheduleRevisionId { get; set; }
        public string AssignmentId { get; set; } = "";
        public string ExpectedVersion { get; set; } = "";
        public bool KeepCurrent { get; set; }
    }
}
