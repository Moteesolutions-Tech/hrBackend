using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Application.Common;
using Motee.Application.Recruitment;
using Motee.Domain.Authorization;
using Motee.Domain.Recruitment;

namespace Motee.Api.Controllers;

// Applicants and their progress.
//
// /can-move exists so the board can ask before it lets a card be dropped. The
// refusal then reaches the user as a sentence explaining which gate stopped it,
// rather than as a card snapping back for no stated reason.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/candidates")]
public class CandidatesController(
    ICandidateService candidates,
    IOfferSignatureService signatures,
    ICandidateCommunicationService communications,
    IRecruitmentFlowService flows) : ApiControllerBase
{
    private const string Module = "talent.recruitment";

    [HttpGet]
    [ProducesResponseType<PagedResult<CandidateDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> List(
        [FromQuery] CandidateQuery query,
        CancellationToken cancellationToken) =>
        Ok(await candidates.ListAsync(query, cancellationToken));

    [HttpGet("{id:guid}")]
    [ProducesResponseType<CandidateDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        CandidateDto? candidate = await candidates.GetAsync(id, cancellationToken);

        return candidate is null
            ? Failure<CandidateDto>(MoteeStatusCodes.NotFound, "Candidate not found.")
            : Ok(candidate);
    }

    [HttpPost]
    [ProducesResponseType<CandidateDto>(StatusCodes.Status201Created)]
    [RequiresPermission(Module, PermissionAction.Create)]
    public async Task<IActionResult> Create(
        CandidateRequest request,
        CancellationToken cancellationToken)
    {
        CandidateResult result = await candidates.CreateAsync(request, cancellationToken);

        return result.Succeeded
            ? CreatedEnvelope(result.Candidate!, "Application recorded.")
            : Failure<CandidateDto>(StatusFor(result), MessageFor(result));
    }

    [HttpPut("{id:guid}")]
    [ProducesResponseType<CandidateDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Update(
        Guid id,
        CandidateRequest request,
        CancellationToken cancellationToken) =>
        Respond(await candidates.UpdateAsync(id, request, cancellationToken), "Candidate updated.");

    // Asked before a card is dropped, so the board can refuse with a reason
    // instead of snapping back.
    [HttpGet("{id:guid}/can-move")]
    [ProducesResponseType<MoveVerdictDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> CanMove(
        Guid id,
        [FromQuery] CandidateStage to,
        CancellationToken cancellationToken)
    {
        MoveRefusal refusal = await candidates.CanMoveAsync(id, to, cancellationToken);

        return Ok(new MoveVerdictDto
        {
            Allowed = refusal == MoveRefusal.None,
            Refusal = refusal,
            Reason = refusal == MoveRefusal.None ? null : ReasonFor(refusal),
        });
    }

    [HttpPost("{id:guid}/move")]
    [ProducesResponseType<CandidateDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Move(
        Guid id,
        MoveCandidateRequest request,
        CancellationToken cancellationToken) =>
        Respond(await candidates.MoveAsync(id, request.To, cancellationToken), "Candidate moved.");

    [HttpPost("{id:guid}/reject")]
    [ProducesResponseType<CandidateDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Reject(
        Guid id,
        RejectCandidateRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await candidates.RejectAsync(id, request.Reason, cancellationToken),
            "Candidate rejected.");

    [HttpPost("{id:guid}/restore")]
    [ProducesResponseType<CandidateDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Restore(Guid id, CancellationToken cancellationToken) =>
        Respond(await candidates.RestoreAsync(id, cancellationToken), "Candidate restored.");

    [HttpPost("{id:guid}/owner")]
    [ProducesResponseType<CandidateDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> AssignOwner(
        Guid id,
        AssignOwnerRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await candidates.AssignOwnerAsync(id, request.OwnerEmployeeId, cancellationToken),
            "Owner assigned.");

    // ── stage gates ─────────────────────────────────────────────────────────
    //
    // A gate decides who advances *without* a recruiter. It is deliberately not a
    // blocker: /can-move and /move check the evidence gates — a score, an accepted offer,
    // an unfilled opening — and never look at the flow, which matches the client's own
    // board. Somebody who has read the application and disagrees with a gate must be able
    // to move the applicant anyway.
    //
    // What these three record is the verdict, and `callsForRejection` on the answer says
    // whether the role asked for a failure to be a rejection. Acting on that is a
    // separate call to /reject, because a rejection carries a reason and a timestamp and
    // there is one place that writes those.

    // Marks the stage's quiz as sent. The quiz goes out over email; what this records is
    // that it went, which is what the panel reads as "awaiting their answers" rather than
    // "not started".
    [HttpPost("{id:guid}/gates/{stage}/quiz")]
    [ProducesResponseType<GateProgressDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> SendQuiz(
        Guid id,
        CandidateStage stage,
        CancellationToken cancellationToken) =>
        Gate(await flows.SendQuizAsync(id, stage, cancellationToken), "Quiz sent.");

    // What they sent back. The score and the pass are computed from the gate here and
    // never read off the request — a mark the client supplies is a mark anybody supplies.
    [HttpPut("{id:guid}/gates/{stage}/quiz")]
    [ProducesResponseType<GateProgressDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> RecordQuiz(
        Guid id,
        CandidateStage stage,
        QuizSubmissionRequest request,
        CancellationToken cancellationToken) =>
        Gate(
            await flows.RecordQuizAsync(id, stage, request, cancellationToken),
            "Quiz marked.");

    // Runs the stage's criteria against the answers already on file.
    [HttpPost("{id:guid}/gates/{stage}/check")]
    [ProducesResponseType<GateProgressDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> CheckCriteria(
        Guid id,
        CandidateStage stage,
        CancellationToken cancellationToken) =>
        Gate(await flows.CheckCriteriaAsync(id, stage, cancellationToken), "Criteria checked.");

    private IActionResult Gate(GateProgressResult result, string message) =>
        result.Succeeded
            ? Ok(result.Progress!, message)
            : Failure<GateProgressDto>(
                RecruitmentFlowMessages.StatusFor(result.Refusal),
                RecruitmentFlowMessages.MessageFor(result.Refusal));

    [HttpPost("{id:guid}/scorecards")]
    [ProducesResponseType<CandidateDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Score(
        Guid id,
        ScorecardRequest request,
        CancellationToken cancellationToken) =>
        Respond(await candidates.ScoreAsync(id, request, cancellationToken), "Scorecard saved.");

    [HttpPost("{id:guid}/offers")]
    [ProducesResponseType<CandidateDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> SendOffer(
        Guid id,
        OfferRequest request,
        CancellationToken cancellationToken) =>
        Respond(await candidates.SendOfferAsync(id, request, cancellationToken), "Offer recorded.");

    // What the candidate said. The conversation happens over email; this is
    // where its outcome is written down.
    [HttpPost("{id:guid}/offers/{offerId:guid}/respond")]
    [ProducesResponseType<CandidateDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> RespondToOffer(
        Guid id,
        Guid offerId,
        OfferResponseRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await candidates.RespondToOfferAsync(id, offerId, request, cancellationToken),
            "Response recorded.");

    // Creates the employee record, sends the join invitation and opens the
    // onboarding, in one call. The link the applicant → offer → hired →
    // onboarding → employee chain was missing: before it, somebody retyped the
    // hire's details into the employee form, which is how a name gets spelled
    // two ways and a start date gets lost.
    [HttpPost("{id:guid}/send-to-onboarding")]
    [ProducesResponseType<CandidateDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> SendToOnboarding(
        Guid id,
        SendToOnboardingRequest? request,
        CancellationToken cancellationToken) =>
        Respond(
            await candidates.SendToOnboardingAsync(
                id, request?.WorkEmail, cancellationToken),
            "Invited to onboarding.");

    // ── what was said to them ───────────────────────────────────────────────
    //
    // A log, not a sender. Nothing here emails anybody: recruiters write and ring from
    // their own accounts, and what the product keeps is the record of having done it.
    // There is no update and no delete, deliberately — a log that can be rewritten
    // answers a different question from the one it is kept for.

    [HttpGet("{id:guid}/communications")]
    [ProducesResponseType<IReadOnlyList<CandidateCommunicationDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Communications(
        Guid id,
        CancellationToken cancellationToken) =>
        Ok(await communications.ForCandidateAsync(id, cancellationToken));

    // Takes a list of candidates rather than reading one off the route, because "sent the
    // rejection to everybody still at screening" is one action — and logging it one
    // applicant at a time is how it ends up not logged at all. So this is not nested
    // under a candidate.
    [HttpPost("communications")]
    [ProducesResponseType<IReadOnlyList<CandidateCommunicationDto>>(
        StatusCodes.Status201Created)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> LogCommunication(
        LogCommunicationRequest request,
        CancellationToken cancellationToken)
    {
        CommunicationResult result = await communications.LogAsync(request, cancellationToken);

        return result.Succeeded
            ? CreatedEnvelope(result.Logged, "Logged.")
            : Failure<IReadOnlyList<CandidateCommunicationDto>>(
                StatusFor(result.Refusal), MessageFor(result.Refusal));
    }

    private static string StatusFor(CommunicationRefusal refusal) => refusal switch
    {
        CommunicationRefusal.CandidateNotFound => MoteeStatusCodes.NotFound,
        _ => MoteeStatusCodes.InvalidRequest,
    };

    private static string MessageFor(CommunicationRefusal refusal) => refusal switch
    {
        CommunicationRefusal.CandidateNotFound => "Applicant not found.",
        CommunicationRefusal.BodyRequired => "Write the message before logging it.",
        CommunicationRefusal.BodyTooLong =>
            $"A logged message can be at most {CandidateCommunications.LongestBody:N0} "
            + "characters.",
        CommunicationRefusal.SubjectTooLong =>
            $"The subject can be at most {CandidateCommunications.LongestSubject} "
            + "characters.",
        CommunicationRefusal.SaidOnInTheFuture =>
            "That date is in the future. Log what was said, not what is planned.",
        CommunicationRefusal.TooManyCandidates =>
            $"Choose between one and {CandidateCommunications.MostCandidates} applicants.",
        _ => "Could not log the message.",
    };

    // ── offer letter signing ────────────────────────────────────────────────
    //
    // The candidate's half of this is PublicOfferLettersController, which takes the token
    // and no account at all. These three are HR's half.

    // Issues a signing link and invalidates any outstanding one.
    //
    // The raw token comes back exactly once, here, because only its hash is stored. Put
    // it in the email; it cannot be read again, and a second call issues a different link
    // rather than recovering this one.
    //
    // Behind Edit rather than Create: issuing a link is handing somebody the power to bind
    // the company to an offer, and whoever may change an offer may do that.
    [HttpPost("{id:guid}/offers/{offerId:guid}/signature-link")]
    [ProducesResponseType<OfferSignatureLinkResult>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> IssueSignatureLink(
        Guid id,
        Guid offerId,
        CancellationToken cancellationToken)
    {
        OfferSignatureLinkResult result = await signatures.IssueAsync(
            id, offerId, cancellationToken);

        return result.Succeeded
            ? Ok(result, "Signing link issued.")
            : Failure<OfferSignatureLinkResult>(
                StatusFor(result.Outcome), MessageFor(result.Outcome));
    }

    // Every link ever issued for this offer, newest first, with the signature on the one
    // that was used — the typed name, the time, the address it came from, the browser and
    // the hash of the letter as it stood. The history rather than the latest, because "we
    // sent three and they signed the second" is the question asked once a letter has been
    // corrected.
    [HttpGet("{id:guid}/offers/{offerId:guid}/signatures")]
    [ProducesResponseType<IReadOnlyList<OfferSignatureDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> OfferSignatures(
        Guid id,
        Guid offerId,
        CancellationToken cancellationToken) =>
        Ok(await signatures.ForOfferAsync(id, offerId, cancellationToken));

    // Kills the outstanding link without issuing a replacement. For a letter that went out
    // with the wrong figure in it where the corrected one is not ready.
    [HttpDelete("{id:guid}/offers/{offerId:guid}/signature-link")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> RevokeSignatureLink(
        Guid id,
        Guid offerId,
        CancellationToken cancellationToken)
    {
        OfferSignatureResultCode outcome = await signatures.RevokeAsync(
            id, offerId, cancellationToken);

        return outcome switch
        {
            OfferSignatureResultCode.Succeeded =>
                Ok<object?>(null, "Signing link withdrawn. It will no longer open."),

            // Not a refusal. The caller asked for there to be no live link and there is
            // none, so say what actually happened rather than claiming an email was
            // invalidated.
            OfferSignatureResultCode.NoLiveLink =>
                Ok<object?>(null, "There was no signing link outstanding."),
            _ => Failure<object?>(StatusFor(outcome), MessageFor(outcome)),
        };
    }

    private static string StatusFor(OfferSignatureResultCode outcome) => outcome switch
    {
        OfferSignatureResultCode.CandidateNotFound
            or OfferSignatureResultCode.OfferNotFound => MoteeStatusCodes.NotFound,
        OfferSignatureResultCode.NoLetterAttached => MoteeStatusCodes.InvalidRequest,
        OfferSignatureResultCode.OfferClosed => MoteeStatusCodes.Conflict,
        _ => MoteeStatusCodes.InternalServerError,
    };

    private static string MessageFor(OfferSignatureResultCode outcome) => outcome switch
    {
        OfferSignatureResultCode.CandidateNotFound => "Candidate not found.",
        OfferSignatureResultCode.OfferNotFound => "Offer not found.",

        // Says what to do, because there is something to do. A signing page with no
        // letter on it leaves the candidate unable to tell a missing attachment from a
        // broken browser.
        OfferSignatureResultCode.NoLetterAttached =>
            "Attach the offer letter to this offer before sending it for signature.",
        OfferSignatureResultCode.OfferClosed =>
            "This offer is no longer open, so there is nothing to sign. Send a new offer "
            + "if the role is still on the table.",
        _ => "Could not issue the signing link.",
    };

    private IActionResult Respond(CandidateResult result, string message) =>
        result.Succeeded
            ? Ok(result.Candidate!, message)
            : Failure<CandidateDto>(StatusFor(result), MessageFor(result));

    private static string StatusFor(CandidateResult result) => result.Outcome switch
    {
        CandidateOutcome.NotFound or CandidateOutcome.VacancyNotFound
            or CandidateOutcome.OfferNotFound => MoteeStatusCodes.NotFound,

        CandidateOutcome.AlreadyApplied or CandidateOutcome.NotAcceptingApplications
            or CandidateOutcome.OfferOutstanding or CandidateOutcome.OfferAlreadyAnswered
            or CandidateOutcome.NotRejected or CandidateOutcome.MoveRefused
            or CandidateOutcome.NotHired or CandidateOutcome.AlreadyOnboarding
            or CandidateOutcome.CouldNotCreateEmployee => MoteeStatusCodes.Conflict,

        _ => MoteeStatusCodes.InvalidRequest,
    };

    private static string MessageFor(CandidateResult result) => result.Outcome switch
    {
        CandidateOutcome.MoveRefused => ReasonFor(result.Refusal),
        CandidateOutcome.NotFound => "Candidate not found.",
        CandidateOutcome.VacancyNotFound => "Vacancy not found.",
        CandidateOutcome.NameRequired => "A candidate needs a first and last name.",
        CandidateOutcome.EmailRequired => "A candidate needs an email address.",
        CandidateOutcome.EmailInvalid => "That email address does not look right.",
        CandidateOutcome.AlreadyApplied =>
            "This person has already applied to this vacancy.",
        CandidateOutcome.NotAcceptingApplications =>
            "This vacancy is not taking applications.",
        CandidateOutcome.ReasonRequired => "Say why they are being rejected.",
        CandidateOutcome.NotRejected => "This candidate is still in the running.",
        CandidateOutcome.CriteriaRequired => "A scorecard needs at least one line.",
        CandidateOutcome.ScoreOutOfRange => "Scores run from 1 to 5.",
        CandidateOutcome.OfferOutstanding =>
            "There is already an offer out. Record their answer, or withdraw it first.",
        CandidateOutcome.OfferNotFound => "Offer not found.",
        CandidateOutcome.OfferAlreadyAnswered => "That offer has already been answered.",
        CandidateOutcome.NotAnAnswer =>
            "Sent is where an offer starts. Record accepted, rejected or withdrawn.",
        CandidateOutcome.NotHired =>
            "Only a hired candidate can be sent to onboarding.",
        CandidateOutcome.AlreadyOnboarding =>
            "This hire has already been invited to onboarding.",
        CandidateOutcome.DepartmentRequired =>
            "The vacancy has no department, and an employee record needs one. "
            + "Set it on the vacancy first.",
        CandidateOutcome.CouldNotCreateEmployee =>
            "Could not create their employee record — somebody may already work here "
            + "under that email address.",
        _ => "Could not save the candidate.",
    };

    // Written as sentences because they are shown verbatim: somebody dragging
    // a card needs to know what to do next, not which enum stopped them.
    private static string ReasonFor(MoveRefusal refusal) => refusal switch
    {
        MoveRefusal.AlreadyThere => "They are already in that stage.",
        MoveRefusal.Rejected => "They have been rejected. Restore them first.",

        // No "restore them first": the candidate did not withdraw by anybody's decision
        // here, and telling the hiring team to undo it would be telling them to undo
        // something that was never theirs.
        MoveRefusal.Withdrawn =>
            "They have withdrawn their application, so they cannot be moved.",
        MoveRefusal.StageNotEnabled => "That stage is not enabled for this vacancy.",
        MoveRefusal.SkipsAStage => "Move them through the next stage first.",
        MoveRefusal.NotScored => "Score their interview before moving them on.",
        MoveRefusal.NoOffer => "They have not been sent an offer yet.",
        MoveRefusal.OfferNotAccepted => "They have not accepted their offer yet.",
        MoveRefusal.OfferDeclined => "They declined their offer, so they cannot be hired.",
        MoveRefusal.NoOpeningsLeft =>
            "Every opening on this vacancy is filled. Raise the headcount first.",
        _ => "That move is not allowed.",
    };
}

public sealed record MoveVerdictDto
{
    public required bool Allowed { get; init; }

    public required MoveRefusal Refusal { get; init; }

    // Shown verbatim, so it is a sentence rather than a label.
    public string? Reason { get; init; }
}

public sealed record MoveCandidateRequest
{
    public required CandidateStage To { get; init; }
}

public sealed record RejectCandidateRequest
{
    public required string Reason { get; init; }
}

public sealed record AssignOwnerRequest
{
    public Guid? OwnerEmployeeId { get; init; }
}

// Optional in full: sending no body keeps the old behaviour, which is what
// every client calling this today does.
public sealed record SendToOnboardingRequest
{
    // The address the company is issuing them, for companies that issue one
    // before day one. Recorded on the employee; never where the invitation is
    // sent, which stays the address they applied with.
    public string? WorkEmail { get; init; }
}
