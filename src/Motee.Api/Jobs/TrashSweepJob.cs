using Hangfire;
using Microsoft.EntityFrameworkCore;
using Motee.Application.Exports;
using Motee.Application.Tenancy;
using Motee.Domain.Documents;
using Motee.Infrastructure.Persistence;

namespace Motee.Api.Jobs;

// Empties the bin, and reaps the files nothing points at any more.
//
// Both halves were written down and neither existed. Trashing a document set trashed_at
// and every read filtered on it, so the bin worked perfectly and was never emptied — a
// company's storage only ever grew, and a document somebody deleted two years ago was
// still there to be restored, or subpoenaed. And deleting a document deliberately left
// the stored file alone, with a comment saying reaping it "belongs to whatever sweeps
// unreferenced files". Nothing swept them. This is that sweep.
//
// One job rather than two, and in this order: emptying the bin is what makes a file
// unreferenced, so the second pass catches what the first releases — on the next run
// rather than this one, because the grace period below applies to the file's own age.
public sealed class TrashSweepJob(
    MoteeDbContext dbContext,
    IFileStorage storage,
    TimeProvider timeProvider,
    ILogger<TrashSweepJob> logger)
{
    public const string RecurringId = "trash-sweep";

    // Thirty days in the bin, fixed rather than configurable. A company that wants a
    // different number wants a retention policy, which is a product decision with legal
    // weight behind it; a setting here would answer that question by accident.
    private static readonly TimeSpan BinRetention = TimeSpan.FromDays(30);

    // The same thirty days before a file counts as orphaned, for a different reason: an
    // upload is referenced a moment after it is stored, not in the same statement, and a
    // sweep with no grace period would race the form that is still being filled in.
    private static readonly TimeSpan OrphanGrace = TimeSpan.FromDays(30);

    [AutomaticRetry(Attempts = 2)]
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();

        List<Guid> tenantIds = await dbContext.Tenants
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Select(tenant => tenant.Id)
            .ToListAsync(cancellationToken);

        int purged = 0;

        foreach (Guid tenantId in tenantIds)
        {
            using (AmbientTenant.Use(tenantId))
            {
                try
                {
                    purged += await PurgeBinAsync(now - BinRetention, cancellationToken);
                }
                catch (Exception exception)
                {
                    // One company's bin must not stop the others. A failure here leaves
                    // rows to be collected tomorrow, which costs nothing.
                    logger.LogError(
                        exception, "Could not empty the bin for tenant {TenantId}.", tenantId);
                }
            }
        }

        // Once, not per tenant. File ids are unique across the platform and the question
        // is "does anything anywhere point at this", so a per-tenant pass would be the
        // same query repeated with a clause that changes nothing.
        int reaped = await ReapOrphansAsync(now - OrphanGrace, cancellationToken);

        logger.LogInformation(
            "Trash sweep: purged {Purged} documents, reaped {Reaped} files.", purged, reaped);
    }

    // Rows, not marks. "Empty the bin" that leaves the rows behind is not what anybody
    // means by it, and the versions go with them by cascade — which is where the stored
    // files become unreferenced.
    private async Task<int> PurgeBinAsync(
        DateTimeOffset cutoff,
        CancellationToken cancellationToken)
    {
        List<HrDocument> expired = await dbContext.HrDocuments
            .Where(document => document.TrashedAt != null && document.TrashedAt < cutoff)
            .ToListAsync(cancellationToken);

        if (expired.Count == 0)
        {
            return 0;
        }

        dbContext.HrDocuments.RemoveRange(expired);

        await dbContext.SaveChangesAsync(cancellationToken);

        return expired.Count;
    }

    // Files nothing points at, and their bytes.
    //
    // What counts as "points at" is read from the database's own catalogue rather than
    // from a list kept here. Twenty-one columns reference a stored file today, across
    // recruitment, documents, approvals, onboarding, projects, cases and billing, and a
    // hand-kept list is a list that goes stale: the first module added after it was
    // written would have its attachments deleted out from under it, silently, a month
    // later. Asking the catalogue means a new column is covered the day it exists.
    //
    // The convention it relies on is that a column referencing a stored file is named for
    // it — file_id, avatar_file_id, stored_file_id. Every one of them is, and
    // FileReferenceConventionTests fails the build if a new one is not.
    private async Task<int> ReapOrphansAsync(
        DateTimeOffset cutoff,
        CancellationToken cancellationToken)
    {
        List<string> references = await ReferencingColumnsAsync(cancellationToken);

        if (references.Count == 0)
        {
            // Nothing references files at all, which on a real schema means the query
            // found nothing it should have. Deleting every file on that basis is the one
            // outcome worth refusing outright.
            logger.LogWarning("No file-referencing columns found; skipping the file sweep.");

            return 0;
        }

        string referenced = string.Join(
            " UNION ALL ",
            references.Select(column =>
                $"SELECT {Column(column)} AS id FROM {Table(column)} "
                + $"WHERE {Column(column)} IS NOT NULL"));

        // Found first and deleted second, rather than one DELETE ... RETURNING: EF wraps
        // the SQL it is handed in a select of its own, which a DELETE cannot survive.
        //
        // Composed rather than parameterised because identifiers cannot be parameters.
        // Every name comes from information_schema, quoted by quote_ident on the way out,
        // so nothing here is reachable from a request — which is what EF1002 is asking
        // about, and the cut-off, the only value, is a parameter.
#pragma warning disable EF1002
        List<Guid> orphans = await dbContext.Database
            .SqlQueryRaw<Guid>(
                $$"""
                  SELECT id AS "Value" FROM stored_files
                  WHERE uploaded_at < {0}
                    AND id NOT IN (SELECT id FROM ({{referenced}}) AS referenced)
                  """,
                cutoff)
            .ToListAsync(cancellationToken);
#pragma warning restore EF1002

        if (orphans.Count == 0)
        {
            return 0;
        }

        // Read before the rows go, because the key is the only way back to the object.
        List<string> keys = await dbContext.StoredFiles
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(file => orphans.Contains(file.Id))
            .Select(file => file.StorageKey)
            .ToListAsync(cancellationToken);

        await dbContext.StoredFiles
            .IgnoreQueryFilters()
            .Where(file => orphans.Contains(file.Id))
            .ExecuteDeleteAsync(cancellationToken);

        foreach (string key in keys)
        {
            try
            {
                await storage.DeleteAsync(key, cancellationToken);
            }
            catch (Exception exception)
            {
                // The row is already gone, which is the right order: an object with no
                // row costs storage, a row with no object is a broken download. One that
                // fails to delete is a bill, not a bug, and must not fail the sweep.
                logger.LogWarning(
                    exception, "Could not delete the stored object {Key}.", key);
            }
        }

        return orphans.Count;
    }

    // Every column in the schema whose name says it holds a stored file's id, as
    // "table"."column" pairs ready to compose with.
    private async Task<List<string>> ReferencingColumnsAsync(
        CancellationToken cancellationToken) =>
        await dbContext.Database
            .SqlQuery<string>(
                $"""
                 SELECT quote_ident(table_name) || '.' || quote_ident(column_name) AS "Value"
                 FROM information_schema.columns
                 WHERE table_schema = 'public'
                   AND table_name <> 'stored_files'
                   AND column_name LIKE '%file\_id'
                   AND data_type = 'uuid'
                 ORDER BY table_name, column_name
                 """)
            .ToListAsync(cancellationToken);

    // The two halves of a "table"."column" pair. Split on the last dot, because
    // quote_ident only adds quotes to a name that needs them and a table name never
    // contains one unquoted.
    private static string Table(string qualified) =>
        qualified[..qualified.LastIndexOf('.')];

    private static string Column(string qualified) =>
        qualified[(qualified.LastIndexOf('.') + 1)..];
}
