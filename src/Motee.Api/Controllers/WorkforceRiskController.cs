using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Application.Workforce;
using Motee.Domain.Authorization;

namespace Motee.Api.Controllers;

// Workforce Risk & Action Management.
//
// The register is a detection run merged with what HR has decided, so one GET answers
// both "what is wrong" and "what is being done about it" — the two cannot disagree
// because they are computed together. Everything else here is a decision somebody takes.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/workforce-risks")]
public class WorkforceRiskController(IWorkforceRiskService risks) : ApiControllerBase
{
    private const string Module = "organization.workforce-lens";

    [HttpGet]
    [ProducesResponseType<RiskRegisterDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Register(
        [FromQuery] RiskRegisterQuery query,
        CancellationToken cancellationToken)
    {
        RiskRegisterResult result = await risks.RegisterAsync(
            query, Caller(), cancellationToken);

        return result.Succeeded
            ? Ok(result.Register!)
            : Failure<RiskRegisterDto>(StatusFor(result.Refusal), MessageFor(result.Refusal));
    }

    // The risk id carries colons — "rtw-expiring:{employee}" — so it is a route value
    // and not a segment pattern. Colons are legal in a path segment; slashes are not,
    // and no rule produces one.
    [HttpGet("{riskId}")]
    [ProducesResponseType<RiskEntryDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Get(string riskId, CancellationToken cancellationToken) =>
        Answer(await risks.GetAsync(riskId, Caller(), cancellationToken));

    [HttpPost("{riskId}/acknowledge")]
    [ProducesResponseType<RiskEntryDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Acknowledge(
        string riskId,
        RiskNoteRequest request,
        CancellationToken cancellationToken) =>
        Answer(
            await risks.AcknowledgeAsync(riskId, request, Caller(), cancellationToken),
            "Risk acknowledged.");

    [HttpPut("{riskId}/recommendation")]
    [ProducesResponseType<RiskEntryDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Recommend(
        string riskId,
        RiskRecommendationRequest request,
        CancellationToken cancellationToken) =>
        Answer(
            await risks.RecommendAsync(riskId, request, Caller(), cancellationToken),
            "Recommendation saved.");

    [HttpPost("{riskId}/action-plan")]
    [ProducesResponseType<RiskEntryDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Plan(
        string riskId,
        RiskPlanRequest request,
        CancellationToken cancellationToken) =>
        Answer(
            await risks.PlanAsync(riskId, request, Caller(), cancellationToken),
            "Action plan created.");

    [HttpPut("{riskId}/action-plan/tasks/{taskId:guid}")]
    [ProducesResponseType<RiskEntryDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> UpdateTask(
        string riskId,
        Guid taskId,
        RiskTaskRequest request,
        CancellationToken cancellationToken) =>
        Answer(
            await risks.UpdateTaskAsync(riskId, taskId, request, Caller(), cancellationToken),
            "Action updated.");

    // Edit, not Administer. Chasing somebody for work they already owe is part of working
    // a risk, not a decision about it — the separation the client asked for is between
    // doing the work and signing it off, which is what close and dismiss carry.
    [HttpPost("{riskId}/action-plan/tasks/{taskId:guid}/remind")]
    [ProducesResponseType<RiskEntryDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Remind(
        string riskId,
        Guid taskId,
        RiskReminderRequest request,
        CancellationToken cancellationToken) =>
        Answer(
            await risks.RemindAsync(riskId, taskId, request, Caller(), cancellationToken),
            request.Escalate ? "Escalated to the verifier." : "Reminder sent.");

    // Administer rather than Edit. Recording an outcome is the entry an audit reads, and
    // whoever closes a risk is saying it was dealt with — the client asked for that to be
    // a different hand from whoever does the work.
    [HttpPost("{riskId}/close")]
    [ProducesResponseType<RiskEntryDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Administer)]
    public async Task<IActionResult> Close(
        string riskId,
        RiskClosureRequest request,
        CancellationToken cancellationToken) =>
        Answer(
            await risks.CloseAsync(riskId, request, Caller(), cancellationToken),
            "Risk closed.");

    [HttpPost("{riskId}/dismiss")]
    [ProducesResponseType<RiskEntryDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Administer)]
    public async Task<IActionResult> Dismiss(
        string riskId,
        RiskDismissRequest request,
        CancellationToken cancellationToken) =>
        Answer(
            await risks.DismissAsync(riskId, request, Caller(), cancellationToken),
            "Risk dismissed.");

    [HttpPost("{riskId}/reopen")]
    [ProducesResponseType<RiskEntryDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Administer)]
    public async Task<IActionResult> Reopen(
        string riskId,
        RiskNoteRequest request,
        CancellationToken cancellationToken) =>
        Answer(
            await risks.ReopenAsync(riskId, request, Caller(), cancellationToken),
            "Risk reopened.");

    // The thresholds are the company's, so the whole company reads one set and only an
    // administrator changes them: a branch-scoped manager turning off the right-to-work
    // rule would switch it off everywhere.
    [HttpGet("settings")]
    [ProducesResponseType<RiskSettingsDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View, MinimumScope = DataScopeKind.All)]
    public async Task<IActionResult> Settings(CancellationToken cancellationToken) =>
        Ok(await risks.SettingsAsync(cancellationToken));

    [HttpPut("settings")]
    [ProducesResponseType<RiskSettingsDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Administer, MinimumScope = DataScopeKind.All)]
    public async Task<IActionResult> SaveSettings(
        RiskSettingsRequest request,
        CancellationToken cancellationToken)
    {
        RiskSettingsResult result = await risks.SaveSettingsAsync(request, cancellationToken);

        return result.Succeeded
            ? Ok(result.Settings!, "Risk settings saved.")
            : Failure<RiskSettingsDto>(StatusFor(result.Refusal), MessageFor(result.Refusal));
    }

    private IActionResult Answer(RiskEntryResult result, string? message = null) =>
        result.Succeeded
            ? Ok(result.Entry!, message)
            : Failure<RiskEntryDto>(StatusFor(result.Refusal), MessageFor(result.Refusal));

    private static string StatusFor(RiskRefusal refusal) => refusal switch
    {
        RiskRefusal.NotFound => MoteeStatusCodes.NotFound,
        RiskRefusal.NotAllowed => MoteeStatusCodes.Forbidden,

        // The record's state, not the request's. Nothing the caller could resend would
        // make it work until somebody changes the risk.
        RiskRefusal.AlreadyClosed
            or RiskRefusal.AlreadyDismissed
            or RiskRefusal.NotClosed
            or RiskRefusal.PlanAlreadyRunning
            or RiskRefusal.PlanUnfinished
            or RiskRefusal.TaskNotRunning
            or RiskRefusal.StaleVersion => MoteeStatusCodes.Conflict,
        RiskRefusal.NoTasks
            or RiskRefusal.TooManyTasks
            or RiskRefusal.ReasonRequired
            or RiskRefusal.EvidenceRequired
            or RiskRefusal.AssigneeNotFound
            or RiskRefusal.ReviewerNotFound
            or RiskRefusal.NoReviewer
            or RiskRefusal.OwnerIsVerifier
            or RiskRefusal.SubjectCannotAct
            or RiskRefusal.TaskUnassigned
            or RiskRefusal.InvalidThreshold => MoteeStatusCodes.InvalidRequest,
        RiskRefusal.TaskNotFound => MoteeStatusCodes.NotFound,
        _ => MoteeStatusCodes.InternalServerError,
    };

    private static string MessageFor(RiskRefusal refusal) => refusal switch
    {
        RiskRefusal.NotFound =>
            "No such risk. The rules no longer detect it and nobody has recorded a "
            + "decision against it.",
        RiskRefusal.NotAllowed => "This risk is outside what you can see.",
        RiskRefusal.AlreadyClosed =>
            "This risk has already been closed. Reopen it to work on it again.",
        RiskRefusal.AlreadyDismissed => "This risk has already been dismissed.",
        RiskRefusal.NotClosed =>
            "This risk is still open, so there is nothing to reopen.",
        RiskRefusal.PlanAlreadyRunning =>
            "An action plan is already running for this risk. Finish or cancel it before "
            + "starting another.",
        RiskRefusal.PlanUnfinished =>
            "Every step of the action plan has to be completed or skipped before this risk "
            + "can be closed.",
        RiskRefusal.OwnerIsVerifier =>
            "A step's verifier has to be somebody other than the person who owns it.",
        RiskRefusal.SubjectCannotAct =>
            "The person this risk is about cannot own or verify a step of its plan.",
        RiskRefusal.NoTasks => "An action plan needs at least one step.",
        RiskRefusal.TooManyTasks =>
            $"An action plan can hold up to {Domain.Workforce.RiskRegister.MostTasks} steps. "
            + "Anything longer belongs in the workflow builder.",
        RiskRefusal.TaskNotFound => "That step is not part of this risk's action plan.",
        RiskRefusal.ReasonRequired => "Dismissing a risk needs a reason.",
        RiskRefusal.EvidenceRequired =>
            "Closing a risk needs evidence of what was done. \"Dealt with\" is not a "
            + "record of anything.",
        RiskRefusal.AssigneeNotFound =>
            "One of the people named on this plan is not somebody you can assign work to.",
        RiskRefusal.ReviewerNotFound =>
            "The verifier named on this plan is not somebody you can assign work to.",
        RiskRefusal.NoReviewer =>
            "Nobody was named to verify this step, so there is no one to escalate it to. "
            + "Name a verifier on the step first.",
        RiskRefusal.TaskNotRunning =>
            "That step is finished or its plan has been cancelled, so there is nothing to "
            + "chase.",
        RiskRefusal.TaskUnassigned =>
            "Nobody holds that step yet, so there is nobody to remind.",
        RiskRefusal.InvalidThreshold =>
            "One of those thresholds is outside what the rule can mean. Check the warning "
            + "windows and the staffing percentage.",
        RiskRefusal.StaleVersion => StaleRecord,
        _ => "Something went wrong reading the risk register.",
    };
}
