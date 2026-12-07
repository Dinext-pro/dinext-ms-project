using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Dinext.Project.Protocol;

public sealed class ProjectSnapshot
{
    public int SchemaVersion { get; set; }
    public string ProjectId { get; set; } = "";
    public string Revision { get; set; } = "";
    public IReadOnlyList<TaskValue> Tasks { get; set; } = null!;
}

public sealed class TaskValue
{
    public string TaskId { get; set; } = "";
    public string Title { get; set; } = null!;
    public string Version { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Creation { get; set; }
}

public sealed class RenameTask
{
    public Guid OpId { get; }
    public string TaskId { get; }
    public string ExpectedVersion { get; }
    public string Title { get; }

    public RenameTask(Guid opId, string taskId, string expectedVersion, string title)
    {
        OpId = opId;
        TaskId = taskId;
        ExpectedVersion = expectedVersion;
        Title = title;
    }
}

public sealed class TitleBatch
{
    public int SchemaVersion => ExchangeClient.SchemaVersion;
    public Guid BatchId { get; }
    public string BaseRevision { get; }
    public IReadOnlyList<RenameTask> Operations { get; }

    public TitleBatch(Guid batchId, string baseRevision, IEnumerable<RenameTask> operations)
    {
        BatchId = batchId;
        BaseRevision = baseRevision;
        Operations = Array.AsReadOnly(operations.ToArray());
    }
}

public sealed class BatchReceipt
{
    public Guid BatchId { get; set; }
    public string Revision { get; set; } = "";
    public int Applied { get; set; }
    public string? RequestSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DeletedTask? Deletion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CreatedTask? CreatedTask { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SavedAssignment? Assignment { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ScheduleRevisionId { get; set; }
}

public sealed class DeletedTask
{
    public string TaskId { get; set; } = "";
    public string PreviousVersion { get; set; } = "";
    public string Creation { get; set; } = "";
}

public sealed class CreatedTask
{
    public string TaskId { get; set; } = "";
    public string Version { get; set; } = "";
    public string Creation { get; set; } = "";
    public Guid ClientTaskId { get; set; }
    public int TaskUid { get; set; }
}

public sealed class SavedAssignment
{
    public string AssignmentId { get; set; } = "";
    public string Version { get; set; } = "";
    public int AssignmentUid { get; set; }
    public int TaskUid { get; set; }
    public int ResourceUid { get; set; }
    public string Start { get; set; } = "";
    public string Finish { get; set; } = "";
    public string DateFrom { get; set; } = "";
    public string DateTo { get; set; } = "";
    public int WorkMinutes { get; set; }
}
