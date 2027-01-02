using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Application.Common;
using Motee.Application.Recruitment;
using Motee.Domain.Authorization;
using Motee.Domain.Recruitment;

namespace Motee.Api.Controllers;

// Vacancies.
//
// Publishing is two calls rather than one: /warnings says everything that
// ought to be sorted out, and /publish refuses only on the things that would
// waste an applicant's time. Rolling them together would mean revealing the
// job one refusal at a time.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/vacancies")]
public class VacanciesController(
    IVacancyService vacancies,
    IRecruitmentFlowService flows) : ApiControllerBase
{
    // Its own grant, not recruitment's. A line manager raises the vacancy and
    // Finance signs it off; the recruiter owns what happens after. Gating this
    // on recruitment refused the two roles the module exists for.
    private const string Module = "talent.requisition";

    [HttpGet]
    [ProducesResponseType<PagedResult<VacancyDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> List(
        [FromQuery] VacancyQuery query,
        CancellationToken cancellationToken) =>
        Ok(await vacancies.ListAsync(query, cancellationToken));

    [HttpGet("{id:guid}")]
    [ProducesResponseType<VacancyDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        VacancyDto? vacancy = await vacancies.GetAsync(id, cancellationToken);

        return vacancy is null
            ? Failure<VacancyDto>(MoteeStatusCodes.NotFound, "Vacancy not found.")
            : Ok(vacancy);
    }

    // Everything worth fixing before it goes live, blocking and advisory
    // together, so the screen shows the whole job at once.
    [HttpGet("{id:guid}/warnings")]
    [ProducesResponseType<IReadOnlyList<PublishWarningDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Warnings(Guid id, CancellationToken cancellationToken) =>
        Ok(await vacancies.WarningsAsync(id, cancellationToken));

    [HttpPost]
    [ProducesResponseType<VacancyDto>(StatusCodes.Status201Created)]
    [RequiresPermission(Module, PermissionAction.Create)]
    public async Task<IActionResult> Create(
        VacancyRequest request,
        CancellationToken cancellationToken)
    {
        VacancyResult result = await vacancies.CreateAsync(request, cancellationToken);

        return result.Succeeded
            ? CreatedEnvelope(result.Vacancy!, "Vacancy drafted.")
            : Failure<VacancyDto>(StatusFor(result.Outcome), MessageFor(result.Outcome));
    }

    [HttpPut("{id:guid}")]
    [ProducesResponseType<VacancyDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Update(
        Guid id,
        VacancyRequest request,
        CancellationToken cancellationToken) =>
        Respond(await vacancies.UpdateAsync(id, request, cancellationToken), "Vacancy updated.");

    // Sending the role for sign-off, which is the step between defining it and
    // advertising it. Edit rather than Approve: submitting is asking, not deciding.
    [HttpPost("{id:guid}/submit")]
    [ProducesResponseType<VacancyDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Submit(
        Guid id,
        [FromBody] SignedSubmissionRequest? request,
        CancellationToken cancellationToken) =>
        Respond(
            await vacancies.SubmitAsync(id, request?.SignatureFileId, cancellationToken),
            "Vacancy sent for approval.");

    [HttpPost("{id:guid}/publish")]
    [ProducesResponseType<VacancyDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Publish(Guid id, CancellationToken cancellationToken) =>
        Respond(await vacancies.PublishAsync(id, cancellationToken), "Vacancy published.");

    [HttpPost("{id:guid}/hold")]
    [ProducesResponseType<VacancyDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Hold(Guid id, CancellationToken cancellationToken) =>
        Respond(await vacancies.HoldAsync(id, cancellationToken), "Vacancy on hold.");

    [HttpPost("{id:guid}/resume")]
    [ProducesResponseType<VacancyDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Resume(Guid id, CancellationToken cancellationToken) =>
        Respond(await vacancies.ResumeAsync(id, cancellationToken), "Vacancy reopened.");

    // This role's pipeline configuration: what each stage checks before somebody enters
    // it, and the two automatic behaviours.
    //
    // All five stages come back whether or not they have been configured, so the builder
    // never has to invent a default — and a role saved before a stage existed gains that
    // stage rather than quietly losing it. The application form comes back with it,
    // because a gate's conditions can only name questions the form asks and the builder
    // would otherwise need a second request to know which those are.
    [HttpGet("{id:guid}/flow")]
    [ProducesResponseType<RecruitmentFlowDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Flow(Guid id, CancellationToken cancellationToken)
    {
        RecruitmentFlowDto? flow = await flows.FlowAsync(id, cancellationToken);

        return flow is null
            ? Failure<RecruitmentFlowDto>(MoteeStatusCodes.NotFound, "Vacancy not found.")
            : Ok(flow);
    }

    // The whole flow, as the builder holds it. A stage left out is a stage switched off,
    // which is why the builder posts all five rather than the ones it changed.
    [HttpPut("{id:guid}/flow")]
    [ProducesResponseType<RecruitmentFlowDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> SaveFlow(
        Guid id,
        RecruitmentFlowRequest request,
        CancellationToken cancellationToken)
    {
        RecruitmentFlowResult result = await flows.SaveFlowAsync(id, request, cancellationToken);

        return result.Succeeded
            ? Ok(result.Flow!, "Pipeline saved.")
            : Failure<RecruitmentFlowDto>(
                RecruitmentFlowMessages.StatusFor(result.Refusal),
                RecruitmentFlowMessages.MessageFor(result.Refusal, result.Offending));
    }

    // Issues the careers link, or replaces it.
    //
    // One endpoint for both: the first call mints a token, a later one mints another and
    // every copy already shared stops working. That is what a reset is for, and it is why
    // there is no separate "create link" — a company that wanted two would have no way to
    // say which of them is the advert.
    [HttpPost("{id:guid}/public-link/reset")]
    [ProducesResponseType<VacancyDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> ResetPublicLink(
        Guid id,
        CancellationToken cancellationToken) =>
        Respond(
            await vacancies.ResetPublicLinkAsync(id, cancellationToken),
            "Application link replaced. The old one no longer works.");

    [HttpPost("{id:guid}/close")]
    [ProducesResponseType<VacancyDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Close(
        Guid id,
        [FromBody] CloseVacancyRequest? request,
        CancellationToken cancellationToken) =>
        Respond(
            await vacancies.CloseAsync(id, request?.Reason, cancellationToken),
            "Vacancy closed.");

    [HttpPost("{id:guid}/cancel")]
    [ProducesResponseType<VacancyDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Cancel(
        Guid id,
        [FromBody] CloseVacancyRequest? request,
        CancellationToken cancellationToken) =>
        Respond(
            await vacancies.CancelAsync(id, request?.Reason, cancellationToken),
            "Vacancy cancelled.");

    // Refused once anybody has applied. Closing keeps the funnel; deleting
    // would take the applicants with it.
    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Delete)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        VacancyOutcome outcome = await vacancies.DeleteAsync(id, cancellationToken);

        return outcome == VacancyOutcome.Succeeded
            ? Ok<object?>(null, "Vacancy deleted.")
            : Failure<object?>(StatusFor(outcome), MessageFor(outcome));
    }

    private IActionResult Respond(VacancyResult result, string message)
    {
        if (result.Succeeded)
        {
            return Ok(result.Vacancy!, message);
        }

        // The posting refusals carry their own reason and, where it helps, the name of
        // the filter at fault — "one of your filters is wrong" on a screen holding eight
        // of them is not an error message.
        return result.Outcome == VacancyOutcome.PostingRefused
            ? Failure<VacancyDto>(
                MoteeStatusCodes.InvalidRequest,
                MessageFor(result.PostingRefusal, result.Offending))

            // The approval engine's own sentence when it sent one: it names the
            // requirement that was not met, which the category cannot.
            : Failure<VacancyDto>(
                StatusFor(result.Outcome),
                result.Reason ?? MessageFor(result.Outcome));
    }

    private static string MessageFor(
        VacancyPostingRefusal refusal,
        string? offending) => refusal switch
    {
        VacancyPostingRefusal.FilterNameRequired =>
            "Give each saved filter a name.",

        VacancyPostingRefusal.FilterHasNoConditions =>
            $"The filter \"{offending}\" has no conditions, so it would match everybody.",

        // The one worth wording carefully, because the fix is on a different part of the
        // same screen from where the error appears.
        VacancyPostingRefusal.UnknownField =>
            $"The filter \"{offending}\" asks about a question that is not on this "
            + "role's application form. Add the question back, or point the filter at "
            + "one that is there.",

        VacancyPostingRefusal.TooManyFilters =>
            $"A role can hold at most {VacancyPostings.MostFilters} saved filters.",

        VacancyPostingRefusal.TooManyPostingSites =>
            $"A role can be posted to at most {VacancyPostings.MostPostingSites} boards.",

        VacancyPostingRefusal.PublishDateInThePast =>
            "The publish date has already passed. Pick today or a day after it.",

        VacancyPostingRefusal.PublishDateAfterExpiry =>
            "This would publish after the closing date, so the role would go live "
            + "already closed.",

        _ => "Could not save the vacancy.",
    };

    private static string StatusFor(VacancyOutcome outcome) => outcome switch
    {
        VacancyOutcome.NotFound => MoteeStatusCodes.NotFound,
        VacancyOutcome.SignatureRequired => MoteeStatusCodes.SignatureRequired,
        VacancyOutcome.NotApproved
            or VacancyOutcome.CouldNotStartApproval
            or VacancyOutcome.NotInThatState
            or VacancyOutcome.HasCandidates =>
            MoteeStatusCodes.Conflict,
        _ => MoteeStatusCodes.InvalidRequest,
    };

    private static string MessageFor(VacancyOutcome outcome) => outcome switch
    {
        VacancyOutcome.NotFound => "Vacancy not found.",
        VacancyOutcome.TitleRequired => "Give the vacancy a title.",
        VacancyOutcome.HiringManagerRequired =>
            "Name a hiring manager — somebody has to own this hire.",
        VacancyOutcome.JobDescriptionRequired =>
            "Write a job description. Applicants have nothing to read without one.",
        VacancyOutcome.OpeningsNotPositive => "A vacancy needs at least one opening.",
        VacancyOutcome.SalaryRangeInverted =>
            "The minimum salary is above the maximum.",
        VacancyOutcome.DurationNotFixedTerm =>
            "Only a fixed-term post has a length. Clear the months, or change the "
            + "employment type to one that ends.",
        VacancyOutcome.DurationNotPositive =>
            "A fixed term has to be at least one month.",
        VacancyOutcome.JobDescriptionSourceMismatch =>
            "Say where the job description came from, and attach the matching template "
            + "or file.",
        // Worded for publish and resume both, since either one lands the vacancy on
        // Open and so asks the same question about the closing date.
        VacancyOutcome.ExpiryBeforeToday =>
            "The closing date has already passed. Move it before the role goes back "
            + "on the market.",
        VacancyOutcome.NotInThatState => "The vacancy is not in a state for that.",
        VacancyOutcome.NotApproved =>
            "This role has to be signed off before it can be advertised. Send it for "
            + "approval first.",
        VacancyOutcome.CouldNotStartApproval =>
            "The approval route for job requisitions could not be started — the step it "
            + "names resolves to nobody who can act. Check the route under approval "
            + "workflows.",
        VacancyOutcome.SignatureRequired =>
            "This role has to be signed before it can be sent for approval.",
        VacancyOutcome.HasCandidates =>
            "People have applied to this vacancy, so it cannot be deleted. Close it instead.",
        _ => "Could not save the vacancy.",
    };
}

public sealed record CloseVacancyRequest
{
    public string? Reason { get; init; }
}
