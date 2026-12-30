using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Application.Branches;
using Motee.Domain.Authorization;
using Motee.Domain.Branches;

namespace Motee.Api.Controllers;

// A company's branch performance targets, and the reports it has scheduled on them.
//
// Behind the branches module rather than reports: this configures how sites are judged,
// and the people who own it are the people who own the sites. Sharing the reports
// module would have meant anybody who can build a report could also move the targets
// every branch is scored against.
//
// The ten indicators are computed here, by POST figures. They used to be worked out in
// the browser, which cannot happen at seven in the morning with nobody signed in — and
// that is exactly when a scheduled branch report goes out. Moving them here leaves one
// engine rather than two, which was devaycon's own condition for the change.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/branches/performance")]
public class BranchPerformanceController(
    IBranchPerformanceService performance,
    IBranchReportRunner reports,
    IBranchFiguresService figures) : ApiControllerBase
{
    private const string Module = "organization.branches";

    // Every indicator with the target in force, product defaults filled in. The screen
    // never has to know which targets were saved and which were never touched.
    [HttpGet("settings")]
    [ProducesResponseType<BranchPerformanceSettingsDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Settings(CancellationToken cancellationToken) =>
        Ok(await performance.SettingsAsync(cancellationToken));

    // Company-wide reach. These targets are what every branch in the company is scored
    // against, so moving one is not a thing a regional manager does for their own patch.
    [HttpPut("settings")]
    [ProducesResponseType<BranchPerformanceSettingsDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit, MinimumScope = DataScopeKind.All)]
    public async Task<IActionResult> SaveSettings(
        BranchPerformanceSettingsRequest request,
        CancellationToken cancellationToken)
    {
        BranchPerformanceResult result = await performance.SaveSettingsAsync(
            request, cancellationToken);

        return result.Succeeded
            ? Ok(result.Settings!, "Performance targets saved.")
            : Failure<BranchPerformanceSettingsDto>(
                StatusFor(result.Refusal), MessageFor(result.Refusal, result.Offending));
    }

    [HttpGet("schedules")]
    [ProducesResponseType<IReadOnlyList<BranchReportScheduleDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Schedules(CancellationToken cancellationToken) =>
        Ok(await performance.SchedulesAsync(cancellationToken));

    [HttpGet("schedules/{id:guid}")]
    [ProducesResponseType<BranchReportScheduleDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Schedule(Guid id, CancellationToken cancellationToken)
    {
        BranchReportScheduleDto? schedule = await performance.ScheduleAsync(
            id, cancellationToken);

        return schedule is null
            ? Failure<BranchReportScheduleDto>(
                MoteeStatusCodes.NotFound, "That scheduled report does not exist.")
            : Ok(schedule);
    }

    // Company-wide, like the settings above and for a sharper reason: a schedule can
    // name an outside address, and the file that reaches it is not narrowed by anybody's
    // permissions once it has left.
    [HttpPost("schedules")]
    [ProducesResponseType<BranchReportScheduleDto>(StatusCodes.Status201Created)]
    [RequiresPermission(Module, PermissionAction.Create, MinimumScope = DataScopeKind.All)]
    public async Task<IActionResult> Create(
        BranchReportScheduleRequest request,
        CancellationToken cancellationToken)
    {
        BranchReportResult result = await performance.SaveScheduleAsync(
            null, request, cancellationToken);

        return result.Succeeded
            ? CreatedEnvelope(result.Schedule!, "Scheduled report created.")
            : Failure<BranchReportScheduleDto>(
                StatusFor(result.Refusal), MessageFor(result.Refusal, result.Offending));
    }

    [HttpPut("schedules/{id:guid}")]
    [ProducesResponseType<BranchReportScheduleDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit, MinimumScope = DataScopeKind.All)]
    public async Task<IActionResult> Update(
        Guid id,
        BranchReportScheduleRequest request,
        CancellationToken cancellationToken)
    {
        BranchReportResult result = await performance.SaveScheduleAsync(
            id, request, cancellationToken);

        return result.Succeeded
            ? Ok(result.Schedule!, "Scheduled report saved.")
            : Failure<BranchReportScheduleDto>(
                StatusFor(result.Refusal), MessageFor(result.Refusal, result.Offending));
    }

    // The panel's pause switch. One click, rather than reposting the whole schedule to
    // flip a boolean — and resuming moves the next run forward so a report switched back
    // on in March does not send January's period.
    [HttpPost("schedules/{id:guid}/active")]
    [ProducesResponseType<BranchReportScheduleDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit, MinimumScope = DataScopeKind.All)]
    public async Task<IActionResult> SetActive(
        Guid id,
        BranchReportActiveRequest request,
        CancellationToken cancellationToken)
    {
        BranchReportResult result = await performance.SetScheduleActiveAsync(
            id, request.IsActive, cancellationToken);

        return result.Succeeded
            ? Ok(
                result.Schedule!,
                request.IsActive ? "Scheduled report resumed." : "Scheduled report paused.")
            : Failure<BranchReportScheduleDto>(
                StatusFor(result.Refusal), MessageFor(result.Refusal, result.Offending));
    }

    // Send now: out of turn, because somebody pressed the button.
    //
    // Does not move the next run. The first of the month is still the first of the
    // month — a manual send on the 3rd because the 1st did not go out should not push the
    // next one into February — and the delivery log records it as Manual so the two
    // stories stay apart.
    //
    // Works on a paused schedule too. Pausing stops it going out by itself; being asked
    // for it by name is not it going out by itself, and refusing would leave somebody
    // resuming a report just to send one copy.
    [HttpPost("schedules/{id:guid}/send")]
    [ProducesResponseType<BranchReportRunResult>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit, MinimumScope = DataScopeKind.All)]
    public async Task<IActionResult> SendNow(Guid id, CancellationToken cancellationToken)
    {
        BranchReportRunResult result = await reports.SendNowAsync(id, cancellationToken);

        if (result.NotFound)
        {
            return Failure<BranchReportRunResult>(
                MoteeStatusCodes.NotFound, "That scheduled report does not exist.");
        }

        // Queued, not sent. The files are built on the worker and mailed from there, so
        // the honest message is that they are on their way — and when nobody on the list
        // could be reached, it says so rather than reporting a send of nothing.
        return Ok(
            result,
            result.Queued == 0
                ? "Nobody on this report could be sent it. Check the recipients still "
                    + "work here and can see the branches."
                : $"Sending to {result.Queued} recipient(s). The files are being prepared "
                    + "and will arrive by email.");
    }

    [HttpDelete("schedules/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Delete, MinimumScope = DataScopeKind.All)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken) =>
        await performance.DeleteScheduleAsync(id, cancellationToken)
            ? Ok<object?>(null, "Scheduled report deleted. Past sends are kept in the log.")
            : Failure<object?>(
                MoteeStatusCodes.NotFound, "That scheduled report does not exist.");

    // What has actually gone out, newest first. Optionally one schedule's own history,
    // which is the panel's "show sends" on a row.
    [HttpGet("deliveries")]
    [ProducesResponseType<IReadOnlyList<BranchReportDeliveryDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Deliveries(
        [FromQuery] Guid? scheduleId,
        CancellationToken cancellationToken) =>
        Ok(await performance.DeliveriesAsync(scheduleId, cancellationToken));

    // The ten indicators themselves, for as many periods as the caller asks for.
    //
    // A POST rather than a GET because the request carries a list of periods and a list
    // of branches — thirteen date pairs in a query string is a URL nobody can read and a
    // length limit somebody eventually hits. It reads and changes nothing, and takes
    // View like every other read here.
    //
    // Scoped to what the caller reaches: naming no branches means every branch they may
    // see, and naming one they may not is refused rather than answered with an empty row
    // that would read as "that branch has no records".
    [HttpPost("figures")]
    [ProducesResponseType<BranchFiguresDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Figures(
        BranchFiguresRequest request,
        CancellationToken cancellationToken)
    {
        BranchFiguresResult result = await figures.FiguresAsync(
            request, Caller(), cancellationToken);

        return result.Succeeded
            ? Ok(result.Figures!)
            : Failure<BranchFiguresDto>(
                StatusFor(result.Refusal), MessageFor(result.Refusal));
    }

    // The work behind the indicators for one branch: what a manager there should chase.
    //
    // Routed off the branch rather than under performance, because that is where it
    // belongs from the outside — somebody looking at a branch wants its arrears, and the
    // fact that we compute them beside the figures is our business and not the caller's.
    [HttpGet("/api/v{version:apiVersion}/branches/{branchId:guid}/outstanding-actions")]
    [ProducesResponseType<IReadOnlyList<OutstandingActionDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Outstanding(
        Guid branchId,
        CancellationToken cancellationToken)
    {
        OutstandingActionsResult result = await figures.OutstandingAsync(
            branchId, Caller(), cancellationToken);

        return result.Succeeded
            ? Ok(result.Actions!)
            : Failure<IReadOnlyList<OutstandingActionDto>>(
                StatusFor(result.Refusal), MessageFor(result.Refusal));
    }

    private static string StatusFor(BranchFigureRefusal refusal) => refusal switch
    {
        BranchFigureRefusal.UnknownBranch => MoteeStatusCodes.NotFound,
        _ => MoteeStatusCodes.InvalidRequest,
    };

    private static string MessageFor(BranchFigureRefusal refusal) => refusal switch
    {
        BranchFigureRefusal.NoRanges =>
            "Ask for at least one period.",

        BranchFigureRefusal.TooManyRanges =>
            $"Ask for at most {BranchFigureLimits.MostRanges} periods in one call.",

        BranchFigureRefusal.RangeEndsBeforeItStarts =>
            "A period has to end on or after the day it starts.",

        BranchFigureRefusal.RangeTooLong =>
            $"A period can cover at most {BranchFigureLimits.LongestRangeDays} days.",

        BranchFigureRefusal.UnknownBranch =>
            "One of those branches does not exist, or is not one you can see.",

        _ => "Those figures could not be worked out.",
    };

    private static string StatusFor(BranchReportRefusal refusal) => refusal switch
    {
        BranchReportRefusal.ScheduleNotFound => MoteeStatusCodes.NotFound,
        _ => MoteeStatusCodes.InvalidRequest,
    };

    private static string MessageFor(BranchReportRefusal refusal, string? offending) =>
        refusal switch
        {
            BranchReportRefusal.ScheduleNotFound => "That scheduled report does not exist.",
            BranchReportRefusal.NameRequired => "Give the scheduled report a name.",
            BranchReportRefusal.NameTooLong =>
                $"That name is too long. Keep it under {BranchReports.LongestName} characters.",
            BranchReportRefusal.NoKpis =>
                "Pick at least one indicator. A report with none would be an empty file.",
            BranchReportRefusal.UnknownKpi => "That is not an indicator this product measures.",
            BranchReportRefusal.NoRecipients => "Add at least one person to send it to.",
            BranchReportRefusal.TooManyRecipients =>
                $"A scheduled report goes to at most {BranchReports.MostRecipients} people. "
                + "Beyond that, point them at the dashboard instead.",
            BranchReportRefusal.RecipientNeedsAnAddress =>
                "One recipient is neither a colleague nor an email address, "
                + "so there is nowhere to send their copy.",
            BranchReportRefusal.RecipientAddressInvalid =>
                "One of those email addresses is not a valid address.",
            BranchReportRefusal.UnknownRecipient =>
                "One of those people is not on the employee list.",
            BranchReportRefusal.UnknownBranch => "One of those branches does not exist.",
            _ => "That scheduled report could not be saved.",
        };

    // Refusals a settings save can return, where naming the indicator is the whole
    // usefulness of the message: "a target is out of range" leaves ten to check.
    private static string MessageFor(BranchReportRefusal refusal, BranchKpi? offending) =>
        refusal switch
        {
            BranchReportRefusal.TargetOutOfRange => offending is BranchKpi kpi
                ? $"The target for {Describe(kpi)} is not a figure that indicator can take."
                : "One of those targets is not a figure its indicator can take.",

            BranchReportRefusal.NoScoreKpis =>
                "The headline score needs at least one indicator. "
                + "With none, every branch scores nothing.",

            _ => "Those performance targets could not be saved.",
        };

    private static string Describe(BranchKpi kpi) => kpi switch
    {
        BranchKpi.TaskCompletion => "task completion",
        BranchKpi.OverdueTasks => "overdue tasks",
        BranchKpi.Attendance => "attendance",
        BranchKpi.Punctuality => "punctuality",
        BranchKpi.Training => "training",
        BranchKpi.Compliance => "compliance",
        BranchKpi.SicknessRate => "sickness rate",
        BranchKpi.Issues => "open issues",
        BranchKpi.Staffing => "staffing",
        _ => "branch rating",
    };
}

public sealed record BranchReportActiveRequest
{
    public bool IsActive { get; init; }
}
