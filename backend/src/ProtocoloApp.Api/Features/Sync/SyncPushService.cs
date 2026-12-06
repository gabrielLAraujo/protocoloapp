using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using ProtocoloApp.Api.Shared.Data;

namespace ProtocoloApp.Api.Features.Sync;

/// <summary>
/// Applies a batch of changes for one user, one by one, with the sync rules: one transaction under the user's lock, a
/// savepoint per change (a rejected change never undoes the others), the clock-skew rule and a clean change tracker between
/// changes. Used by <c>POST /api/sync/push</c> and by the server-side writers that behave like a device (the MCP connector).
/// </summary>
/// <remarks>
/// Database failures other than constraint violations (connection lost, timeout) throw: nothing is committed and the caller
/// may retry the batch, which is safe because replays come back <c>stale</c>.
/// </remarks>
public sealed class SyncPushService(AppDbContext db, SyncHandlerRegistry handlers, TimeProvider clock, ILoggerFactory loggers)
{
    /// <summary>How far ahead of the server clock a client timestamp may be.</summary>
    public static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(5);

    private const string Savepoint = "sync_change";

    /// <summary>
    /// Applies <paramref name="changes"/> in order and returns one result per change. With <paramref name="atomic"/> the batch
    /// is all or nothing: the first rejected change rolls everything back, and the results end at that change.
    /// </summary>
    public async Task<IReadOnlyList<SyncChangeResult>> ApplyAsync(
        Guid userId, IReadOnlyList<SyncChange> changes, CancellationToken ct, bool atomic = false)
    {
        ArgumentNullException.ThrowIfNull(changes);

        // The category stays the push endpoint's: the log lines are the same whoever sends the batch.
        var logger = loggers.CreateLogger(typeof(PushEndpoint));
        var latestAccepted = clock.GetUtcNow() + MaxClockSkew;
        var results = new List<SyncChangeResult>(changes.Count);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await SyncVersion.LockUserAsync(db, userId, ct);

        foreach (var sent in changes)
        {
            var change = sent with { ClientUpdatedAt = Normalize(sent.ClientUpdatedAt) };
            var result = await ApplyOneAsync(change, userId, latestAccepted, transaction, ct);
            results.Add(result);
            logger.ChangeProcessed(change.Entity, change.Id, result.Status, result.Errors is null ? "" : string.Join(',', result.Errors));

            if (atomic && result.Status == SyncResultStatus.Rejected)
            {
                await transaction.RollbackAsync(ct);
                return results;
            }
        }

        await transaction.CommitAsync(ct);

        logger.PushProcessed(
            results.Count,
            results.Count(r => r.Status == SyncResultStatus.Applied),
            results.Count(r => r.Status == SyncResultStatus.Stale),
            results.Count(r => r.Status == SyncResultStatus.Rejected));
        return results;
    }

    private async Task<SyncChangeResult> ApplyOneAsync(
        SyncChange change, Guid userId, DateTimeOffset latestAccepted, IDbContextTransaction transaction, CancellationToken ct)
    {
        var handler = handlers.Find(change.Entity);
        if (handler is null)
            return SyncChangeResult.Rejected(change.Id, SyncErrors.UnknownEntity);

        // A device clock running ahead would otherwise win every last-write-wins comparison from now on.
        if (change.ClientUpdatedAt > latestAccepted)
            return SyncChangeResult.Rejected(change.Id, SyncErrors.ClientUpdatedAtInFuture);

        await transaction.CreateSavepointAsync(Savepoint, ct);
        SyncChangeResult result;
        try
        {
            result = await handler.ApplyAsync(change, userId, ct);
        }
        catch (DbUpdateException ex) when (IsConstraintViolation(ex))
        {
            result = SyncChangeResult.Rejected(change.Id, SyncErrors.ConstraintViolation);
        }

        if (result.Status == SyncResultStatus.Rejected)
            await transaction.RollbackToSavepointAsync(Savepoint, ct);
        else
            await transaction.ReleaseSavepointAsync(Savepoint, ct);

        // Whatever the handler tracked (including entities a failed SaveChanges left as Added/Modified) belongs to this
        // change only: the next one starts clean, and a 500-change batch does not accumulate 500 tracked rows.
        db.ChangeTracker.Clear();
        return result;
    }

    private static bool IsConstraintViolation(DbUpdateException ex) =>
        ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation
                or PostgresErrorCodes.CheckViolation
                or PostgresErrorCodes.ForeignKeyViolation
                or PostgresErrorCodes.NotNullViolation
                or PostgresErrorCodes.StringDataRightTruncation
                or PostgresErrorCodes.NumericValueOutOfRange
        };

    /// <summary>
    /// UTC, truncated to microseconds: what Postgres stores. Comparing the raw value (100 ns ticks) with the stored one would
    /// make an exact replay look newer than itself.
    /// </summary>
    internal static DateTimeOffset Normalize(DateTimeOffset value)
    {
        var ticks = value.UtcTicks;
        return new DateTimeOffset(ticks - (ticks % TimeSpan.TicksPerMicrosecond), TimeSpan.Zero);
    }
}
