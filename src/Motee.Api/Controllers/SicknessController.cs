using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Application.Auth;
using Motee.Application.Common;
using Motee.Application.Sickness;
using Motee.Domain.Authorization;
using Motee.Domain.Identity;
using Motee.Domain.Sickness;

namespace Motee.Api.Controllers;

// Absence and sickness.
//
// The interesting thing here is not the routes, it is what comes back in
// them. Holding the module lets a line manager see that their team is off;
// it does not let them read why. The clinical category and the employee's
// own words need Edit on the module with reach beyond the holder's own team
// — the §10.8 rule the frontend applies, resolved here so it holds for every
// client rather than for the one that remembers.
//
// Resolved per request rather than as an attribute because it is not a yes/no
// on the endpoint: the same read serves both audiences, with less in it for
// one of them.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/sickness")]
public class SicknessController(
    ISicknessService sickness,
    ISicknessSettingsService settings,
    IAbsenceReviewService reviews,
    IUserPermissions userPermissions) : ApiControllerBase
{
    private const string Module = "time-payroll.sickness";

    [HttpGet]
    [ProducesResponseType<PagedResult<SicknessRecordDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> List(
        [FromQuery] SicknessQuery query,
        CancellationToken cancellationToken) =>
        Ok(await sickness.ListAsync(
            query,
            Caller(),
            await CanViewMedicalAsync(cancellationToken),

            // Never on the register, whoever is asking. The employee's own words are read
            // one absence at a time from /medical, which records it.
            includeReasonDetail: false,
            cancellationToken));

    [HttpGet("{id:guid}")]
    [ProducesResponseType<SicknessRecordDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        SicknessRecordDto? record = await sickness.GetAsync(
            id,
            Caller(),
            await CanViewMedicalAsync(cancellationToken),
            includeReasonDetail: false,
            cancellationToken);

        return record is null
            ? Failure<SicknessRecordDto>(MoteeStatusCodes.NotFound, "Absence not found.")
            : Ok(record);
    }

    // Why somebody was off, in their own words, and a row in the audit trail saying who
    // read it.
    //
    // Its own endpoint rather than a field on the record. When the detail rides along on
    // every list and every read, the only thing that can be logged is "HR opened the
    // absence register" — which is not a record of anybody reading anything in
    // particular, and this is the one field here where "who has read this" is a question
    // somebody may one day have to answer.
    //
    // Needs the same medical grant the category does: Edit on the module with reach
    // beyond the holder's own team.
    [HttpGet("{id:guid}/medical")]
    [ProducesResponseType<MedicalDetailDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Medical(Guid id, CancellationToken cancellationToken)
    {
        if (!await CanViewMedicalAsync(cancellationToken))
        {
            return Failure<MedicalDetailDto>(MoteeStatusCodes.Forbidden, MedicalDenied);
        }

        MedicalDetailDto? detail = await sickness.MedicalDetailAsync(
            id, Caller(), cancellationToken);

        return detail is null
            ? Failure<MedicalDetailDto>(MoteeStatusCodes.NotFound, "Absence not found.")
            : Ok(detail);
    }

    // The figures every sickness screen shows. One read, so the records page,
    // the dashboard tile and the alerts page cannot disagree about how many
    // days the company lost.
    //
    // The breakdown by reason comes back only to a caller who may read medical detail —
    // the same rule the record read applies. Everything else is counts of days and
    // people, which the module's own permission covers.
    [HttpGet("summary")]
    [ProducesResponseType<SicknessSummaryDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Summary(
        [FromQuery] SicknessSummaryQuery query,
        CancellationToken cancellationToken) =>
        Ok(await sickness.SummaryAsync(
            query,
            Caller(),
            await CanViewMedicalAsync(cancellationToken),
            cancellationToken));

    [HttpGet("alerts")]
    [ProducesResponseType<IReadOnlyList<SicknessAlertDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Alerts(CancellationToken cancellationToken) =>
        Ok(await sickness.AlertsAsync(Caller(), cancellationToken));

    [HttpPost]
    [ProducesResponseType<SicknessRecordDto>(StatusCodes.Status201Created)]
    [RequiresPermission(Module, PermissionAction.Create)]
    public async Task<IActionResult> Report(
        SicknessRequest request,
        CancellationToken cancellationToken)
    {
        SicknessResult result = await sickness.ReportAsync(request, cancellationToken);

        return result.Succeeded
            ? CreatedEnvelope(result.Record!, "Absence recorded.")
            : Failure<SicknessRecordDto>(StatusFor(result), MessageFor(result));
    }

    // Somebody telling the company they are ill, which is how most absences start.
    //
    // No module grant, like the rest of self-service: reporting your own sickness
    // needed the privilege that reads the whole company's absence register, so an
    // employee phoning in ill was refused - and medical data is the last register to
    // open to everybody just so they can report themselves.
    [HttpPost("mine")]
    [RequiresEmployee]
    [ProducesResponseType<SicknessRecordDto>(StatusCodes.Status201Created)]
    public async Task<IActionResult> ReportMine(
        SelfSicknessRequest request,
        CancellationToken cancellationToken)
    {
        SicknessResult result = await sickness.ReportMineAsync(request, cancellationToken);

        return result.Succeeded
            ? CreatedEnvelope(result.Record!, "Absence recorded.")
            : Failure<SicknessRecordDto>(StatusFor(result), MessageFor(result));
    }

    // Their own absences, and only theirs.
    //
    // No module grant, like the rest of self-service. The screen filtered the whole
    // company's register in the browser and was gated on View to do it, so an employee
    // could report themselves ill and then not see the record — and the only way to let
    // them see it was to hand them everybody else's medical history.
    //
    // No medical check either: the detail is theirs, about them, written by them.
    [HttpGet("mine")]
    [RequiresEmployee]
    [ProducesResponseType<PagedResult<SicknessRecordDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Mine(
        [FromQuery] SicknessQuery query,
        CancellationToken cancellationToken) =>
        Ok(await sickness.ListMineAsync(query, cancellationToken));

    // Their own fit note. It comes from their GP and is chased from them, so needing Edit
    // on the whole module to attach one meant emailing it to somebody who had that.
    [HttpPost("mine/{id:guid}/documents")]
    [RequiresEmployee]
    [ProducesResponseType<SicknessRecordDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> AddMyDocument(
        Guid id,
        SicknessDocumentRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await sickness.AddMyDocumentAsync(id, request, cancellationToken),
            "Document added.");

    // "I am back." The person who knows is the person who returned, and an absence left
    // reading as ongoing is what drives the chasing and the sick-pay figures.
    //
    // Closes the absence and opens the return-to-work. It does not complete it — recording
    // your own return-to-work interview as held is the one thing self-service must not do,
    // so POST mine/{id}/return-to-work does not exist.
    [HttpPost("mine/{id:guid}/return")]
    [RequiresEmployee]
    [ProducesResponseType<SicknessRecordDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ReturnMine(
        Guid id,
        ReturnRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await sickness.ReturnMineAsync(id, request, cancellationToken), "Return recorded.");

    [HttpPut("{id:guid}")]
    [ProducesResponseType<SicknessRecordDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Update(
        Guid id,
        SicknessRequest request,
        CancellationToken cancellationToken) =>
        Respond(await sickness.UpdateAsync(id, request, cancellationToken), "Absence updated.");

    [HttpPost("{id:guid}/approve")]
    [ProducesResponseType<SicknessRecordDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Approve(Guid id, CancellationToken cancellationToken) =>
        Respond(await sickness.ApproveAsync(id, cancellationToken), "Absence approved.");

    [HttpPost("{id:guid}/reject")]
    [ProducesResponseType<SicknessRecordDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Reject(
        Guid id,
        SicknessReasonRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await sickness.RejectAsync(id, request.Reason, cancellationToken), "Absence rejected.");

    [HttpPost("{id:guid}/cancel")]
    [ProducesResponseType<SicknessRecordDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Cancel(
        Guid id,
        SicknessReasonRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await sickness.CancelAsync(id, request.Reason, cancellationToken), "Absence cancelled.");

    // They are back. Closes the absence and opens the return-to-work.
    [HttpPost("{id:guid}/return")]
    [ProducesResponseType<SicknessRecordDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Return(
        Guid id,
        ReturnRequest request,
        CancellationToken cancellationToken) =>
        Respond(await sickness.ReturnAsync(id, request, cancellationToken), "Return recorded.");

    [HttpPost("{id:guid}/return-to-work")]
    [ProducesResponseType<SicknessRecordDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> CompleteReturnToWork(
        Guid id,
        ReturnToWorkRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await sickness.CompleteReturnToWorkAsync(id, request, cancellationToken),
            "Return-to-work completed.");

    // A fit note is special-category data, so adding one needs the grant that
    // would let the caller read it back.
    [HttpPost("{id:guid}/documents")]
    [ProducesResponseType<SicknessRecordDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> AddDocument(
        Guid id,
        SicknessDocumentRequest request,
        CancellationToken cancellationToken)
    {
        if (!await CanViewMedicalAsync(cancellationToken))
        {
            return Failure<SicknessRecordDto>(MoteeStatusCodes.Forbidden, MedicalDenied);
        }

        return Respond(
            await sickness.AddDocumentAsync(id, request, cancellationToken), "Document added.");
    }

    // Taking an absence out of the Bradford score. Needs the medical grant:
    // the decision turns on why somebody was off.
    [HttpPost("{id:guid}/exclusion")]
    [ProducesResponseType<SicknessRecordDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Exclude(
        Guid id,
        ExclusionRequest request,
        CancellationToken cancellationToken)
    {
        if (!await CanViewMedicalAsync(cancellationToken))
        {
            return Failure<SicknessRecordDto>(MoteeStatusCodes.Forbidden, MedicalDenied);
        }

        return Respond(
            await sickness.ExcludeAsync(id, request, cancellationToken),
            "Absence excluded from scoring.");
    }

    [HttpDelete("{id:guid}/exclusion")]
    [ProducesResponseType<SicknessRecordDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> ClearExclusion(
        Guid id,
        CancellationToken cancellationToken)
    {
        if (!await CanViewMedicalAsync(cancellationToken))
        {
            return Failure<SicknessRecordDto>(MoteeStatusCodes.Forbidden, MedicalDenied);
        }

        return Respond(
            await sickness.ClearExclusionAsync(id, cancellationToken), "Exclusion lifted.");
    }

    // ── Bradford ────────────────────────────────────────────────────────────

    // The score, with the spells it came from and what was left out. The
    // working is part of the answer: a number quoted at somebody in a meeting
    // that nobody can reproduce is not evidence of anything.
    [HttpGet("bradford/{employeeId:guid}")]
    [ProducesResponseType<BradfordDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Bradford(
        Guid employeeId,
        CancellationToken cancellationToken) =>
        Ok(await sickness.BradfordAsync(employeeId, Caller(), cancellationToken));

    [HttpGet("bradford")]
    [ProducesResponseType<IReadOnlyList<BradfordRowDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> BradfordBoard(
        [FromQuery] BradfordBoardQuery query,
        CancellationToken cancellationToken) =>
        Ok(await sickness.BradfordBoardAsync(query, Caller(), cancellationToken));

    // ── settings ────────────────────────────────────────────────────────────

    // The company's own absence rules. Readable by anybody who holds the module,
    // because the window and the bands have to be shown beside every score — a figure
    // quoted under a policy the reader cannot see is not evidence of anything.
    [HttpGet("settings")]
    [ProducesResponseType<SicknessSettingsDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Settings(CancellationToken cancellationToken) =>
        Ok(await settings.SettingsAsync(cancellationToken));

    // Company-wide reach to change a company-wide rule.
    //
    // Reported as B19. The seeded Line Manager level holds Edit on this module for their
    // direct reports, and Edit was all this asked for — so a manager could change the
    // Bradford bands, the trigger days and the review rules for everybody, from a screen
    // meant to show them their own team's absence. Reading them stays open to anybody
    // holding the module, because a score quoted under a policy the reader cannot see is
    // not evidence of anything.
    [HttpPut("settings")]
    [ProducesResponseType<SicknessSettingsDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit, MinimumScope = DataScopeKind.All)]
    public async Task<IActionResult> SaveSettings(
        [FromBody] SicknessSettingsDto request,
        CancellationToken cancellationToken)
    {
        SicknessSettingsResult result = await settings.SaveSettingsAsync(
            request, cancellationToken);

        return result.Succeeded
            ? Ok(result.Settings!, "Absence rules saved.")
            : Failure<SicknessSettingsDto>(
                MoteeStatusCodes.InvalidRequest, MessageFor(result.Refusal));
    }

    // ── retention ───────────────────────────────────────────────────────────

    // What clearing the old records would take. Read before the button is pressed: the
    // delete that follows cannot be undone, and nobody should be asked to confirm a
    // number they have not seen.
    //
    // Company-wide reach, like the rules it acts on and like the delete itself. A
    // manager's view of their own team is not the place to be told how many of the
    // company's health records are about to go.
    [HttpGet("retention/preview")]
    [ProducesResponseType<SicknessPurgeTally>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Administer, MinimumScope = DataScopeKind.All)]
    public async Task<IActionResult> RetentionPreview(CancellationToken cancellationToken) =>
        Ok(await settings.RetentionPreviewAsync(cancellationToken));

    // Take it: the written medical detail and the attachments go from every absence past
    // the company's retention period. The person, the dates, the kind of absence and
    // everything a published figure was derived from stay.
    //
    // Administer rather than Delete, and never a job. The retention period is the
    // company's own answer, and acting on it unprompted would delete health records on a
    // timer nobody watched — so a person presses this, having seen the preview, and
    // their name is on the audit entry.
    [HttpPost("retention/purge")]
    [ProducesResponseType<SicknessPurgeTally>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Administer, MinimumScope = DataScopeKind.All)]
    public async Task<IActionResult> PurgeRetainedDetail(CancellationToken cancellationToken)
    {
        SicknessPurgeTally taken = await settings.PurgeRetainedDetailAsync(cancellationToken);

        return Ok(
            taken,
            taken.Records == 0
                ? "No absence records are past the retention period."
                : $"Cleared the medical detail from {taken.Records} absence record(s) "
                    + $"and deleted {taken.Documents} attachment(s).");
    }

    // ── review cases ────────────────────────────────────────────────────────

    [HttpGet("reviews")]
    [ProducesResponseType<IReadOnlyList<AbsenceReviewDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Reviews(
        [FromQuery] AbsenceReviewQuery query,
        CancellationToken cancellationToken) =>
        Ok(await reviews.ListAsync(query, Caller(), cancellationToken));

    [HttpPost("reviews")]
    [ProducesResponseType<AbsenceReviewDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Create)]
    public async Task<IActionResult> OpenReview(
        [FromBody] AbsenceReviewRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await reviews.OpenAsync(request, Caller(), cancellationToken), "Review opened.");

    [HttpPut("reviews/{id:guid}")]
    [ProducesResponseType<AbsenceReviewDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> UpdateReview(
        Guid id,
        [FromBody] AbsenceReviewUpdate request,
        CancellationToken cancellationToken) =>
        Respond(
            await reviews.UpdateAsync(id, request, Caller(), cancellationToken),
            "Review saved.");

    private IActionResult Respond(AbsenceReviewResult result, string message) =>
        result.Succeeded
            ? Ok(result.Review!, message)
            : Failure<AbsenceReviewDto>(
                result.Outcome switch
                {
                    AbsenceReviewOutcome.NotFound
                        or AbsenceReviewOutcome.EmployeeNotFound => MoteeStatusCodes.NotFound,
                    _ => MoteeStatusCodes.Conflict,
                },
                MessageFor(result));

    private static string MessageFor(AbsenceReviewResult result) => result.Outcome switch
    {
        AbsenceReviewOutcome.NotFound => "Review not found.",
        AbsenceReviewOutcome.EmployeeNotFound => "That person does not work here.",
        _ => result.Refusal switch
        {
            AbsenceReviewRefusal.RecordIsNotTheirs =>
                "One of those absences belongs to somebody else.",
            AbsenceReviewRefusal.AlreadyUnderReview =>
                "This person already has an open review. Close that one first.",
            AbsenceReviewRefusal.OutcomeRequiredToClose =>
                "Record what was decided before closing the review.",
            AbsenceReviewRefusal.ConsiderationsIncomplete =>
                "Confirm you have considered disability, pregnancy, adjustments and "
                + "their other circumstances before recording a formal attendance meeting.",
            AbsenceReviewRefusal.AlreadyClosed => "This review is closed.",
            AbsenceReviewRefusal.TheirOwnCase =>
                "An attendance review cannot be opened or closed by the person it is "
                + "about. Somebody with company-wide access has to handle this one.",
            _ => "Could not save the review.",
        },
    };

    private static string MessageFor(SicknessSettingsRefusal refusal) => refusal switch
    {
        SicknessSettingsRefusal.WindowOutOfRange =>
            $"The Bradford window has to be between {SicknessPolicies.ShortestWindowWeeks} "
            + $"and {SicknessPolicies.LongestWindowWeeks} weeks.",
        SicknessSettingsRefusal.ThresholdsRequired => "Set at least one band.",
        SicknessSettingsRefusal.LowestThresholdMustBeZero =>
            "The lowest band has to start at 0, or a score under it would have no band.",
        SicknessSettingsRefusal.DuplicateThreshold =>
            "Two bands cannot start at the same score.",
        SicknessSettingsRefusal.DayCountOutOfRange =>
            "The long-term, occupational health and retention counts all have to be "
            + "at least 1.",
        _ => "Could not save the absence rules.",
    };

    private const string MedicalDenied =
        "Medical detail on an absence needs the sickness permission with reach "
        + "beyond your own team.";

    private IActionResult Respond(SicknessResult result, string message) =>
        result.Succeeded
            ? Ok(result.Record!, message)
            : Failure<SicknessRecordDto>(StatusFor(result), MessageFor(result));

    // Edit on the module, with a scope that reaches past the caller's own
    // team. A manager holding the module for their reports sees the absence
    // and not the reason, which is the point of the rule.
    private async Task<bool> CanViewMedicalAsync(CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(User.FindFirst(MoteeClaimTypes.Subject)?.Value, out Guid userId))
        {
            return false;
        }

        ResolvedPermissions held = await userPermissions.ForAsync(userId, cancellationToken);

        if (held.IsOwner)
        {
            return true;
        }

        DataScope scope = AccessDecision.Resolve(
            held.Permissions, Module, PermissionAction.Edit);

        return scope.Kind is not (DataScopeKind.None
            or DataScopeKind.Self
            or DataScopeKind.DirectReports);
    }

    private static string StatusFor(SicknessResult result) => result.Outcome switch
    {
        SicknessOutcome.NotFound or SicknessOutcome.EmployeeNotFound =>
            MoteeStatusCodes.NotFound,

        SicknessOutcome.OverlapsAnother => MoteeStatusCodes.Conflict,

        SicknessOutcome.SignatureRequired => MoteeStatusCodes.SignatureRequired,

        SicknessOutcome.CouldNotStartApproval => MoteeStatusCodes.Conflict,

        SicknessOutcome.Refused => ConflictOrRequest(result.Refusal),

        _ => MoteeStatusCodes.InvalidRequest,
    };

    // A refusal about the record's state is a conflict; one about what was
    // sent is a bad request.
    private static string ConflictOrRequest(SicknessRefusal refusal) => refusal switch
    {
        SicknessRefusal.LastDayBeforeStart or SicknessRefusal.ReturnBeforeLastDay
            or SicknessRefusal.SafetyNotConfirmed or SicknessRefusal.InterviewNotHeld =>
            MoteeStatusCodes.InvalidRequest,

        _ => MoteeStatusCodes.Conflict,
    };

    private static string MessageFor(SicknessResult result) => result.Outcome switch
    {
        SicknessOutcome.NotFound => "Absence not found.",
        SicknessOutcome.EmployeeNotFound => "That person does not work here.",
        SicknessOutcome.StartDateRequired => "An absence needs a start date.",
        SicknessOutcome.EndBeforeStart => "The absence ends before it starts.",
        SicknessOutcome.ReasonRequired => "Say why, in a sentence.",
        SicknessOutcome.DocumentNameRequired => "Give the document a name.",
        SicknessOutcome.OverlapsAnother =>
            "This person already has an absence over those days. "
            + "Edit that one rather than adding a second.",

        // The engine's own sentence first: it names the requirement that was not met.
        SicknessOutcome.SignatureRequired => result.Reason
            ?? "This absence has to be signed before it can be reported.",
        SicknessOutcome.CouldNotStartApproval => result.Reason
            ?? "The sickness approval workflow would not accept this absence.",
        _ => ReasonFor(result.Refusal),
    };

    // Sentences, because they are shown as written.
    private static string ReasonFor(SicknessRefusal refusal) => refusal switch
    {
        SicknessRefusal.NotAwaitingApproval => "This absence has already been decided.",
        SicknessRefusal.AlreadyClosed => "This absence was rejected or cancelled.",
        SicknessRefusal.AlreadyReturned => "This absence is already closed.",
        SicknessRefusal.LastDayBeforeStart =>
            "The last sick day is before the absence started.",
        SicknessRefusal.ReturnBeforeLastDay =>
            "They cannot be back on or before their last day off.",
        SicknessRefusal.StillOngoing =>
            "Record their return first — there is no return-to-work until they are back.",
        SicknessRefusal.AlreadyCompleted => "This return-to-work is already signed off.",
        SicknessRefusal.InterviewNotHeld =>
            "This absence needs a return-to-work interview before it can be closed.",
        SicknessRefusal.SafetyNotConfirmed =>
            "Confirm they are fit to be back before completing the return-to-work.",
        _ => "Could not save the absence.",
    };
}

public sealed record SicknessReasonRequest
{
    public required string Reason { get; init; }
}
