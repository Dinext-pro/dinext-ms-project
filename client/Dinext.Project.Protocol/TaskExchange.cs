using System;
using System.Collections.Generic;
using System.Linq;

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
}
