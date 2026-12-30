using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Motee.Application.Auth;
using Motee.Application.Branches;
using Motee.Application.Common;
using Motee.Application.Employees;
using Motee.Application.Exports;
using Motee.Application.Notifications;
using Motee.Application.Reports;
using Motee.Application.Tenancy;
using Motee.Domain.Authorization;
using Motee.Domain.Branches;
using Motee.Domain.Exports;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Exports;

// Runs on the background worker. Pages the query rather than materialising every row,
// so exporting 5,000 people does not hold the whole set in memory at once.
internal sealed class ExportRunner(
    MoteeDbContext dbContext,
    IEmployeeService employees,
    Reports.ReportRowProviders reports,
    IBranchFiguresService figures,
    IFileStorage storage,
    IEmailDispatcher email,
    Common.AppLinks links,
    TimeProvider timeProvider,
    ILogger<ExportRunner> logger) : IExportRunner
{
    private const int PageSize = 5_000;

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    public async Task RunAsync(Guid exportId, CancellationToken cancellationToken = default)
    {
        // No request, so no tenant — the filter would hide the job from its own
        // worker. The tenant is read from the row, then made ambient for everything
        // after, which is what lets the employee query see anything at all.
        ExportJob? job = await dbContext.ExportJobs
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(candidate => candidate.Id == exportId, cancellationToken);

        if (job is null)
        {
            logger.LogWarning("Export {ExportId} no longer exists; nothing to run.", exportId);
            return;
        }

        using IDisposable tenant = AmbientTenant.Use(job.TenantId);

        try
        {
            job.Status = ExportStatus.Running;
            await dbContext.SaveChangesAsync(cancellationToken);

            Built built = await BuildAsync(job, cancellationToken);

            DateTimeOffset now = timeProvider.GetUtcNow();

            // The extension and the content type come from what was actually written,
            // not from a constant: a .csv holding JSON opens as one long broken row.
            string fileName =
                $"{built.Subject}-{now:yyyy-MM-dd-HHmm}.{Extension(built.Format)}";

            string key = $"exports/{job.TenantId:N}/{job.Id:N}/{fileName}";

            await using (MemoryStream content = new(built.Bytes))
            {
                await storage.SaveAsync(
                    key, content, ContentType(built.Format), cancellationToken);
            }

            int rows = built.Rows;

            job.Status = ExportStatus.Completed;
            job.RowCount = rows;
            job.FileKey = key;
            job.FileName = fileName;
            job.CompletedAt = now;
            job.ExpiresAt = ExportPolicy.ExpiresAt(now);

            await dbContext.SaveChangesAsync(cancellationToken);

            await NotifyAsync(job, cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Export {ExportId} failed.", exportId);

            job.Status = ExportStatus.Failed;

            // The message only. A stack trace is noise to the person who asked for a
            // spreadsheet, and detail to anyone else.
            job.Error = exception.Message;
            job.CompletedAt = timeProvider.GetUtcNow();

            await dbContext.SaveChangesAsync(CancellationToken.None);

            // Rethrown so Hangfire records the failure and applies its retry policy.
            throw;
        }
    }

    // Which kind of export this is. The kind was decided when the job was queued and
    // the two filter shapes are not interchangeable: deserialising a report job as an
    // employee one would leave Scope at its default rather than failing, and an export
    // with the wrong scope is the one failure that must not be quiet.
    private async Task<Built> BuildAsync(
        ExportJob job,
        CancellationToken cancellationToken) =>
        job.Kind switch
        {
            ExportService.BranchReportKind => await BuildBranchReportAsync(job, cancellationToken),
            _ => job.Kind.StartsWith(ExportService.ReportKindPrefix, StringComparison.Ordinal)
                ? await BuildReportAsync(job, cancellationToken)
                : await BuildEmployeesAsync(job, cancellationToken),
        };

    // A branch KPI summary: one row per branch the recipient reaches, a column per
    // indicator the schedule asked for, and the company's own together-row at the foot.
    //
    // Through the same figures engine the screen reads, under the recipient's own scope
    // as it was resolved when the send was queued. A branch manager's copy has their
    // branches in it and nobody else's, which is the whole reason the scope travels with
    // the job.
    private async Task<Built> BuildBranchReportAsync(
        ExportJob job,
        CancellationToken cancellationToken)
    {
        BranchReportExportFilters filters =
            JsonSerializer.Deserialize<BranchReportExportFilters>(job.Filters, SerializerOptions)!;

        BranchFiguresResult result = await figures.FiguresAsync(
            new BranchFiguresRequest
            {
                BranchIds = filters.BranchIds,
                Ranges = [new FigureRangeRequest { Start = filters.From, End = filters.To }],
            },
            Viewer.Of(filters.Scope, filters.ViewerEmployeeId),
            cancellationToken);

        // Thrown rather than written empty, matching the report path. A refusal here can
        // only mean a branch was deleted between queueing and running, and a file of
        // nothing but a header would look like an answer.
        if (!result.Succeeded)
        {
            throw new InvalidOperationException(
                $"Branch report could not be built: {result.Refusal}.");
        }

        BranchFigurePeriodDto period = result.Figures!.Ranges[0];

        // The indicators the schedule asked for, in the enum's own order so two sends of
        // the same report have their columns in the same places.
        List<BranchKpi> kpis =
        [
            .. Enum.GetValues<BranchKpi>().Where(kpi => filters.Kpis.Contains(kpi)),
        ];

        List<string> header = ["Branch", "Headcount", "Tasks completed"];
        header.AddRange(kpis.Select(Label));
        header.Add("Score");

        List<IReadOnlyList<string?>> rows =
        [
            .. period.Branches.Select(branch => Line(branch, branch.BranchName, kpis)),

            // The company together, from everybody's records rather than the mean of the
            // rows above: a branch of two and a branch of two hundred do not contribute
            // equally, and an average of the two rates says they do.
            Line(period.Together, "All branches", kpis),
        ];

        string subject = $"branch-report-{filters.PeriodLabel}"
            .Replace(' ', '-')
            .Replace('–', '-');

        return filters.Format == BranchReportFormat.Xlsx
            ? new Built
            {
                Bytes = ReportWorkbookWriter.WriteRows(filters.PeriodLabel, header, rows),
                Rows = rows.Count,
                Subject = subject,
                Format = ReportExportFormat.Xlsx,
            }
            : Built.Text(
                Delimited(header, rows), rows.Count, subject, ReportExportFormat.Csv);
    }

    // One branch's line. Null where an indicator has no records behind it, which is not
    // nought: a branch with no tasks has no completion rate, and a nought would rank it
    // last for having nothing to do.
    private static IReadOnlyList<string?> Line(
        BranchFigureRowDto row,
        string? name,
        IReadOnlyList<BranchKpi> kpis)
    {
        List<string?> line =
        [
            name ?? "Unnamed branch",
            row.Headcount.ToString(CultureInfo.InvariantCulture),
            row.TasksCompleted.ToString(CultureInfo.InvariantCulture),
        ];

        line.AddRange(kpis.Select(kpi =>
            row.Values.GetValueOrDefault(kpi)?.ToString(CultureInfo.InvariantCulture)));

        line.Add(row.Score?.ToString(CultureInfo.InvariantCulture));

        return line;
    }

    // Spaced out from the enum, because the recipient reads this one and "SicknessRate"
    // is not a column heading anybody wrote.
    private static string Label(BranchKpi kpi) => kpi switch
    {
        BranchKpi.TaskCompletion => "Task completion %",
        BranchKpi.OverdueTasks => "Overdue tasks",
        BranchKpi.Attendance => "Attendance %",
        BranchKpi.Punctuality => "Punctuality %",
        BranchKpi.Training => "Training %",
        BranchKpi.Compliance => "Compliance %",
        BranchKpi.SicknessRate => "Sickness %",
        BranchKpi.Issues => "Open issues",
        BranchKpi.Staffing => "Staffing %",
        BranchKpi.Rating => "Rating",
        _ => kpi.ToString(),
    };

    private static string Delimited(
        IReadOnlyList<string> header,
        IReadOnlyList<IReadOnlyList<string?>> rows)
    {
        StringBuilder csv = new();

        csv.AppendLine(string.Join(',', header.Select(Quoted)));

        foreach (IReadOnlyList<string?> row in rows)
        {
            csv.AppendLine(string.Join(',', row.Select(cell => Quoted(cell ?? string.Empty))));
        }

        return csv.ToString();
    }

    // Quoted whatever it holds. A branch called "Ikeja, Lagos" splits a line otherwise,
    // and a figure that is already safe is no worse for the quotes.
    private static string Quoted(string value) =>
        $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    // One finished export: the bytes, how many rows went into them, what to call the
    // file and which format it actually is.
    //
    // Bytes rather than a string, because a workbook is not text. A string body meant
    // every format had to be something UTF-8 could hold, which is what kept xlsx out.
    private sealed record Built
    {
        public required byte[] Bytes { get; init; }

        public required int Rows { get; init; }

        public required string Subject { get; init; }

        public ReportExportFormat Format { get; init; } = ReportExportFormat.Csv;

        public static Built Text(string body, int rows, string subject, ReportExportFormat format) =>
            new()
            {
                Bytes = Encoding.UTF8.GetBytes(body),
                Rows = rows,
                Subject = subject,
                Format = format,
            };
    }

    // No discard arm: adding a format breaks the build here rather than quietly producing
    // a .csv holding something that is not CSV, which opens as one long broken row.
    // CS8524 — the "somebody cast an int" case — is the only reason a discard would
    // otherwise be required, and a format only ever arrives through the enum.
#pragma warning disable CS8524
    private static string Extension(ReportExportFormat format) => format switch
    {
        ReportExportFormat.Json => "json",
        ReportExportFormat.Xlsx => "xlsx",
        ReportExportFormat.Csv => "csv",
    };

    private static string ContentType(ReportExportFormat format) => format switch
    {
        ReportExportFormat.Json => "application/json",
        ReportExportFormat.Xlsx =>
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ReportExportFormat.Csv => "text/csv",
    };
#pragma warning restore CS8524

    private async Task<Built> BuildEmployeesAsync(
        ExportJob job,
        CancellationToken cancellationToken)
    {
        EmployeeExportFilters filters =
            JsonSerializer.Deserialize<EmployeeExportFilters>(job.Filters, SerializerOptions)!;

        (string csv, int rows) = await BuildCsvAsync(filters, cancellationToken);

        // The employee export predates the format option and has no column catalogue
        // behind it, so it stays CSV.
        return Built.Text(csv, rows, ExportService.EmployeesKind, ReportExportFormat.Csv);
    }

    // One dataset at a time through the same provider the on-screen report reads, so a
    // spreadsheet and the grid it was exported from cannot disagree.
    //
    // The scope comes off the job rather than from a permission check: there is no user
    // here to check. See ReportExportFilters.
    private async Task<Built> BuildReportAsync(
        ExportJob job,
        CancellationToken cancellationToken)
    {
        ReportExportFilters filters =
            JsonSerializer.Deserialize<ReportExportFilters>(job.Filters, SerializerOptions)!;

        // Thrown rather than written empty. A dataset can only vanish between queueing
        // and running if it was removed from the catalogue in a deploy, and a file of
        // nothing but a header would look like an answer.
        ReportDataset dataset = ReportCatalogue.Find(filters.Dataset)
            ?? throw new InvalidOperationException(
                $"Report dataset '{filters.Dataset}' no longer exists.");

        // Over the dataset's columns, because the stored keys are already the gated
        // subset — resolving cannot widen them, and anything no longer in the catalogue
        // is dropped.
        IReadOnlyList<ReportColumn> columns =
            ReportCatalogue.Resolve(dataset.Columns, filters.Columns);

        // The tenant's own today, for the columns derived against it — age and tenure.
        // Taken from the job's tenant rather than UTC, because a company in Lagos
        // exporting at 23:30 UTC is already on tomorrow.
        DateOnly asOf = await TodayAsync(job.TenantId, cancellationToken);

        // Collected once, then written in whichever shape was asked for. The paging is
        // the expensive part and it is the same either way, so the format is a choice
        // about the last step rather than two readers.
        List<IReadOnlyDictionary<string, string?>> all = [];

        int page = 1;

        while (true)
        {
            PagedResult<IReadOnlyDictionary<string, string?>> result = await reports.RowsAsync(
                dataset,
                filters.Scope,
                filters.ViewerEmployeeId,
                filters.Filters,
                new PagedQuery { Page = page, PageSize = PageSize },
                asOf,
                cancellationToken);

            all.AddRange(result.Items);

            if (!result.HasNextPage)
            {
                break;
            }

            page++;
        }

        // The last step, and the only one the format changes. Collecting the rows is the
        // expensive part and it is the same whichever file comes out, so this is a choice
        // about how to write them rather than two readers that could disagree.
        return filters.Format switch
        {
            ReportExportFormat.Xlsx => new Built
            {
                // The dataset's label, not its key: a workbook tab reading "Employees /
                // Headcount" is the name on the screen it came from, and the writer makes
                // it legal for Excel.
                Bytes = ReportWorkbookWriter.Write(dataset.Label, columns, all),
                Rows = all.Count,
                Subject = dataset.Key,
                Format = filters.Format,
            },

            ReportExportFormat.Json =>
                Built.Text(Json(all, columns), all.Count, dataset.Key, filters.Format),

            _ => Built.Text(Csv(all, columns), all.Count, dataset.Key, filters.Format),
        };
    }

    private static string Csv(
        IReadOnlyList<IReadOnlyDictionary<string, string?>> rows,
        IReadOnlyList<ReportColumn> columns)
    {
        StringBuilder csv = new();

        csv.Append(ReportCsvWriter.Header(columns));

        foreach (IReadOnlyDictionary<string, string?> row in rows)
        {
            csv.Append(ReportCsvWriter.Row(row, columns));
        }

        return csv.ToString();
    }

    // One array, a record per row, keyed by the column key rather than its header: a
    // JSON export is read by code, and a key is stable where a header is wording.
    //
    // Cells stay strings, as they are everywhere else in reporting. Guessing types here
    // would make the same column a number in one export and a string in the next,
    // depending on whether a row happened to be empty.
    private static string Json(
        IReadOnlyList<IReadOnlyDictionary<string, string?>> rows,
        IReadOnlyList<ReportColumn> columns) =>
        JsonSerializer.Serialize(
            rows.Select(row => columns.ToDictionary(
                column => column.Key,
                column => row.GetValueOrDefault(column.Key))),
            SerializerOptions);

    // By id, because tenants are not themselves tenant-scoped and there is no request
    // here to make one ambient for this read.
    //
    // Settings is fetched whole rather than projected to its time zone: it is jsonb
    // behind a value converter, and selecting into a field of it does not reach the
    // column. That has been a bug elsewhere in this codebase.
    private async Task<DateOnly> TodayAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        TenantSettings? settings = await dbContext.Tenants
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        return TenantClock.DayOf(timeProvider.GetUtcNow(), settings?.TimeZoneId);
    }

    private async Task<(string Csv, int Rows)> BuildCsvAsync(
        EmployeeExportFilters filters,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ExportColumn> columns = EmployeeExportColumns.Resolve(filters.Columns);

        StringBuilder csv = new();
        csv.Append(EmployeeCsvWriter.Header(columns));

        int page = 1;
        int rows = 0;

        while (true)
        {
            PagedResult<EmployeeListItemDto> result = await employees.ListAsync(
                new EmployeeQuery
                {
                    Scope = filters.Scope,
                    ViewerEmployeeId = filters.ViewerEmployeeId,
                    Search = filters.Search,
                    DepartmentId = filters.DepartmentId,
                    Status = filters.Status,
                    EmploymentType = filters.EmploymentType,
                    WorkMode = filters.WorkMode,
                    StartedFrom = filters.StartedFrom,
                    StartedTo = filters.StartedTo,
                    Page = page,
                    PageSize = PageSize,
                },
                cancellationToken);

            foreach (EmployeeListItemDto employee in result.Items)
            {
                csv.Append(EmployeeCsvWriter.Row(employee, columns));
                rows++;
            }

            if (!result.HasNextPage)
            {
                break;
            }

            page++;
        }

        return (csv.ToString(), rows);
    }

    private async Task NotifyAsync(ExportJob job, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(job.RequestedByEmail))
        {
            return;
        }

        // A scheduled delivery is a different mail, and the difference is the link.
        //
        // Somebody who asked for an export thirty seconds ago gets a signed link straight
        // to storage, below — they will click it now, and it is their own data. A report
        // that arrives unasked on the first of the month is forwarded, filed and read on
        // phones, and a signed link works for anybody the mail reaches. So this one points
        // into the app: the recipient signs in and mints their own download, scoped to
        // them by RequestedByUserId.
        if (job.ReportDeliveryId is not null)
        {
            email.Send(job.RequestedByEmail, new ScheduledReportReadyEmail
            {
                ReportName = job.ReportName ?? "Your report",
                RowCount = job.RowCount,
                ReportsUrl = links.ScheduledReport(job.Id),
                AvailableUntil = job.ExpiresAt!.Value,
            });

            return;
        }

        // The link goes straight to storage, so the recipient downloads without
        // coming back through the app. It carries its own signature and expires;
        // anyone the mail is forwarded to can use it until then.
        string url = await storage.GetDownloadUrlAsync(
            job.FileKey!, ExportPolicy.LinkLifetime, job.FileName, cancellationToken);

        email.Send(job.RequestedByEmail, new ExportReadyEmail
        {
            RowCount = job.RowCount,
            DownloadUrl = url,
            LinkLifetime = ExportPolicy.LinkLifetime,

            // Set alongside Status = Completed, and this only runs for a completed job.
            AvailableUntil = job.ExpiresAt!.Value,
        });
    }
}
