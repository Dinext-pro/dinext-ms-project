using System;
using System.Collections.Generic;

namespace Dinext.Project.Protocol;

public sealed class PlanBinding
{
    public Guid PlanId { get; set; }
    public string ProjectId { get; set; } = "";
}

public sealed class WorkingMppSource
{
    public string ProjectId { get; set; } = "";
    public Guid ScheduleRevisionId { get; set; }
    public string SourceRevision { get; set; } = "";
    public IReadOnlyList<string> TaskIds { get; set; } = null!;
    public IReadOnlyList<int> ResourceUids { get; set; } = null!;
    public string ArtifactSha256 { get; set; } = "";
    public string? ContentSha256 { get; set; }
}

public sealed class ManagedPlanSnapshot
{
    public Guid PlanId { get; set; }
    public string SiteId { get; set; } = "";
    public string UserId { get; set; } = "";
    public DateTimeOffset ServerTime { get; set; }
    public DateTimeOffset ValidFrom { get; set; }
    public DateTimeOffset ValidUntil { get; set; }
    public bool CanWriteProject { get; set; }
    public IReadOnlyList<string>? EditableTaskIds { get; set; }
    public ProjectSnapshot Snapshot { get; set; } = null!;
    public EffectiveProfile EffectiveProfile { get; set; } = null!;
    public TaskTypeSnapshot? TaskTypes { get; set; }
    public IReadOnlyList<AssignmentOptions>? AssignmentOptions { get; set; }
    public DurationOptions? DurationOptions { get; set; }
    public Guid? TaskMoveScheduleRevisionId { get; set; }
}

public sealed class TaskTypeSnapshot
{
    public string Field { get; set; } = "";
    public string Catalog { get; set; } = "";
    public IReadOnlyDictionary<string, string?> Values { get; set; } = null!;
    public IReadOnlyList<string> EditableTaskIds { get; set; } = null!;
}
