using System.Text.Json;
using Motee.Application.Auth;
using Motee.Application.Authorization;
using Motee.Application.Common;
using Motee.Application.Exports;
using Motee.Application.Reports;
using Motee.Application.Tenancy;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Reports;
using Motee.Domain.Tenants;
using Microsoft.EntityFrameworkCore;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Reports;

// Running a report over one of the declared datasets.
//
// The permission work is the substance here, not the row reading. A report is the same
// data in a different shape, so it has to carry the same narrowing the module's own
// screen carries — and the scope cannot come from the endpoint. A controller's
// GrantedScope() reads what the permission handler resolved for the module named on
// that endpoint; for a reports controller that is the reports module, which says
// nothing about how much of the employee list the caller may read.
//
// So the scope is resolved here, per dataset, against the dataset's own module, and
// handed to that module's typed query.
internal sealed class ReportService(
    MoteeDbContext dbContext,
    ReportRowProviders providers,
    ReportSummaryProviders summaries,
    IUserPermissions permissions,
    ICurrentEmployee currentEmployee,
    IRequestContext requestContext,
    ICurrentTenant currentTenant,
    IDataScopeResolver scopes,
    IExportService exports,
    TimeProvider timeProvider) : IReportService
{
    public async Task<IReadOnlyList<ReportDatasetDto>> DatasetsAsync(
        CancellationToken cancellationToken = default)
    {
        (AccessLevelPermissions? held, bool isOwner) = await HeldAsync(cancellationToken);

        DataScope scope;
        Guid? viewer = await currentEmployee.IdAsync(cancellationToken);
        DateOnly asOf = await TodayAsync(cancellationToken);

        List<ReportDatasetDto> offered = [];

        foreach (ReportDataset dataset in ReportCatalogue.All)
        {
            if (!ReportCatalogue.CanRead(held, isOwner, dataset))
            {
                continue;
            }

            scope = ReportCatalogue.ScopeFor(held, isOwner, dataset);

            // Counted through the same provider the report runs through, so the figure
            // beside a dataset is the number of rows it would actually return. A count
            // straight off the table would promise rows the caller's scope excludes.
            PagedResult<IReadOnlyDictionary<string, string?>> probe = await providers.RowsAsync(
                dataset,
                scope,
                viewer,
                filters: null,

                // One row, for the total. The page itself is thrown away.
                new PagedQuery { Page = 1, PageSize = 1 },
                asOf,
                cancellationToken);

            offered.Add(new ReportDatasetDto
            {
                Key = dataset.Key,
                Label = dataset.Label,
                Group = dataset.Group,
                Columns = dataset.Columns,

                // Advertised with the columns, so a screen knows whether to offer totals
                // without asking for them and being refused.
                Measures = dataset.Measures,
                Series = dataset.Series,
                RecordCount = probe.TotalItems,
            });
        }

        return offered;
    }

    public async Task<ReportRunResult> RunAsync(
        ReportRunRequest request,
        CancellationToken cancellationToken = default)
    {
        Resolution resolved = await ResolveAsync(
            request.Dataset, request.Filters, cancellationToken);

        if (resolved.Dataset is not ReportDataset dataset)
        {
            return ReportRunResult.Failed(resolved.Outcome, resolved.Column);
        }

        // Read once and used for both the derived columns and the response's AsOf, so
        // the ages in the table and the date printed above it cannot be a day apart
        // across midnight in the tenant's zone.
        DateOnly asOf = await TodayAsync(cancellationToken);

        PagedResult<IReadOnlyDictionary<string, string?>> rows = await providers.RowsAsync(
            dataset,
            resolved.Scope,
            await currentEmployee.IdAsync(cancellationToken),
            request.Filters,
            request,
            asOf,
            cancellationToken);

        IReadOnlyList<ReportColumn> columns =
            ReportCatalogue.Resolve(resolved.Visible, request.Columns);

        return ReportRunResult.Ok(new ReportTableDto
        {
            Dataset = dataset.Key,
            Label = dataset.Label,
            Columns = columns,

            // Narrowed to the columns asked for, after the provider built the full row.
            // The provider fills every column the dataset declares; trimming here keeps
            // the projection in one place rather than threading a column list through
            // every dataset's reader.
            Rows = new PagedResult<IReadOnlyDictionary<string, string?>>
            {
                Items = [.. rows.Items.Select(row => Only(row, columns))],
                Page = rows.Page,
                PageSize = rows.PageSize,
                TotalItems = rows.TotalItems,
            },
            AsOf = asOf,
        });
    }

    public async Task<ReportExportResult> ExportAsync(
        ReportExportRequest request,
        CancellationToken cancellationToken = default)
    {
        Resolution resolved = await ResolveAsync(
            request.Dataset, request.Filters, cancellationToken);

        if (resolved.Dataset is not ReportDataset dataset)
        {
            // Nothing queued on a refusal. A failed job would sit in the caller's
            // export list claiming a file they could never open.
            return ReportExportResult.Failed(resolved.Outcome, resolved.Column);
        }

        // The scope and the column list both go onto the job here, while there is still
        // a signed-in user to resolve them from. The worker that writes the file has no
        // request behind it and cannot ask again — ReportExportFilters says what that
        // would cost.
        //
        // Columns are stored already resolved and already gated, rather than as the
        // caller asked for them, so a worker reading the row cannot widen them back to
        // the dataset's full set and put pay in the file.
        return ReportExportResult.Ok(await exports.RequestReportExportAsync(
            new ReportExportFilters
            {
                Dataset = dataset.Key,
                Columns =
                [
                    .. ReportCatalogue.Resolve(resolved.Visible, request.Columns)
                        .Select(column => column.Key),
                ],
                Filters = request.Filters,
                Format = request.Format,
                Scope = resolved.Scope,
                ViewerEmployeeId = await currentEmployee.IdAsync(cancellationToken),
            },
            cancellationToken));
    }

    public async Task<ReportSummaryResult> SummariseAsync(
        ReportSummaryRequest request,
        CancellationToken cancellationToken = default)
    {
        Resolution resolved = await ResolveAsync(
            request.Dataset, request.Filters, cancellationToken);

        if (resolved.Dataset is not ReportDataset dataset)
        {
            return ReportSummaryResult.Failed(resolved.Outcome, resolved.Column);
        }

        // Asked after the caller has been cleared for the dataset, not before. Told
        // "that report has no totals" about one they cannot read, somebody learns it
        // exists — which is the thing UnknownDataset is careful not to say.
        if (!ReportCatalogue.Summarises(dataset))
        {
            return ReportSummaryResult.Failed(ReportOutcome.NotSummarised);
        }

        DateOnly asOf = await TodayAsync(cancellationToken);

        ReportSummaryDto? summary = await summaries.SummaryAsync(
            dataset,
            resolved.Scope,
            await currentEmployee.IdAsync(cancellationToken),
            request.Filters,
            asOf,
            cancellationToken);

        // A dataset that declares figures and has nothing to total them is a gap in this
        // class, not a bad request — but refusing is still better than answering with
        // zeroes that look like a company with nobody in it.
        return summary is null
            ? ReportSummaryResult.Failed(ReportOutcome.NotSummarised)
            : ReportSummaryResult.Ok(summary);
    }

    // What a run, an export and a summary all have to establish: that the dataset
    // exists, that this caller may read it, that its filters can be honoured, and how
    // much of it they reach. Shared so the three paths cannot drift — an export that
    // checked less than the screen behind it is a leak, one that checked more is a
    // button that does nothing, and a summary that checked differently is a total
    // covering people whose rows are withheld.
    private async Task<Resolution> ResolveAsync(
        string datasetKey,
        IReadOnlyDictionary<string, string?>? filters,
        CancellationToken cancellationToken)
    {
        ReportDataset? dataset = ReportCatalogue.Find(datasetKey);

        if (dataset is null)
        {
            return new Resolution { Outcome = ReportOutcome.UnknownDataset };
        }

        (AccessLevelPermissions? held, bool isOwner) = await HeldAsync(cancellationToken);

        // The same answer for "no such dataset" and "not yours". The catalogue already
        // says what exists, so a sharper message would only confirm that something the
        // caller cannot read is there.
        if (!ReportCatalogue.CanRead(held, isOwner, dataset))
        {
            return new Resolution { Outcome = ReportOutcome.UnknownDataset };
        }

        // Established before the filter check, because a column this caller cannot see
        // is one they cannot filter on either.
        IReadOnlyList<ReportColumn> visible = ReportCatalogue.Visible(dataset, held, isOwner);

        // Refused, not ignored. A report that quietly drops "department = Engineering"
        // answers a different question from the one asked, and looks right doing it.
        if (ReportCatalogue.UnfilterableColumn(visible, filters) is string offending)
        {
            return new Resolution
            {
                Outcome = ReportOutcome.NotFilterable,
                Column = offending,
            };
        }

        // Resolved here, not handed on raw.
        //
        // A level scoped to "their own department" arrives from the catalogue as
        // OwnDepartment, which means nothing without knowing whose — and nothing
        // downstream knows. EmployeeReach reaches nobody for an unresolved scope, so a
        // department-scoped manager's report came back empty, on the screen and in the
        // file, with no error to say why. On an endpoint the permission handler does this
        // before the controller sees it; a report resolves its scope itself, against the
        // dataset's own module, so it has to do this part too.
        DataScope scope = await scopes.ResolveAsync(
            ReportCatalogue.ScopeFor(held, isOwner, dataset),
            await currentEmployee.IdAsync(cancellationToken),
            cancellationToken);

        return new Resolution
        {
            Outcome = ReportOutcome.Succeeded,
            Dataset = dataset,
            Scope = scope,
            Visible = visible,
        };
    }

    // Dataset is set only when every check passed, so one null test covers all three
    // refusals and a caller cannot read a dataset off a failed resolution.
    private sealed record Resolution
    {
        public required ReportOutcome Outcome { get; init; }

        public ReportDataset? Dataset { get; init; }

        public string? Column { get; init; }

        public DataScope Scope { get; init; } = DataScope.Nothing;

        // The dataset's columns minus any this caller may not see. Resolved here
        // because the gate needs permissions — and an export's worker will not have
        // any, so the result has to travel with the job.
        public IReadOnlyList<ReportColumn> Visible { get; init; } = [];
    }

    private static IReadOnlyDictionary<string, string?> Only(
        IReadOnlyDictionary<string, string?> row,
        IReadOnlyList<ReportColumn> columns)
    {
        Dictionary<string, string?> trimmed = new(StringComparer.Ordinal);

        foreach (ReportColumn column in columns)
        {
            trimmed[column.Key] = row.GetValueOrDefault(column.Key);
        }

        return trimmed;
    }

    private async Task<(AccessLevelPermissions? Held, bool IsOwner)> HeldAsync(
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(requestContext.UserId, out Guid userId))
        {
            return (AccessLevelPermissions.Nothing, false);
        }

        ResolvedPermissions resolved = await permissions.ForAsync(userId, cancellationToken);

        return (resolved.Permissions, resolved.IsOwner);
    }

    // The tenant's own day, so "started this month" means what the company means.
    private async Task<DateOnly> TodayAsync(CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
        }

        // The whole Settings object rather than a field of it: Settings is jsonb behind
        // a value converter and selecting into it does not reach the column. That has
        // been a bug here before.
        TenantSettings? settings = await dbContext.Tenants
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        return TenantClock.DayOf(timeProvider.GetUtcNow(), settings?.TimeZoneId);
    }

    // ── saved definitions ───────────────────────────────────────────────────

    public async Task<IReadOnlyList<SavedReportDto>> SavedAsync(
        bool includeArchived = false,
        CancellationToken cancellationToken = default)
    {
        Guid? me = CurrentUser();

        List<SavedReport> rows = await dbContext.SavedReports
            .AsNoTracking()
            .Where(report => includeArchived || !report.IsArchived)
            .OrderBy(report => report.Name)
            .ToListAsync(cancellationToken);

        (AccessLevelPermissions? held, bool isOwner) = await HeldAsync(cancellationToken);

        // Every schedule in one query rather than one per report. A company with sixty
        // saved reports would otherwise make sixty round trips to tell the list that
        // fifty-eight of them are not scheduled.
        Dictionary<Guid, ReportDeliveryDto> schedules =
            await SchedulesAsync([.. rows.Select(row => row.Id)], cancellationToken);

        List<SavedReportDto> visible = [];

        foreach (SavedReport row in rows)
        {
            // Somebody else's private draft is not theirs to see.
            if (!SavedReports.CanRead(row, me))
            {
                continue;
            }

            ReportDataset? dataset = ReportCatalogue.Find(row.Dataset);

            // A dataset they may not read, or one the catalogue no longer offers. Left
            // out rather than listed and refused on use, for the same reason the
            // catalogue leaves it out: an entry that always comes back forbidden is a
            // menu item the kitchen will not cook.
            if (dataset is null || !ReportCatalogue.CanRead(held, isOwner, dataset))
            {
                continue;
            }

            visible.Add(Describe(row, dataset, me) with
            {
                Schedule = schedules.GetValueOrDefault(row.Id),
            });
        }

        return visible;
    }

    // Every schedule for a set of reports, with recipients resolved, in a handful of
    // queries rather than a handful per report.
    private async Task<Dictionary<Guid, ReportDeliveryDto>> SchedulesAsync(
        IReadOnlyCollection<Guid> savedReportIds,
        CancellationToken cancellationToken)
    {
        if (savedReportIds.Count == 0)
        {
            return [];
        }

        List<ReportDelivery> deliveries = await dbContext.ReportDeliveries
            .AsNoTracking()
            .Where(delivery => savedReportIds.Contains(delivery.SavedReportId))
            .ToListAsync(cancellationToken);

        if (deliveries.Count == 0)
        {
            return [];
        }

        List<Guid> deliveryIds = [.. deliveries.Select(delivery => delivery.Id)];

        List<ReportDeliveryRecipient> recipients = await dbContext.ReportDeliveryRecipients
            .AsNoTracking()
            .Where(row => deliveryIds.Contains(row.DeliveryId))
            .OrderBy(row => row.AddedAt)
            .ToListAsync(cancellationToken);

        Dictionary<Guid, ReportRecipientDto> people = await PeopleAsync(
            [.. recipients.Select(row => row.EmployeeId).Distinct()], cancellationToken);

        return deliveries.ToDictionary(
            delivery => delivery.SavedReportId,
            delivery => new ReportDeliveryDto
            {
                Id = delivery.Id,
                Frequency = delivery.Frequency,
                Format = delivery.Format,
                NextRunOn = delivery.NextRunOn,
                IsPaused = delivery.IsPaused,
                LastRunAt = delivery.LastRunAt,
                Recipients =
                [
                    .. recipients
                        .Where(row => row.DeliveryId == delivery.Id)
                        .Select(row => people.GetValueOrDefault(
                            row.EmployeeId,
                            new ReportRecipientDto
                            {
                                EmployeeId = row.EmployeeId,
                                Name = "Unknown",
                                CanReceive = false,
                            })),
                ],
            });
    }

    // Recipients as names, with whether they can still receive anything.
    //
    // Active employment and an active account are the same two things the delivery runner
    // checks, so what the screen shows is what will actually happen on the first of the
    // month. Shown rather than silently dropped: a schedule that has quietly stopped
    // reaching half its list is the failure nobody sees.
    private async Task<Dictionary<Guid, ReportRecipientDto>> PeopleAsync(
        IReadOnlyCollection<Guid> employeeIds,
        CancellationToken cancellationToken)
    {
        if (employeeIds.Count == 0)
        {
            return [];
        }

        var rows = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employeeIds.Contains(employee.Id))
            .Select(employee => new
            {
                employee.Id,
                Name = employee.FirstName + " " + employee.LastName,
                Employed = EmployeeLifecycle.InPost.Contains(employee.Status),
                HasAccount = dbContext.TenantMemberships.Any(
                    membership => membership.EmployeeId == employee.Id
                        && membership.Status == MembershipStatus.Active),
            })
            .ToListAsync(cancellationToken);

        return rows.ToDictionary(
            row => row.Id,
            row => new ReportRecipientDto
            {
                EmployeeId = row.Id,
                Name = row.Name.Trim(),
                CanReceive = row.Employed && row.HasAccount,
            });
    }

    public async Task<SavedReportResult> SaveAsync(
        Guid? id,
        SavedReportRequest request,
        CancellationToken cancellationToken = default)
    {
        if (SavedReports.Refusal(request.Name) is SavedReportRefusal bad
            && bad != SavedReportRefusal.None)
        {
            return SavedReportResult.Refused(bad);
        }

        Guid? me = CurrentUser();

        // Checked through the same path a run takes, so a saved report is never one
        // nobody can run. An export path that validated differently is how you get a
        // queued report nobody can open; a save path that did is how you get a list
        // full of reports that fail when clicked.
        Resolution resolved = await ResolveAsync(
            request.Dataset, request.Filters, cancellationToken);

        if (resolved.Outcome == ReportOutcome.UnknownDataset)
        {
            return SavedReportResult.Refused(
                SavedReportRefusal.UnknownDataset, request.Dataset);
        }

        if (resolved.Outcome == ReportOutcome.NotFilterable)
        {
            return SavedReportResult.Refused(
                SavedReportRefusal.UnknownColumn, resolved.Column);
        }

        // The columns they actually asked for, narrowed to the ones they may read. An
        // empty list means every visible column, which is what a run already does.
        List<string> columns =
        [
            .. ReportCatalogue.Resolve(resolved.Visible, request.Columns)
                .Select(column => column.Key),
        ];

        string name = request.Name.Trim();

        bool duplicate = await dbContext.SavedReports
            .AnyAsync(
                report => report.Id != id
                    && EF.Functions.ILike(report.Name, EscapedLiteral(name), "\\"),
                cancellationToken);

        if (duplicate)
        {
            return SavedReportResult.Refused(SavedReportRefusal.DuplicateName, name);
        }

        // Compacted rather than stored as sent: the Studio's whitespace is not the
        // company's data, and the cap below should measure the report, not its indenting.
        string? definition = request.Definition is JsonElement sent
            ? JsonSerializer.Serialize(sent, DefinitionJson)
            : null;

        if (definition is not null && definition.Length > SavedReports.LongestDefinition)
        {
            return SavedReportResult.Refused(SavedReportRefusal.DefinitionTooLarge);
        }

        // The other side of the rule ScheduleAsync already applies. A report with a
        // delivery on it holds only filters a delivered file can carry, and until now
        // that bound when the schedule was set and not when the report was edited — so a
        // plain report could be scheduled and then filtered into one the runner skips
        // every month in silence.
        //
        // Only when a schedule exists: a report nobody delivers keeps every filter the
        // Studio can express, which is most of them.
        if (id is Guid scheduled
            && UndeliverableIn(definition) is string lost
            && await dbContext.ReportDeliveries.AnyAsync(
                delivery => delivery.SavedReportId == scheduled, cancellationToken))
        {
            return SavedReportResult.Refused(
                SavedReportRefusal.ScheduledReportNeedsPlainFilters, lost);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        SavedReport row;

        if (id is Guid existing)
        {
            SavedReport? found = await dbContext.SavedReports
                .FirstOrDefaultAsync(report => report.Id == existing, cancellationToken);

            if (found is null)
            {
                return SavedReportResult.NotFound();
            }

            if (!SavedReports.CanWrite(found, me))
            {
                return SavedReportResult.Refused(SavedReportRefusal.NotYours);
            }

            row = found;
        }
        else
        {
            row = new SavedReport
            {
                Id = Guid.NewGuid(),
                Name = name,
                Dataset = request.Dataset,
                CreatedByUserId = me,
                CreatedAt = now,
            };

            dbContext.SavedReports.Add(row);
        }

        row.Name = name;
        row.Description = string.IsNullOrWhiteSpace(request.Description)
            ? null
            : request.Description.Trim();
        row.Dataset = request.Dataset;

        // Replaced rather than mutated, which is this codebase's rule for a jsonb
        // collection: the value comparer serialises, so a replacement registers as a
        // change where an in-place edit does not.
        row.Columns = columns;
        row.Filters = request.Filters is null
            ? []
            : new Dictionary<string, string?>(request.Filters);
        row.Definition = definition;
        row.IsShared = request.IsShared;
        row.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        return SavedReportResult.Ok(Describe(row, resolved.Dataset, me));
    }

    public async Task<SavedReportResult> RemoveSavedAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        SavedReport? row = await dbContext.SavedReports
            .FirstOrDefaultAsync(report => report.Id == id, cancellationToken);

        if (row is null)
        {
            return SavedReportResult.NotFound();
        }

        Guid? me = CurrentUser();

        if (!SavedReports.CanWrite(row, me))
        {
            return SavedReportResult.Refused(SavedReportRefusal.NotYours);
        }

        // Deleted outright: a saved report holds no record of anybody, nothing points
        // at it, and a soft-deleted one would clutter a picker for ever.
        dbContext.SavedReports.Remove(row);

        await dbContext.SaveChangesAsync(cancellationToken);

        return SavedReportResult.Ok(Describe(row, ReportCatalogue.Find(row.Dataset), me));
    }

    public Task<SavedReportResult> SetArchivedAsync(
        Guid id,
        bool archived,
        CancellationToken cancellationToken = default) =>
        FlagAsync(id, row => row.IsArchived = archived, cancellationToken);

    public Task<SavedReportResult> SetTemplateAsync(
        Guid id,
        bool template,
        CancellationToken cancellationToken = default) =>
        FlagAsync(id, row => row.IsTemplate = template, cancellationToken);

    // Archiving and marking as a template are the same operation twice: find it, check
    // the caller may write it, flip one boolean. Written once so the two cannot drift
    // apart on who is allowed to do it.
    private async Task<SavedReportResult> FlagAsync(
        Guid id,
        Action<SavedReport> apply,
        CancellationToken cancellationToken)
    {
        SavedReport? row = await dbContext.SavedReports
            .FirstOrDefaultAsync(report => report.Id == id, cancellationToken);

        if (row is null)
        {
            return SavedReportResult.NotFound();
        }

        Guid? me = CurrentUser();

        if (!SavedReports.CanWrite(row, me))
        {
            return SavedReportResult.Refused(SavedReportRefusal.NotYours);
        }

        apply(row);
        row.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return SavedReportResult.Ok(
            await DescribeAsync(row, ReportCatalogue.Find(row.Dataset), me, cancellationToken));
    }

    // ── scheduled delivery ──────────────────────────────────────────────────

    public async Task<ReportDeliveryResult> ScheduleAsync(
        Guid savedReportId,
        ReportDeliveryRequest request,
        CancellationToken cancellationToken = default)
    {
        SavedReport? report = await dbContext.SavedReports
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == savedReportId, cancellationToken);

        // CanWrite, not CanRead: setting a schedule changes the report. The two are the
        // same rule today, and naming the right one is what keeps this correct if they
        // ever stop being.
        if (report is null || !SavedReports.CanWrite(report, CurrentUser()))
        {
            return ReportDeliveryResult.Failed(ReportDeliveryRefusal.SavedReportNotFound);
        }

        // Out of the way on purpose. A schedule on an archived report would keep
        // delivering something somebody deliberately put aside.
        if (report.IsArchived)
        {
            return ReportDeliveryResult.Failed(ReportDeliveryRefusal.ReportArchived);
        }

        // Asked before the recipients, deliberately: this is a fact about the report
        // rather than about who is on the list, and changing the list would not fix it.
        if (UndeliverableFilter(report) is string undeliverable)
        {
            return ReportDeliveryResult.Refused(
                ReportDeliveryRefusal.ReportHasRicherFilters, undeliverable);
        }

        List<Guid> wanted = [.. request.RecipientEmployeeIds.Distinct()];

        if (ReportDeliveries.Check(wanted) is ReportDeliveryRefusal refusal
            and not ReportDeliveryRefusal.None)
        {
            return ReportDeliveryResult.Failed(refusal);
        }

        // Each recipient has to be an employee here, and to have an account: the file is
        // delivered as a link that needs signing in, so somebody without one would be sent
        // a link they can never open. Refused at setup rather than discovered on the first
        // of the month, when nobody is watching.
        // Two queries for the whole list rather than two per person: fifty recipients would
        // otherwise be a hundred round trips to answer a question about fifty rows.
        Dictionary<Guid, EmployeeStatus> employed = await dbContext.Employees
            .Where(employee => wanted.Contains(employee.Id))
            .ToDictionaryAsync(
                employee => employee.Id, employee => employee.Status, cancellationToken);

        List<Guid> strangers = [.. wanted.Where(id => !employed.ContainsKey(id))];

        if (strangers.Count > 0)
        {
            return ReportDeliveryResult.Failed(
                ReportDeliveryRefusal.UnknownRecipient, strangers[0]);
        }

        // In post, not merely on file. Somebody who has not started or who has left has a
        // row and may still have an account, so without this they were accepted here and
        // skipped by the runner — a schedule that looked right and delivered to fewer
        // people than it listed.
        List<Guid> gone =
        [
            .. wanted.Where(id => !EmployeeLifecycle.InPost.Contains(employed[id])),
        ];

        if (gone.Count > 0)
        {
            return ReportDeliveryResult.Failed(
                ReportDeliveryRefusal.RecipientNotInPost, gone[0]);
        }

        HashSet<Guid> withAccounts =
        [
            .. await dbContext.TenantMemberships
                .Where(membership => membership.EmployeeId != null
                    && wanted.Contains(membership.EmployeeId.Value)
                    && membership.Status == MembershipStatus.Active)
                .Select(membership => membership.EmployeeId!.Value)
                .ToListAsync(cancellationToken),
        ];

        List<Guid> accountless = [.. wanted.Where(id => !withAccounts.Contains(id))];

        if (accountless.Count > 0)
        {
            return ReportDeliveryResult.Failed(
                ReportDeliveryRefusal.RecipientHasNoAccount, accountless[0]);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        DateOnly today = await TodayAsync(cancellationToken);

        ReportDelivery? delivery = await dbContext.ReportDeliveries
            .FirstOrDefaultAsync(row => row.SavedReportId == savedReportId, cancellationToken);

        if (delivery is null)
        {
            delivery = new ReportDelivery
            {
                Id = Guid.NewGuid(),
                TenantId = report.TenantId,
                SavedReportId = savedReportId,
                CreatedByUserId = CurrentUser(),
                CreatedAt = now,
            };

            dbContext.ReportDeliveries.Add(delivery);
        }

        // Recomputed whenever the frequency changes, and left alone when it does not —
        // editing the recipient list of a monthly report should not push its next run
        // into next month.
        if (delivery.Frequency != request.Frequency || delivery.NextRunOn == default)
        {
            delivery.NextRunOn = ReportDeliveries.NextRun(request.Frequency, today);
        }

        delivery.Frequency = request.Frequency;
        delivery.Format = request.Format;
        delivery.IsPaused = request.IsPaused;
        delivery.UpdatedAt = now;

        // Replaced whole rather than diffed. The list is short, it arrives whole from the
        // screen, and a diff is three ways to get a stale row wrong.
        dbContext.ReportDeliveryRecipients.RemoveRange(
            dbContext.ReportDeliveryRecipients.Where(row => row.DeliveryId == delivery.Id));

        foreach (Guid employeeId in wanted)
        {
            dbContext.ReportDeliveryRecipients.Add(new ReportDeliveryRecipient
            {
                Id = Guid.NewGuid(),
                TenantId = report.TenantId,
                DeliveryId = delivery.Id,
                EmployeeId = employeeId,
                AddedAt = now,
            });
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        return ReportDeliveryResult.Ok(await DeliveryAsync(savedReportId, cancellationToken));
    }

    public async Task<ReportDeliveryResult> UnscheduleAsync(
        Guid savedReportId,
        CancellationToken cancellationToken = default)
    {
        SavedReport? report = await dbContext.SavedReports
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == savedReportId, cancellationToken);

        if (report is null || !SavedReports.CanWrite(report, CurrentUser()))
        {
            return ReportDeliveryResult.Failed(ReportDeliveryRefusal.SavedReportNotFound);
        }

        ReportDelivery? delivery = await dbContext.ReportDeliveries
            .FirstOrDefaultAsync(row => row.SavedReportId == savedReportId, cancellationToken);

        if (delivery is null)
        {
            // Already unscheduled. The caller asked for there to be no schedule and there
            // is none, so this succeeded.
            return ReportDeliveryResult.Ok();
        }

        dbContext.ReportDeliveryRecipients.RemoveRange(
            dbContext.ReportDeliveryRecipients.Where(row => row.DeliveryId == delivery.Id));

        dbContext.ReportDeliveries.Remove(delivery);

        await dbContext.SaveChangesAsync(cancellationToken);

        return ReportDeliveryResult.Ok();
    }

    // The schedule on one report. Delegates to the batch helper so a single read and the
    // list cannot drift apart on what a recipient's "can receive" means.
    private async Task<ReportDeliveryDto?> DeliveryAsync(
        Guid savedReportId,
        CancellationToken cancellationToken) =>
        (await SchedulesAsync([savedReportId], cancellationToken))
            .GetValueOrDefault(savedReportId);

    // The first filter a delivered file could not honour, or null when it can honour them
    // all. Named rather than counted, so the panel can say which filter has to change.
    //
    // Shared by the schedule and the runner: the report can be edited after a schedule is
    // set, so the check cannot live only at setup — see ReportDeliveryRunner, which skips
    // rather than sending a file that answers a different question from the report.
    internal static string? UndeliverableFilter(SavedReport report) =>
        UndeliverableIn(report.Definition);

    // The same question of a definition that is not on a row yet, which is what a save
    // has: the point of asking is to refuse before it is stored.
    private static string? UndeliverableIn(string? definition)
    {
        (IReadOnlyList<ReportFilterClause> clauses, ReportFilterMatch match) =
            ReportDefinitionJson.Read(definition);

        return ReportFilters.CannotBeDelivered(clauses, match) is [string first, ..]
            ? first
            : null;
    }

    private static readonly JsonSerializerOptions DefinitionJson = new(JsonSerializerDefaults.Web);

    // Back out as the object that went in, so the Studio does not parse a string. A row
    // whose jsonb somebody hand-edited into something unparseable reads as no definition
    // rather than throwing: a broken display setting should not make the report
    // unopenable, and the columns and filters beside it are still good.
    private static JsonElement? ReadDefinition(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
        {
            return null;
        }

        try
        {
            return JsonDocument.Parse(stored).RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static SavedReportDto Describe(
        SavedReport row,
        ReportDataset? dataset,
        Guid? viewerUserId) => new()
        {
            Id = row.Id,
            Name = row.Name,
            Description = row.Description,
            Dataset = row.Dataset,
            DatasetLabel = dataset?.Label,
            Columns = [.. row.Columns],
            Filters = new Dictionary<string, string?>(row.Filters),
            Definition = ReadDefinition(row.Definition),
            IsShared = row.IsShared,
            IsArchived = row.IsArchived,
            IsTemplate = row.IsTemplate,
            IsMine = viewerUserId is Guid me && row.CreatedByUserId == me,
            CreatedAt = row.CreatedAt,
            UpdatedAt = row.UpdatedAt == row.CreatedAt ? null : row.UpdatedAt,
        };

    // The same, with the schedule attached. A second query per report, which is why the
    // list below fetches every schedule in one go instead of calling this per row.
    private async Task<SavedReportDto> DescribeAsync(
        SavedReport row,
        ReportDataset? dataset,
        Guid? viewerUserId,
        CancellationToken cancellationToken) =>
        Describe(row, dataset, viewerUserId) with
        {
            Schedule = await DeliveryAsync(row.Id, cancellationToken),
        };

    private Guid? CurrentUser() =>
        Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null;

    // A literal, not a pattern: a report called "Q1_2026" must not match "Q1x2026".
    private static string EscapedLiteral(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
}
