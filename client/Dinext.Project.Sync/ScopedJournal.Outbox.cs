using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Dinext.Project.Protocol;
using Microsoft.Data.Sqlite;

namespace Dinext.Project.Sync;

public sealed partial class ScopedJournal
{
    public FrozenBatch FreezeBatch(Guid batchId, IReadOnlyList<Guid> operationIds, string requestJson,
        DateTimeOffset? verifiedServerTime)
    {
        JournalValue.Required(batchId, nameof(batchId));
        var ids = operationIds.ToArray();
        if (ids.Length == 0 || ids.Distinct().Count() != ids.Length || ids.Contains(Guid.Empty))
            throw new ArgumentException("A batch requires distinct operation IDs.", nameof(operationIds));

        return Write((connection, transaction) =>
        {
            if (ReadBatch(connection, transaction, batchId) is { } existing)
            {
                if (existing.RequestJson != requestJson || !existing.OperationIds.SequenceEqual(ids))
                    throw new JournalException("batch_key_conflict");
                return existing;
            }
            if (ReadBatch(connection, transaction, null) is not null)
                throw new JournalException("batch_pending");

            var current = ValidatePolicy(connection, transaction, verifiedServerTime);
            var edits = new List<JournalEdit>(ids.Length);
            foreach (var id in ids)
            {
                using var command = Command(connection, transaction, """
                    SELECT payload, snapshot, state, batch_id, before_fingerprint, after_fingerprint
                    FROM edits WHERE scope = $scope AND op_id = $op
                    """, ("$op", Id(id)));
                using var reader = command.ExecuteReader();
                if (!reader.Read() || (EditState)reader.GetInt32(2) != EditState.Saved)
                    throw new JournalException("edit_not_saved");
                edits.Add(ParseEdit(reader));
            }
            CheckBatchRequest(batchId, ids, requestJson, edits, current);
            Execute(connection, transaction, """
                INSERT INTO batches (scope, batch_id, state, operation_ids, request_json)
                VALUES ($scope, $batch, $pending, $operations, $request)
                """, ("$batch", Id(batchId)), ("$pending", BatchState.Pending),
                ("$operations", Pack(ids)), ("$request", requestJson));
            foreach (var id in ids)
            {
                Execute(connection, transaction, """
                    UPDATE edits SET batch_id = $batch, state = $queued WHERE scope = $scope AND op_id = $op
                    """, ("$batch", Id(batchId)), ("$queued", EditState.Queued), ("$op", Id(id)));
            }
            return new FrozenBatch(batchId, BatchState.Pending, ids, requestJson, null, null);
        });
    }

    public FrozenBatch? ReadBatch(Guid batchId)
    {
        using var connection = Open();
        return ReadBatch(connection, null, batchId);
    }

    public FrozenBatch? ReadOpenBatch()
    {
        using var connection = Open();
        return ReadBatch(connection, null, null);
    }

    internal void RecordTitleReceipt(BatchReceipt receipt) => RecordReceipt(receipt.BatchId, Pack(receipt));

    public void RecordReceipt(Guid batchId, string receiptJson) => Write((connection, transaction) =>
    {
        var batch = ReadBatch(connection, transaction, batchId) ?? throw new JournalException("batch_missing");
        if (batch.State is BatchState.ReceiptStored or BatchState.Acknowledged)
        {
            if (batch.ReceiptJson != receiptJson)
                throw new JournalException("receipt_conflict");
            return true;
        }
        if (batch.State != BatchState.Pending)
            throw new JournalException("batch_transition_invalid");
        using var receipt = JsonDocument.Parse(receiptJson);
        if (!PropertyGuidMatches(receipt.RootElement, "batchId", batchId))
            throw new JournalException("receipt_mismatch");
        Execute(connection, transaction, """
            UPDATE batches SET state = $received, receipt_json = $receipt WHERE scope = $scope AND batch_id = $batch
            """, ("$received", BatchState.ReceiptStored), ("$receipt", receiptJson), ("$batch", Id(batchId)));
        return true;
    });

    public void ConfirmReceiptApplied(Guid batchId) => Write((connection, transaction) =>
    {
        var batch = ReadBatch(connection, transaction, batchId) ?? throw new JournalException("batch_missing");
        if (batch.State == BatchState.Acknowledged)
            return true;
        if (batch.State != BatchState.ReceiptStored)
            throw new JournalException("batch_transition_invalid");
        Execute(connection, transaction, """
            UPDATE edits SET state = $applied WHERE scope = $scope AND batch_id = $batch AND state = $queued;
            UPDATE batches SET state = $acknowledged WHERE scope = $scope AND batch_id = $batch
            """, ("$applied", EditState.Acknowledged), ("$queued", EditState.Queued),
            ("$batch", Id(batchId)), ("$acknowledged", BatchState.Acknowledged));
        return true;
    });

    public void RecordConflict(Guid batchId, string code) => Write((connection, transaction) =>
    {
        JournalValue.Required(code, nameof(code));
        var batch = ReadBatch(connection, transaction, batchId) ?? throw new JournalException("batch_missing");
        if (batch.State == BatchState.Conflict && batch.ConflictCode == code)
            return true;
        if (batch.State != BatchState.Pending)
            throw new JournalException("batch_transition_invalid");
        Execute(connection, transaction, """
            UPDATE batches SET state = $conflicted, conflict_code = $code WHERE scope = $scope AND batch_id = $batch
            """, ("$conflicted", BatchState.Conflict), ("$code", code), ("$batch", Id(batchId)));
        return true;
    });

    private FrozenBatch? ReadBatch(SqliteConnection connection, SqliteTransaction? transaction, Guid? batchId)
    {
        const string select = """
            SELECT batch_id, state, operation_ids, request_json, receipt_json, conflict_code
            FROM batches WHERE scope = $scope
            """;
        using var command = batchId is { } id
            ? Command(connection, transaction, select + " AND batch_id = $batch", ("$batch", Id(id)))
            : Command(connection, transaction, select + " AND state != $acknowledged", ("$acknowledged", BatchState.Acknowledged));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;
        return new FrozenBatch(Guid.Parse(reader.GetString(0)), (BatchState)reader.GetInt32(1),
            Unpack<Guid[]>(reader.GetString(2)), reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5));
    }

    private static void CheckBatchRequest(Guid batchId, Guid[] ids, string requestJson, IReadOnlyList<JournalEdit> edits,
        OfflineSnapshot current)
    {
        var baseRevision = edits[0].Snapshot.Revision;
        foreach (var edit in edits)
        {
            if (!edit.Snapshot.SamePolicy(current))
                throw new JournalException("policy_changed");
            if (edit.Snapshot.Revision != baseRevision)
                throw new JournalException("batch_revision_mismatch");
            CheckFields(current, edit.Change);
        }
        using var request = JsonDocument.Parse(requestJson);
        var batch = request.RootElement;
        if (!PropertyGuidMatches(batch, "batchId", batchId) || !PropertyStringMatches(batch, "planId", current.Scope.PlanId) ||
            !PropertyStringMatches(batch, "rulesVersion", current.RulesVersion) ||
            !PropertyStringMatches(batch, "baseRevision", baseRevision) ||
            !batch.TryGetProperty("operations", out var operations) || operations.ValueKind != JsonValueKind.Array ||
            operations.GetArrayLength() != ids.Length)
            throw new JournalException("batch_request_mismatch");
        var index = 0;
        foreach (var operation in operations.EnumerateArray())
        {
            if (!PropertyGuidMatches(operation, "opId", ids[index++]))
                throw new JournalException("batch_request_mismatch");
        }
    }

    private static bool PropertyGuidMatches(JsonElement json, string name, Guid expected) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String && value.TryGetGuid(out var id) && id == expected;

    internal static bool PropertyStringMatches(JsonElement json, string name, string expected) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String && value.GetString() == expected;
}
