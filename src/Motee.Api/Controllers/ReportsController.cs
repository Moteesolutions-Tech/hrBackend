using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Contracts;
using Motee.Application.Exports;
using Motee.Application.Reports;
using Motee.Domain.Reports;

namespace Motee.Api.Controllers;

// Reporting over the declared datasets.
//
// No [RequiresPermission] on either endpoint, deliberately, and this is the one place
// in the API where that is the safer choice rather than the laxer one.
//
// A reports module permission would resolve a data scope for *reports*, which says
// nothing about how much of the employee list or the leave register the caller may
// read — and the service needs the scope for the dataset's own module to narrow the
// query correctly. Gating here would put the wrong scope in HttpContext.Items and
// invite somebody to reach for it.
//
// So the check is per dataset, inside the service, against that dataset's own module:
// the catalogue only lists what the caller may read, and a run against anything else
// comes back as though the dataset did not exist. Signed in is still required — without
// it there are no permissions to resolve and every dataset resolves to nothing.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/reports")]
[Authorize]
public class ReportsController(IReportService reports) : ApiControllerBase
{
    // What the caller may report on, with each dataset's columns and how many records
    // it holds for them. The count is run through the same provider the report uses, so
    // it is the number of rows they would actually get rather than the size of the
    // table.
    [HttpGet("datasets")]
    [ProducesResponseType<IReadOnlyList<ReportDatasetDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Datasets(CancellationToken cancellationToken) =>
        Ok(await reports.DatasetsAsync(cancellationToken));

    // A page of rows.
    //
    // POST rather than GET because the body carries a column list and a filter map, and
    // a report with a dozen filters does not belong in a query string — not for length,
    // but because the values are somebody's search terms and a URL is the one part of a
    // request that ends up in logs and browser history.
    [HttpPost("run")]
    [ProducesResponseType<ReportTableDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Run(
        ReportRunRequest request,
        CancellationToken cancellationToken)
    {
        ReportRunResult result = await reports.RunAsync(request, cancellationToken);

        if (result.Succeeded)
        {
            return Ok(result.Table!);
        }

        return result.Outcome switch
        {
            ReportOutcome.UnknownDataset => Failure<ReportTableDto>(
                MoteeStatusCodes.NotFound, "There is no report by that name."),

            ReportOutcome.NotFilterable => Failure<ReportTableDto>(
                MoteeStatusCodes.InvalidRequest,
                $"This report cannot be filtered by '{result.Column}'."),

            _ => Failure<ReportTableDto>(
                MoteeStatusCodes.InvalidRequest, "That report could not be run."),
        };
    }

    // The same report's figures, added up per department and for the company.
    //
    // One endpoint taking the dataset rather than one per breakdown. The frontend said
    // either suited them, and this is the one that does not need a new route for every
    // figure they ask for next: the part that is hard is not the arithmetic but
    // establishing which dataset, whether the caller may read it, whether its filters
    // hold and how much of it they reach — and that is shared with the run.
    //
    // POST for the same reason the run is a POST: it carries the report's filter map,
    // whose values are somebody's search terms, and a URL is the one part of a request
    // that ends up in logs and browser history.
    [HttpPost("summary")]
    [ProducesResponseType<ReportSummaryDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Summary(
        ReportSummaryRequest request,
        CancellationToken cancellationToken)
    {
        ReportSummaryResult result = await reports.SummariseAsync(request, cancellationToken);

        if (result.Succeeded)
        {
            return Ok(result.Summary!);
        }

        return result.Outcome switch
        {
            ReportOutcome.UnknownDataset => Failure<ReportSummaryDto>(
                MoteeStatusCodes.NotFound, "There is no report by that name."),

            // Said plainly rather than as a 404: the report exists and its rows are
            // readable, so telling them it does not would send somebody hunting for a
            // typo in a name that is correct.
            ReportOutcome.NotSummarised => Failure<ReportSummaryDto>(
                MoteeStatusCodes.InvalidRequest,
                "This report does not have totals. GET /reports/datasets says which do."),

            ReportOutcome.NotFilterable => Failure<ReportSummaryDto>(
                MoteeStatusCodes.InvalidRequest,
                $"This report cannot be filtered by '{result.Column}'."),

            _ => Failure<ReportSummaryDto>(
                MoteeStatusCodes.InvalidRequest, "Those totals could not be worked out."),
        };
    }

    // The same report as a file.
    //
    // The answer is a queued job, not a spreadsheet: the caller polls GET /exports/{id}
    // or picks it up from GET /exports/mine, and the file arrives by email as a signed
    // link when it is built. Same response shape as POST /employees/export, so a client
    // handles both the same way.
    //
    // No page size on the request. An export is the whole result, and a report of
    // 40,000 rows is exactly the one somebody wants as a file rather than a grid.
    [HttpPost("export")]
    [ProducesResponseType<ExportJobDto>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Export(
        ReportExportRequest request,
        CancellationToken cancellationToken)
    {
        ReportExportResult result = await reports.ExportAsync(request, cancellationToken);

        if (result.Succeeded)
        {
            return CreatedEnvelope(
                result.Job!, "Export started. We will email you when it is ready.");
        }

        return result.Outcome switch
        {
            ReportOutcome.UnknownDataset => Failure<ExportJobDto>(
                MoteeStatusCodes.NotFound, "There is no report by that name."),

            ReportOutcome.NotFilterable => Failure<ExportJobDto>(
                MoteeStatusCodes.InvalidRequest,
                $"This report cannot be filtered by '{result.Column}'."),

            _ => Failure<ExportJobDto>(
                MoteeStatusCodes.InvalidRequest, "That report could not be exported."),
        };
    }

    // ── saved definitions ───────────────────────────────────────────────────

    // A report somebody asked for once and wants to ask again — the definition, never
    // the rows. No permission attribute beyond being signed in, for the same reason the
    // catalogue has none: the service decides which datasets this caller may read and
    // leaves the rest out, and it narrows every row when the report actually runs.
    [HttpGet("saved")]
    [ProducesResponseType<IReadOnlyList<SavedReportDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Saved(
        CancellationToken cancellationToken,
        [FromQuery] bool includeArchived = false) =>
        Ok(await reports.SavedAsync(includeArchived, cancellationToken));

    [HttpPost("saved")]
    [ProducesResponseType<SavedReportDto>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Save(
        SavedReportRequest request,
        CancellationToken cancellationToken) =>
        RespondSaved(
            await reports.SaveAsync(null, request, cancellationToken),
            "Report saved.",
            created: true);

    [HttpPut("saved/{id:guid}")]
    [ProducesResponseType<SavedReportDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> UpdateSaved(
        Guid id,
        SavedReportRequest request,
        CancellationToken cancellationToken) =>
        RespondSaved(
            await reports.SaveAsync(id, request, cancellationToken), "Report updated.");

    [HttpDelete("saved/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> RemoveSaved(Guid id, CancellationToken cancellationToken)
    {
        SavedReportResult result = await reports.RemoveSavedAsync(id, cancellationToken);

        return result.Succeeded
            ? Ok<object?>(null, "Report removed.")
            : Failure<object?>(SavedStatusFor(result), SavedMessageFor(result));
    }

    // Out of the way, not gone. One endpoint for both directions rather than
    // /archive and /unarchive, because the Studio holds a status it is setting, not a
    // verb it is performing.
    [HttpPut("saved/{id:guid}/archive")]
    [ProducesResponseType<SavedReportDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> SetArchived(
        Guid id,
        ArchiveReportRequest request,
        CancellationToken cancellationToken) =>
        RespondSaved(
            await reports.SetArchivedAsync(id, request.Archived, cancellationToken),
            request.Archived ? "Report archived." : "Report restored.");

    [HttpPut("saved/{id:guid}/template")]
    [ProducesResponseType<SavedReportDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> SetTemplate(
        Guid id,
        TemplateReportRequest request,
        CancellationToken cancellationToken) =>
        RespondSaved(
            await reports.SetTemplateAsync(id, request.Template, cancellationToken),
            request.Template ? "Saved as a template." : "No longer a template.");

    // ── scheduled delivery ──────────────────────────────────────────────────

    // PUT rather than POST: one schedule per report, so sending it twice leaves one
    // schedule rather than two.
    [HttpPut("saved/{id:guid}/schedule")]
    [ProducesResponseType<ReportDeliveryDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Schedule(
        Guid id,
        ReportDeliveryRequest request,
        CancellationToken cancellationToken)
    {
        ReportDeliveryResult result = await reports.ScheduleAsync(id, request, cancellationToken);

        return result.Succeeded
            ? Ok(result.Delivery!, "Delivery scheduled.")
            : Failure<ReportDeliveryDto>(DeliveryStatusFor(result), DeliveryMessageFor(result));
    }

    [HttpDelete("saved/{id:guid}/schedule")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> Unschedule(Guid id, CancellationToken cancellationToken)
    {
        ReportDeliveryResult result = await reports.UnscheduleAsync(id, cancellationToken);

        return result.Succeeded
            ? Ok<object?>(null, "Delivery stopped.")
            : Failure<object?>(DeliveryStatusFor(result), DeliveryMessageFor(result));
    }

    private static string DeliveryStatusFor(ReportDeliveryResult result) => result.Refusal switch
    {
        ReportDeliveryRefusal.SavedReportNotFound => MoteeStatusCodes.NotFound,
        ReportDeliveryRefusal.UnknownRecipient => MoteeStatusCodes.NotFound,
        _ => MoteeStatusCodes.InvalidRequest,
    };

    private static string DeliveryMessageFor(ReportDeliveryResult result) => result.Refusal switch
    {
        ReportDeliveryRefusal.SavedReportNotFound => "Saved report not found.",
        ReportDeliveryRefusal.NoRecipients => "Choose at least one person to send this to.",
        ReportDeliveryRefusal.TooManyRecipients =>
            $"A scheduled report can go to at most {ReportDeliveries.MostRecipients} people.",
        ReportDeliveryRefusal.UnknownRecipient => "One of those people is not on your team.",
        ReportDeliveryRefusal.RecipientHasNoAccount =>
            "Everyone on the list needs an active account to receive a report.",
        ReportDeliveryRefusal.RecipientNotInPost =>
            "One of those people has not started yet, or has left.",
        ReportDeliveryRefusal.ReportHasRicherFilters =>
            "A sent report's filters must all apply together, each an exact match on a "
            + $"different field. This one filters on {result.Offending ?? "a field"} in a "
            + "way the sent file cannot, so the file would contain rows the report does "
            + "not show.",
        ReportDeliveryRefusal.ReportArchived => "An archived report cannot be scheduled.",
        _ => "Could not schedule the report.",
    };

    private IActionResult RespondSaved(
        SavedReportResult result,
        string message,
        bool created = false)
    {
        if (!result.Succeeded)
        {
            return Failure<SavedReportDto>(SavedStatusFor(result), SavedMessageFor(result));
        }

        return created
            ? CreatedEnvelope(result.Report!, message)
            : Ok(result.Report!, message);
    }

    private static string SavedStatusFor(SavedReportResult result) => result.Outcome switch
    {
        SavedReportOutcome.NotFound => MoteeStatusCodes.NotFound,
        SavedReportOutcome.Refused when result.Refusal == SavedReportRefusal.DuplicateName =>
            MoteeStatusCodes.Conflict,
        SavedReportOutcome.Refused when result.Refusal == SavedReportRefusal.NotYours =>
            MoteeStatusCodes.Forbidden,
        _ => MoteeStatusCodes.InvalidRequest,
    };

    private static string SavedMessageFor(SavedReportResult result) => result.Outcome switch
    {
        SavedReportOutcome.NotFound => "Saved report not found.",
        SavedReportOutcome.Refused => result.Refusal switch
        {
            SavedReportRefusal.NameRequired => "A saved report needs a name.",
            SavedReportRefusal.DuplicateName =>
                $"A report called \"{result.Offending}\" already exists.",
            SavedReportRefusal.UnknownDataset => "There is no report by that name.",
            SavedReportRefusal.UnknownColumn =>
                $"This report cannot be filtered by '{result.Offending}'.",
            SavedReportRefusal.NotYours => "That is somebody else's draft.",
            SavedReportRefusal.DefinitionTooLarge =>
                "This report's setup is too large to save.",

            // Says what to do about it, because the alternative reads as the product
            // refusing a filter it plainly supports. The filter is fine; it is the
            // delivery that cannot carry it.
            SavedReportRefusal.ScheduledReportNeedsPlainFilters =>
                $"This report is delivered on a schedule, and a delivered file cannot "
                + $"carry the filter on '{result.Offending}'. Change that filter to a "
                + "single \"is\" match, or stop the schedule first.",

            _ => "Could not save the report.",
        },
        _ => "Could not save the report.",
    };
}

public sealed record ArchiveReportRequest
{
    public required bool Archived { get; init; }
}

public sealed record TemplateReportRequest
{
    public required bool Template { get; init; }
}
