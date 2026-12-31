using Hangfire;
using Microsoft.EntityFrameworkCore;
using Motee.Application.Exports;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Api.Jobs;

// Deletes the companies whose closure date has passed, and expires the requests nobody
// answered.
//
// The irreversible half of closing an account, and deliberately the only place that can
// do it: no request, and no administrator, deletes a company's data. A closure has to
// have been asked for by the owner, confirmed from their own mailbox, and then left
// alone for thirty days — and this job is what happens when all three are true.
//
// The deletion itself is catalogue-driven rather than a hand-written order, for the same
// reason the trash sweep is: a list of tables kept here is a list that goes stale, and
// the way anybody would find out is a company asking to be deleted and finding its
// payroll still on the system. Every table with a tenant_id column is covered the day it
// exists.
public sealed class AccountClosureJob(
    MoteeDbContext dbContext,
    IFileStorage storage,
    TimeProvider timeProvider,
    ILogger<AccountClosureJob> logger)
{
    public const string RecurringId = "account-closure";

    // How many times the leftover pass goes round. Each round deletes whatever no longer
    // has children pointing at it, so a chain of five tables clears in five rounds; ten
    // is slack on the deepest chain in the schema and still terminates.
    private const int Rounds = 10;

    [AutomaticRetry(Attempts = 1)]
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();

        int expired = await ExpireUnansweredAsync(now, cancellationToken);

        List<TenantClosure> due = await dbContext.TenantClosures
            .IgnoreQueryFilters()
            .Where(closure => closure.Status == TenantClosureStatus.Scheduled
                && closure.PurgeOn != null)
            .ToListAsync(cancellationToken);

        int purged = 0;

        foreach (TenantClosure closure in due)
        {
            // Judged against the company's own calendar, not UTC. A closure set for the
            // 14th should not run on the evening of the 13th in Lagos.
            string? zone = await dbContext.Tenants
                .AsNoTracking()
                .IgnoreQueryFilters()
                .Where(tenant => tenant.Id == closure.TenantId)
                .Select(tenant => tenant.Settings.TimeZoneId)
                .FirstOrDefaultAsync(cancellationToken);

            if (closure.PurgeOn!.Value > TenantClock.DayOf(now, zone))
            {
                continue;
            }

            try
            {
                await PurgeAsync(closure, cancellationToken);
                purged++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // One company's deletion must not stop the others, and a failure here
                // leaves the closure Scheduled — so it is tried again tomorrow rather
                // than half-done and forgotten.
                logger.LogError(
                    exception,
                    "Could not close the account for tenant {TenantId}.",
                    closure.TenantId);
            }
        }

        if (purged > 0 || expired > 0)
        {
            logger.LogInformation(
                "Account closure: {Purged} companies deleted, {Expired} requests expired.",
                purged,
                expired);
        }
    }

    // Requests whose link was never followed. Nothing happened to those companies, and
    // marking them keeps "asked and thought better of it" distinguishable from "asked
    // and it is still waiting" — which is what decides whether the button is offered
    // again.
    private async Task<int> ExpireUnansweredAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        await dbContext.TenantClosures
            .IgnoreQueryFilters()
            .Where(closure => closure.Status == TenantClosureStatus.AwaitingConfirmation
                && closure.ConfirmBy <= now)
            .ExecuteUpdateAsync(
                closure => closure
                    .SetProperty(row => row.Status, TenantClosureStatus.Expired)
                    .SetProperty(row => row.UpdatedAt, now),
                cancellationToken);

    private async Task PurgeAsync(TenantClosure closure, CancellationToken cancellationToken)
    {
        Guid tenantId = closure.TenantId;

        // Read before anything is deleted: the key is the only way back to the object,
        // and the rows holding the keys go with everything else.
        List<string> keys = await dbContext.StoredFiles
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(file => file.TenantId == tenantId)
            .Select(file => file.StorageKey)
            .ToListAsync(cancellationToken);

        // The tenant row first, which cascades through everything that declares a
        // foreign key to it — the great majority of the schema.
        await dbContext.Tenants
            .IgnoreQueryFilters()
            .Where(tenant => tenant.Id == tenantId)
            .ExecuteDeleteAsync(cancellationToken);

        // Then whatever the cascades missed. A table carrying tenant_id without a
        // declared foreign key to tenants keeps its rows, and those rows are this
        // company's data whatever the schema says about them.
        int leftovers = await SweepLeftoversAsync(tenantId, cancellationToken);

        if (leftovers > 0)
        {
            // Worth knowing about: it means a table was added without the foreign key
            // the rest of the schema declares, and the sweep is covering for it.
            logger.LogWarning(
                "Account closure: {Rows} rows for tenant {TenantId} did not cascade.",
                leftovers,
                tenantId);
        }

        foreach (string key in keys)
        {
            try
            {
                await storage.DeleteAsync(key, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The rows are already gone, which is the right order: an object with no
                // row is a bill, a row with no object is a broken download.
                logger.LogWarning(
                    exception, "Could not delete the stored object {Key}.", key);
            }
        }

        logger.LogInformation(
            "Account closure: deleted tenant {TenantId} and {Files} stored files.",
            tenantId,
            keys.Count);
    }

    // Every row carrying this tenant_id, whatever table it is in.
    //
    // Repeated rather than ordered. Working out a safe delete order means reading the
    // whole foreign-key graph; going round until nothing more can be deleted gets the
    // same answer, because each round clears whatever no longer has children pointing at
    // it. A table that will not empty after ten rounds is left alone and logged, which
    // is better than a half-finished delete committed in pieces.
    private async Task<int> SweepLeftoversAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        List<string> tables = await TenantScopedTablesAsync(cancellationToken);

        if (tables.Count == 0)
        {
            return 0;
        }

        int deleted = 0;
        List<string> remaining = tables;

        for (int round = 0; round < Rounds && remaining.Count > 0; round++)
        {
            List<string> stillThere = [];

            foreach (string table in remaining)
            {
                try
                {
                    // Composed rather than parameterised because identifiers cannot be
                    // parameters. Every name comes from information_schema and is quoted
                    // by quote_ident on the way out, so nothing here is reachable from a
                    // request — which is what EF1002 asks about — and the only value is a
                    // Guid, which has no string form but hex and dashes.
#pragma warning disable EF1002
                    deleted += await dbContext.Database.ExecuteSqlRawAsync(
                        $"DELETE FROM {table} WHERE tenant_id = {{0}}",
                        [tenantId],
                        cancellationToken);
#pragma warning restore EF1002
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // Something still points at these rows. Tried again next round,
                    // once whatever that is has gone.
                    stillThere.Add(table);
                }
            }

            if (stillThere.Count == remaining.Count)
            {
                // No progress. Going round again would only repeat the same failures.
                logger.LogWarning(
                    "Account closure: {Tables} tables would not empty for tenant {TenantId}: {Names}.",
                    stillThere.Count,
                    tenantId,
                    string.Join(", ", stillThere));

                break;
            }

            remaining = stillThere;
        }

        return deleted;
    }

    // Every table in the schema with a tenant_id column, tenants itself aside.
    //
    // Read from the catalogue rather than kept as a list here, for the reason the whole
    // job is: a hand-kept list is one module away from leaving a company's data behind,
    // and the way anybody finds out is the company asking why it is still there.
    private async Task<List<string>> TenantScopedTablesAsync(
        CancellationToken cancellationToken) =>
        await dbContext.Database
            .SqlQuery<string>(
                $"""
                 SELECT quote_ident(table_name) AS "Value"
                 FROM information_schema.columns
                 WHERE table_schema = 'public'
                   AND column_name = 'tenant_id'
                   AND table_name <> 'tenants'
                 ORDER BY table_name
                 """)
            .ToListAsync(cancellationToken);
}
