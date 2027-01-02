using System.Text.Json;
using Motee.Application.Common;
using Motee.Domain.Reports;

namespace Motee.Application.Reports;

// Running a report over one of the declared datasets.
//
// The catalogue beside this explains why it is a catalogue and not a query builder.
// What matters here is the shape of a result: a table of rows keyed by column, which is
// what a grid wants and what a CSV is — not a typed DTO per dataset, because the point
// is that one screen draws any of them.
public interface IReportService
{
    // Everything the caller may report on, with its columns and how many records it
    // currently holds.
    //
    // Datasets they cannot read are left out rather than listed and refused on use: a
    // catalogue offering a report that always comes back forbidden is a menu with
    // dishes the kitchen will not cook.
    Task<IReadOnlyList<ReportDatasetDto>> DatasetsAsync(
        CancellationToken cancellationToken = default);

    // A page of rows. Columns and filters are checked against the dataset, so an
    // unknown column is dropped and an unfilterable one is refused — quietly ignoring
    // a filter would answer a different question from the one asked.
    Task<ReportRunResult> RunAsync(
        ReportRunRequest request,
        CancellationToken cancellationToken = default);

    // The same report as a file, queued rather than read.
    //
    // Here rather than on the exports service because the decision an export needs is
    // the one this service makes: which datasets exist, whether the caller may read
    // this one, whether its filters can be honoured, and — the part that cannot be
    // deferred — how much of it they may see. A controller cannot supply that last
    // answer, and the worker that writes the file is past the point of being able to
    // ask. See ReportExportFilters.
    //
    // Refuses exactly what RunAsync refuses, through the same checks. An export path
    // that validated differently is how you get a queued report nobody can open.
    Task<ReportExportResult> ExportAsync(
        ReportExportRequest request,
        CancellationToken cancellationToken = default);

    // The same report's figures, added up per department and for the company, with no
    // rows.
    //
    // Here rather than on a separate endpoint per breakdown because the part that is
    // hard is not the arithmetic: it is establishing which dataset, whether the caller
    // may read it, whether its filters hold and how much of it they reach — and that is
    // ResolveAsync, which all three verbs share. A summary resolved anywhere else would
    // be a second answer to those four questions, and the one that drifts is a report
    // whose totals cover people its rows do not.
    //
    // Takes the same filters as the run. A total that ignored a filter the grid applied
    // would be the thing this exists to prevent: a figure above a table that disagrees
    // with the table.
    Task<ReportSummaryResult> SummariseAsync(
        ReportSummaryRequest request,
        CancellationToken cancellationToken = default);

    // ── saved definitions ───────────────────────────────────────────────────

    // A report somebody asked for once and wants to ask again — the definition, never
    // the rows. Storing the answer would mean a report that was true in March still
    // reads as March in December.
    //
    // Datasets the caller may not read are left out, for the same reason the catalogue
    // leaves them out: a saved report that always comes back forbidden is a menu item
    // the kitchen will not cook.
    Task<IReadOnlyList<SavedReportDto>> SavedAsync(
        bool includeArchived = false,
        CancellationToken cancellationToken = default);

    Task<SavedReportResult> SaveAsync(
        Guid? id,
        SavedReportRequest request,
        CancellationToken cancellationToken = default);

    Task<SavedReportResult> RemoveSavedAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    // Out of the way, not gone. An archived report is left out of the list, cannot be
    // scheduled, and still runs if somebody opens it — a report that refuses to run is a
    // deleted report with extra steps, and the figures behind an old report are often the
    // only record of how a number was arrived at.
    Task<SavedReportResult> SetArchivedAsync(
        Guid id,
        bool archived,
        CancellationToken cancellationToken = default);

    // Marks a saved report as a starting point. Templates are copied into a new report
    // when somebody picks one, never run or scheduled in place.
    Task<SavedReportResult> SetTemplateAsync(
        Guid id,
        bool template,
        CancellationToken cancellationToken = default);

    // ── scheduled delivery ──────────────────────────────────────────────────

    // Sets or replaces the schedule on a saved report. One per report, so this is an
    // upsert rather than an add: the Studio models the schedule as a single nullable
    // object, and a second row would be a second answer to "when does this go out".
    Task<ReportDeliveryResult> ScheduleAsync(
        Guid savedReportId,
        ReportDeliveryRequest request,
        CancellationToken cancellationToken = default);

    // Removes the schedule. The report stays.
    Task<ReportDeliveryResult> UnscheduleAsync(
        Guid savedReportId,
        CancellationToken cancellationToken = default);
}

public sealed record ReportDeliveryRequest
{
    public required DeliveryFrequency Frequency { get; init; }

    public ReportFileFormat Format { get; init; } = ReportFileFormat.Xlsx;

    // Employees, not email addresses. Each recipient receives the report under their own
    // permissions, and an address on its own has none — it is a stranger holding somebody
    // else's salary report.
    public required IReadOnlyList<Guid> RecipientEmployeeIds { get; init; }

    // Stopped without being deleted, so a report paused for August does not have to be
    // rebuilt in September.
    public bool IsPaused { get; init; }
}

public sealed record ReportDeliveryDto
{
    public required Guid Id { get; init; }

    public required DeliveryFrequency Frequency { get; init; }

    public required ReportFileFormat Format { get; init; }

    // The company's own day, not UTC: a monthly report due on the first has to go out on
    // the first where the company is.
    public required DateOnly NextRunOn { get; init; }

    public required bool IsPaused { get; init; }

    public DateTimeOffset? LastRunAt { get; init; }

    public required IReadOnlyList<ReportRecipientDto> Recipients { get; init; }
}

public sealed record ReportRecipientDto
{
    public required Guid EmployeeId { get; init; }

    public required string Name { get; init; }

    // Whether they can still receive it. False once somebody has left or lost their
    // account, and shown rather than silently dropped: a schedule that has quietly
    // stopped reaching half its list is the failure nobody sees.
    public required bool CanReceive { get; init; }
}

public sealed record ReportDeliveryResult
{
    public required ReportDeliveryRefusal Refusal { get; init; }

    public ReportDeliveryDto? Delivery { get; init; }

    // The recipient that was refused, where naming one helps. Null otherwise.
    public Guid? RecipientEmployeeId { get; init; }

    // The column a refusal is about, where the problem is a column rather than a person:
    // the filter the delivered file could not have honoured. Null otherwise.
    public string? Offending { get; init; }

    public bool Succeeded => Refusal == ReportDeliveryRefusal.None;

    public static ReportDeliveryResult Failed(
        ReportDeliveryRefusal refusal, Guid? recipient = null) =>
        new() { Refusal = refusal, RecipientEmployeeId = recipient };

    public static ReportDeliveryResult Refused(
        ReportDeliveryRefusal refusal, string? offending) =>
        new() { Refusal = refusal, Offending = offending };

    public static ReportDeliveryResult Ok(ReportDeliveryDto? delivery = null) =>
        new() { Refusal = ReportDeliveryRefusal.None, Delivery = delivery };
}

public sealed record SavedReportRequest
{
    public required string Name { get; init; }

    public string? Description { get; init; }

    public required string Dataset { get; init; }

    public IReadOnlyList<string>? Columns { get; init; }

    public IReadOnlyDictionary<string, string?>? Filters { get; init; }

    // The report screen's own setup — grouping, aggregates, renamed columns, calculated
    // fields, the other filter operators, sort, output type. Stored as sent and never
    // read here; see SavedReport.Definition. Null from the plainer Build Custom Report
    // path, which sends columns and filters only.
    public JsonElement? Definition { get; init; }

    public bool IsShared { get; init; } = true;
}

public sealed record SavedReportDto
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    public required string Dataset { get; init; }

    // The dataset's own label, so the list reads as "Employees" rather than
    // "employees".
    public string? DatasetLabel { get; init; }

    public required IReadOnlyList<string> Columns { get; init; }

    public required IReadOnlyDictionary<string, string?> Filters { get; init; }

    // Returned as the object that went in, not as an escaped string, so the Studio
    // reads it back without a second parse. Null on a report saved without one.
    public JsonElement? Definition { get; init; }

    public required bool IsShared { get; init; }

    // Out of the way, not gone. Archived reports are left out of the list unless asked
    // for, and cannot be scheduled.
    public required bool IsArchived { get; init; }

    // A starting point rather than a report: copied into a new one when picked, never run
    // or scheduled in place.
    public required bool IsTemplate { get; init; }

    // The schedule, if it has one. Null for the great majority, which are run by hand.
    public ReportDeliveryDto? Schedule { get; init; }

    // Whether the caller wrote it, which is what the screen needs to decide between
    // "your draft" and "shared by somebody".
    public required bool IsMine { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }
}

// Its own outcome rather than ReportOutcome: a saved definition can fail in ways a run
// cannot — a name already taken, somebody else's private draft — and borrowing
// NotFilterable to mean "duplicate name" is the kind of reuse that makes a refusal read
// as the wrong problem.
public enum SavedReportOutcome
{
    Succeeded,
    NotFound,
    Refused,
}

public sealed record SavedReportResult
{
    public required SavedReportOutcome Outcome { get; init; }

    public SavedReportDto? Report { get; init; }

    public SavedReportRefusal Refusal { get; init; }

    // Which column or dataset was refused, so the message can name it.
    public string? Offending { get; init; }

    public bool Succeeded => Outcome == SavedReportOutcome.Succeeded;

    public static SavedReportResult NotFound() =>
        new() { Outcome = SavedReportOutcome.NotFound };

    public static SavedReportResult Refused(
        SavedReportRefusal refusal,
        string? offending = null) =>
        new()
        {
            Outcome = SavedReportOutcome.Refused,
            Refusal = refusal,
            Offending = offending,
        };

    public static SavedReportResult Ok(SavedReportDto report) =>
        new() { Outcome = SavedReportOutcome.Succeeded, Report = report };
}

public enum ReportOutcome
{
    Succeeded,

    // No dataset by that key, or one the caller may not read. The same answer to both:
    // the catalogue already says what exists, so there is nothing to learn from a
    // sharper message.
    UnknownDataset,

    // A filter naming a column the dataset does not offer, or offers but cannot narrow
    // on. Named in the refusal, so whoever sent it knows which one.
    NotFilterable,

    // A summary was asked for on a dataset that declares no figures. Its own outcome
    // rather than UnknownDataset: the dataset is real and the caller may read its rows,
    // so telling them it does not exist would send somebody hunting for a typo.
    NotSummarised,
}

public sealed record ReportRunRequest : PagedQuery
{
    public required string Dataset { get; init; }

    // Omitted means every column the dataset offers.
    public IReadOnlyList<string>? Columns { get; init; }

    // Column key to value, matched case-insensitively and as a contains for text.
    // Exact for everything else, because a partial number or date is not a filter
    // anybody means.
    public IReadOnlyDictionary<string, string?>? Filters { get; init; }
}

// No paging, deliberately. An export is the whole result, and a Page of 3 on a request
// for a file would be a trap: it would succeed and hand back a job whose spreadsheet
// was missing most of the company.
public sealed record ReportExportRequest
{
    public required string Dataset { get; init; }

    public IReadOnlyList<string>? Columns { get; init; }

    public IReadOnlyDictionary<string, string?>? Filters { get; init; }

    // CSV unless asked otherwise, which is what every client sending no format today
    // already gets.
    public ReportExportFormat Format { get; init; } = ReportExportFormat.Csv;
}

public sealed record ReportExportResult
{
    public required ReportOutcome Outcome { get; init; }

    // The queued job, for polling or for /exports/mine. Null on a refusal, and nothing
    // is queued in that case — a failed export row would sit in somebody's list
    // claiming a file exists.
    public Exports.ExportJobDto? Job { get; init; }

    public string? Column { get; init; }

    public bool Succeeded => Outcome == ReportOutcome.Succeeded;

    public static ReportExportResult Failed(ReportOutcome outcome, string? column = null) =>
        new() { Outcome = outcome, Column = column };

    public static ReportExportResult Ok(Exports.ExportJobDto job) =>
        new() { Outcome = ReportOutcome.Succeeded, Job = job };
}

public sealed record ReportRunResult
{
    public required ReportOutcome Outcome { get; init; }

    public ReportTableDto? Table { get; init; }

    // Which filter was refused, so the message can name it.
    public string? Column { get; init; }

    public bool Succeeded => Outcome == ReportOutcome.Succeeded;

    public static ReportRunResult Failed(ReportOutcome outcome, string? column = null) =>
        new() { Outcome = outcome, Column = column };

    public static ReportRunResult Ok(ReportTableDto table) =>
        new() { Outcome = ReportOutcome.Succeeded, Table = table };
}

public sealed record ReportTableDto
{
    public required string Dataset { get; init; }

    public required string Label { get; init; }

    // The columns actually returned, in order, with their headers and kinds — so the
    // grid can draw itself from the response rather than holding its own copy of the
    // catalogue and getting out of step with it.
    public required IReadOnlyList<ReportColumn> Columns { get; init; }

    // One dictionary per row, keyed by column. Values are strings: a report grid and a
    // CSV both render text, and typing each cell would mean a DTO per dataset, which is
    // the thing this design exists to avoid. The column's Kind says how to read it.
    public required PagedResult<IReadOnlyDictionary<string, string?>> Rows { get; init; }

    // The day the figures were read, in the tenant's own zone. On the response because
    // "started this month" means nothing without it, and a client in another timezone
    // would label it wrongly.
    public required DateOnly AsOf { get; init; }
}

// No paging and no columns: a summary is one object per department, and there are as
// many departments as a company has. A client asking for totals wants all of them — a
// page of four departments under a company total is a bar chart missing its bars.
public sealed record ReportSummaryRequest
{
    public required string Dataset { get; init; }

    public IReadOnlyDictionary<string, string?>? Filters { get; init; }
}

public sealed record ReportSummaryResult
{
    public required ReportOutcome Outcome { get; init; }

    public ReportSummaryDto? Summary { get; init; }

    public string? Column { get; init; }

    public bool Succeeded => Outcome == ReportOutcome.Succeeded;

    public static ReportSummaryResult Failed(ReportOutcome outcome, string? column = null) =>
        new() { Outcome = outcome, Column = column };

    public static ReportSummaryResult Ok(ReportSummaryDto summary) =>
        new() { Outcome = ReportOutcome.Succeeded, Summary = summary };
}

public sealed record ReportSummaryDto
{
    public required string Dataset { get; init; }

    public required string Label { get; init; }

    // What the figures mean, carried with them rather than looked up — the same reason
    // the table carries its columns.
    public required IReadOnlyList<ReportFigure> Measures { get; init; }

    public required IReadOnlyList<ReportFigure> Series { get; init; }

    // Every department the caller reaches, plus one group for the people in none, so
    // that the groups add up to the total. Departments with nobody in them are included
    // at zero rather than dropped: a department that has just lost its last person is
    // the one somebody is looking for, and a missing row reads as a department that
    // does not exist.
    public required IReadOnlyList<ReportSummaryGroupDto> Groups { get; init; }

    // The same figures for everyone the caller reaches. Worked out over the whole set
    // rather than by adding the groups up, because an average of averages is not an
    // average — a two-person department and a two-hundred-person one do not weigh the
    // same.
    public required ReportSummaryGroupDto Total { get; init; }

    public required DateOnly AsOf { get; init; }
}

public sealed record ReportSummaryGroupDto
{
    // Null on the company total and on the people with no department. Name says which.
    public Guid? DepartmentId { get; init; }

    public required string Name { get; init; }

    // Keyed by the measure's key. Every declared measure is present, at zero where
    // there is nothing to count: a client reading a missing key as zero and a zero as
    // zero is fine, but one that draws "—" for absent and "0" for present would show
    // two different things for the same fact.
    public required IReadOnlyDictionary<string, decimal> Measures { get; init; }

    public required IReadOnlyDictionary<string, IReadOnlyList<ReportSeriesPointDto>> Series
    {
        get;
        init;
    }
}

public sealed record ReportSeriesPointDto
{
    // What the point is, machine-side: an employment type, or a month as yyyy-MM.
    public required string Key { get; init; }

    // The same thing for a reader: "Full Time", "Mar 2026".
    public required string Label { get; init; }

    public required decimal Value { get; init; }
}

public sealed record ReportDatasetDto
{
    public required string Key { get; init; }

    public required string Label { get; init; }

    public required string Group { get; init; }

    public required IReadOnlyList<ReportColumn> Columns { get; init; }

    // What POST /reports/summary would return for this dataset, so the screen knows
    // whether to offer totals at all without asking for them and getting a refusal.
    // Empty on the datasets that have none.
    public IReadOnlyList<ReportFigure> Measures { get; init; } = [];

    public IReadOnlyList<ReportFigure> Series { get; init; } = [];

    // How many records it holds right now, so the reports list can say "1,284 records"
    // beside each one rather than making somebody open it to find out it is empty.
    public required int RecordCount { get; init; }
}
