using Hangfire;
using Microsoft.EntityFrameworkCore;
using Motee.Application.Exports;
using Motee.Application.Tenancy;
using Motee.Domain.Documents;
using Motee.Domain.Files;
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

    // A uuid as System.Text.Json writes one. Case-insensitive at the call site, because
    // nothing guarantees every writer agrees on which case to use.
    private const string UuidPattern =
        "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}";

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

        // Before the versions cascade away, because this reads them.
        //
        // A document's bytes were reachable through its version row. Where the upload also
        // tagged an owner — which My Documents does, with the employee's own id — the
        // version going is not enough: the owner would keep the file reachable, spare it
        // from the pass below for ever, and leave it listed on the employee's Documents
        // tab after the bin said it was permanently deleted.
        await Motee.Infrastructure.Documents.DocumentFiles.ReleaseAsync(
            dbContext,
            [.. expired.Select(document => document.Id)],
            cancellationToken);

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
        // A file with an owner is the record, not a reference to one.
        //
        // The Documents tab on a profile, and guarantors' identity documents, are
        // uploaded against an employee and listed straight back by purpose and owner —
        // GET /files?purpose=employeeDocument&ownerId=… — so no row anywhere holds the
        // id. Nothing pointed at them, which is exactly what this sweep deletes, and it
        // would have taken every one of them thirty days after upload.
        //
        // The document library is not affected and never was: it uploads with no owner
        // and its versions hold the id, so a purged document still releases its file.
        //
        // Two exceptions, both cases where the owner is provenance rather than
        // reachability.
        //
        // The careers link: the owner is the vacancy the upload came from, recorded so
        // an application can be checked against it, and the candidate's row is the real
        // reference. It is also the only upload an anonymous caller can reach, so
        // sparing it on an owner alone would leave anybody able to park files nobody can
        // ever see or delete.
        //
        // A profile photo: the owner says who the picture is of. It used to be the only
        // record of one, because nothing but the invitation path wrote
        // Employee.AvatarFileId — now HR's route and the change-request route both do,
        // and the column pass holds whichever photo is actually on the record. An avatar
        // with an owner and nothing citing it is therefore a replaced one, a rejected
        // one, or a request somebody abandoned, and sparing those on the owner kept
        // every photo anybody ever uploaded, for good.
#pragma warning disable EF1002
        List<Guid> candidates = await dbContext.Database
            .SqlQueryRaw<Guid>(
                $$"""
                  SELECT id AS "Value" FROM stored_files
                  WHERE uploaded_at < {0}
                    AND (owner_id IS NULL OR purpose IN ({1}, {2}))
                    AND id NOT IN (SELECT id FROM ({{referenced}}) AS referenced)
                  """,
                cutoff,
                nameof(FilePurpose.CandidateDocument),
                nameof(FilePurpose.EmployeeAvatar))
            .ToListAsync(cancellationToken);
#pragma warning restore EF1002

        if (candidates.Count == 0)
        {
            return 0;
        }

        // Second pass, and the reason this job is safe to run at all.
        //
        // A column pass answers "which columns hold a file id", and misses every id that
        // lives inside jsonb — a receipt in a list on an expense claim, a fit note in a
        // sickness record's documents, a P45 scan in a starter record, a file answering a
        // question on an application form, a certificate inside a change request nobody
        // has approved yet, a half-finished joiner pack's draft. Six today. The first
        // version of this sweep would have deleted all six as unreferenced.
        //
        // Deliberately not a list of those six. That is the hand-kept list this job was
        // written to avoid, one module away from going stale, and the seventh would be
        // found the same way the first six were — by somebody losing a document. So every
        // jsonb column in the schema is scanned for anything uuid-shaped, whatever its
        // shape or nesting, and a candidate that appears anywhere is spared.
        //
        // The error this can make is keeping a file too long, never deleting one that is
        // still cited. That is the right way round for a sweep that cannot be undone.
        HashSet<Guid> spared = await SparedByJsonAsync(candidates, cancellationToken);

        // Third pass, and the one neither of the others can do.
        //
        // An employee's photo request carries the file id in requested_value, which is a
        // text column — not a uuid column named for a file, so the column pass walks past
        // it, and not jsonb, so the json pass does too. A photo waiting on a decision is
        // therefore an orphan by both measures, and reaping it would leave the request
        // pointing at nothing: approve it and the record gets an id that resolves to no
        // picture, which on the directory is a person with no photo and no explanation.
        //
        // Pending only. A decided request has nothing waiting on it — an approved one has
        // already written the id onto the record, where the column pass holds it, and a
        // rejected or withdrawn one is a photo nobody chose.
        //
        // Hand-written rather than found in the catalogue, which is a departure from how
        // the rest of this job works and worth being plain about: the convention the
        // catalogue query relies on is that a column referencing a file is named for one,
        // and this column is not. It holds whatever value was asked for, for any field.
        // There is no name to recognise it by, so it has to be named here.
        spared.UnionWith(await SparedByPendingRequestsAsync(candidates, cancellationToken));

        List<Guid> orphans = [.. candidates.Where(id => !spared.Contains(id))];

        if (spared.Count > 0)
        {
            logger.LogInformation(
                "Trash sweep: {Spared} files kept because json still cites them.",
                spared.Count);
        }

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

    // Which of these candidates something in jsonb still cites.
    //
    // Matched on the text of the document rather than on a known path, because the shape
    // differs everywhere it appears: a bare array of ids, an object with a fileId, a
    // free-form payload, a draft of a form somebody has not finished. A regex over the
    // whole document covers all of them and keeps covering the next one.
    // Files a change request is still waiting on.
    //
    // Parsed here rather than cast in SQL. requested_value holds whatever was asked for
    // — a phone number, a job title, a file id — so most rows are not uuid-shaped, and a
    // cast would have to be fenced off from the planner to stop it throwing on the first
    // one that is not. Guid.TryParse says the same thing without the SQL gymnastics, and
    // there is at most one pending request per person per field to read.
    private async Task<HashSet<Guid>> SparedByPendingRequestsAsync(
        IReadOnlyList<Guid> candidates,
        CancellationToken cancellationToken)
    {
        List<string> pending = await dbContext.EmployeeChangeRequests
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(request => request.Status == Domain.Employees.ChangeRequestStatus.Pending
                && request.RequestedValue != null)
            .Select(request => request.RequestedValue!)
            .ToListAsync(cancellationToken);

        HashSet<Guid> wanted = [.. candidates];

        return
        [
            .. pending
                .Select(value => Guid.TryParse(value, out Guid id) ? id : Guid.Empty)
                .Where(wanted.Contains),
        ];
    }

    private async Task<HashSet<Guid>> SparedByJsonAsync(
        IReadOnlyList<Guid> candidates,
        CancellationToken cancellationToken)
    {
        List<string> columns = await JsonColumnsAsync(cancellationToken);

        if (columns.Count == 0)
        {
            return [];
        }

        // Narrowed to the candidates in SQL rather than pulled back and intersected here:
        // one workflow payload can carry hundreds of ids that are not files at all.
        //
        // Written as literals, not parameters, because they are Guid values — there is no
        // string here that came from anywhere but the database's own primary key, and a
        // Guid cannot be formatted into anything but hex and dashes.
        string wanted = string.Join(", ", candidates.Select(id => $"'{id}'"));

        // The pattern is a parameter, not composed in, and that is not only hygiene: EF
        // runs the SQL through string.Format to bind positional parameters, so a literal
        // {8} in the text is read as a placeholder and the call throws before Postgres
        // ever sees it. As a parameter the braces are a value and nothing formats them.
        string scans = string.Join(
            " UNION ALL ",
            columns.Select(column =>
                "SELECT (hit.parts[1])::uuid AS id FROM " + Table(column) + " AS source"
                + " CROSS JOIN LATERAL regexp_matches(source." + Column(column)
                + "::text, {0}, 'gi') AS hit(parts)"
                + " WHERE source." + Column(column) + " IS NOT NULL"));

        // EF1002 and EF1003 both ask the same question of composed SQL — can anything a
        // caller controls reach it. Nothing can. The identifiers come from
        // information_schema and are quoted by quote_ident on the way out; the values are
        // Guid, which has no string form but hex and dashes; and the only caller is a
        // nightly job that takes no arguments.
#pragma warning disable EF1002, EF1003
        List<Guid> found = await dbContext.Database
            .SqlQueryRaw<Guid>(
                "SELECT DISTINCT cited.id AS \"Value\" FROM (" + scans + ") AS cited"
                + " WHERE cited.id IN (" + wanted + ")",
                UuidPattern)
            .ToListAsync(cancellationToken);
#pragma warning restore EF1002, EF1003

        return [.. found];
    }

    // Every jsonb column in the schema. Not filtered by name: a column holding a file id
    // inside a document is named for what the document is, not for what is in it.
    private async Task<List<string>> JsonColumnsAsync(CancellationToken cancellationToken) =>
        await dbContext.Database
            .SqlQuery<string>(
                $"""
                 SELECT quote_ident(table_name) || '.' || quote_ident(column_name) AS "Value"
                 FROM information_schema.columns
                 WHERE table_schema = 'public'
                   AND table_name <> 'stored_files'
                   AND data_type = 'jsonb'
                 ORDER BY table_name, column_name
                 """)
            .ToListAsync(cancellationToken);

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
