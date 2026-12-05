using System;
using Microsoft.Data.Sqlite;

namespace Dinext.Project.Sync;

public sealed partial class ScopedJournal
{
    /// <summary>Returns the generation of a currently accepted, unexpired managed snapshot.</summary>
    public Guid ReadManagedAuthorityGeneration(OfflineSnapshot expectedSnapshot, DateTimeOffset serverTime,
        VerifiedServerClock clock) => ReadActiveManagedAuthority(expectedSnapshot, serverTime, null, clock);

    /// <summary>Verifies an authenticated cached authority against the journal without accepting or changing it.</summary>
    public void VerifyOfflineManagedAuthority(OfflineSnapshot expectedSnapshot, DateTimeOffset serverTime,
        Guid generation, VerifiedServerClock clock) => ReadActiveManagedAuthority(expectedSnapshot, serverTime, generation, clock);

    private Guid ReadActiveManagedAuthority(OfflineSnapshot expectedSnapshot, DateTimeOffset serverTime,
        Guid? expectedGeneration, VerifiedServerClock clock)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ValidateActiveManagedAuthority(connection, transaction, expectedSnapshot, serverTime, expectedGeneration, clock);
    }

    private void VerifyStagedManagedAuthority(SqliteConnection connection, SqliteTransaction transaction,
        OfflineSnapshot snapshot, Guid generation, DateTimeOffset serverTime)
    {
        // Recovery may confirm an already persisted save after the snapshot's lifetime.
        var authority = ReadSnapshotAuthority(connection, transaction);
        if (authority.Generation != generation)
            throw new JournalException("snapshot_invalidated");
        if (authority.ServerTime != serverTime || ReadSnapshot(connection, transaction)?.Matches(snapshot) != true)
            throw new JournalException("snapshot_changed");
    }

    private Guid ValidateActiveManagedAuthority(SqliteConnection connection, SqliteTransaction transaction,
        OfflineSnapshot expectedSnapshot, DateTimeOffset serverTime, Guid? expectedGeneration, VerifiedServerClock clock)
    {
        EnsureCompatibleSnapshot(expectedSnapshot);
        var authority = ReadSnapshotAuthority(connection, transaction);
        if (expectedGeneration is { } generation && authority.Generation != generation)
            throw new JournalException("snapshot_invalidated");

        var current = ReadSnapshot(connection, transaction) ?? throw new JournalException("snapshot_missing");
        if (authority.ServerTime != serverTime || !current.Matches(expectedSnapshot))
            throw new JournalException("snapshot_changed");
        EnsureFresh(current, clock.UtcNowForAnchor(serverTime));
        return authority.Generation;
    }
}
