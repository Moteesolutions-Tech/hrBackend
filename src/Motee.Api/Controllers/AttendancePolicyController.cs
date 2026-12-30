using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Application.Attendance;
using Motee.Application.Common;
using Motee.Domain.Attendance;
using Motee.Domain.Authorization;

namespace Motee.Api.Controllers;

// The attendance settings that had no endpoint: what lateness costs, and whether a
// clocked-in employee is asked to confirm they are still working.
//
// Both tabs were blurred in the frontend for want of these, and the deduction policy
// was being held in a browser store that survived nothing.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/attendance")]
public class AttendancePolicyController(
    IAttendancePolicyService policies,
    ICurrentEmployee currentEmployee) : ApiControllerBase
{
    private const string Module = "time-payroll.attendance";

    // ── the deduction policy ────────────────────────────────────────────────

    // Gated above the self-service floor. What the company docks for lateness is not
    // personal data, but it is not everybody's to read either — and an employee seeing
    // it on their own timesheet is a different screen from the policy editor.
    [HttpGet("deduction-policy")]
    [ProducesResponseType<DeductionPolicyDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View, MinimumScope = DataScopeKind.DirectReports)]
    public async Task<IActionResult> DeductionPolicy(CancellationToken cancellationToken) =>
        Ok(await policies.DeductionPolicyAsync(cancellationToken));

    // Company-wide reach to change a company-wide rule. Found while fixing B19 rather
    // than reported with it: this is the same shape as the sickness settings and the
    // work schedules, and what it sets is how everybody's lateness turns into money.
    [HttpPut("deduction-policy")]
    [ProducesResponseType<DeductionPolicyDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit, MinimumScope = DataScopeKind.All)]
    public async Task<IActionResult> SaveDeductionPolicy(
        DeductionPolicyRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await policies.SaveDeductionPolicyAsync(request, cancellationToken),
            "Deduction policy saved.");

    // ── presence checks ────────────────────────────────────────────────────

    [HttpGet("presence-settings")]
    [ProducesResponseType<PresenceSettingsDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View, MinimumScope = DataScopeKind.DirectReports)]
    public async Task<IActionResult> PresenceSettings(CancellationToken cancellationToken) =>
        Ok(await policies.PresenceSettingsAsync(cancellationToken));

    // The same, and for the same reason: this decides who gets asked to confirm they are
    // at their desk, how often, and what happens when they do not answer.
    [HttpPut("presence-settings")]
    [ProducesResponseType<PresenceSettingsDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit, MinimumScope = DataScopeKind.All)]
    public async Task<IActionResult> SavePresenceSettings(
        PresenceSettingsRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await policies.SavePresenceSettingsAsync(request, cancellationToken),
            "Presence check settings saved.");

    // The employee's own prompts. No permission beyond having a record: answering a
    // prompt about yourself is the whole mechanism, and requiring the attendance module
    // for it would mean only HR could ever confirm they were at their desk.
    [HttpGet("mine/presence-prompts")]
    [RequiresEmployee]
    [ProducesResponseType<IReadOnlyList<PresencePromptDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> MyPrompts(CancellationToken cancellationToken)
    {
        // Non-null: the filter above turned the alternative away.
        Guid employeeId = (await currentEmployee.IdAsync(cancellationToken))!.Value;

        return Ok(await policies.MyPromptsAsync(employeeId, cancellationToken));
    }

    [HttpPost("mine/presence-prompts/{id:guid}/respond")]
    [RequiresEmployee]
    [ProducesResponseType<PresencePromptDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> RespondToPrompt(
        Guid id,
        CancellationToken cancellationToken)
    {
        Guid employeeId = (await currentEmployee.IdAsync(cancellationToken))!.Value;

        return Respond(
            await policies.RespondAsync(employeeId, id, cancellationToken),
            "Thanks — marked as present.");
    }

    // What came of the prompts, per employee and day. Narrowed inside the service,
    // because a presence log is a record of who was at their desk.
    [HttpGet("presence-log")]
    [ProducesResponseType<IReadOnlyList<PresenceDayDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View, MinimumScope = DataScopeKind.DirectReports)]
    public async Task<IActionResult> PresenceLog(
        [FromQuery] DateOnly? on,
        CancellationToken cancellationToken) =>
        Ok(await policies.LogAsync(Caller(), on, cancellationToken));

    private IActionResult Respond<T>(AttendancePolicyResult<T> result, string message) =>
        result.Succeeded
            ? Ok(result.Value!, message)
            : Failure<T>(StatusFor(result.Outcome), MessageFor(result));

    private static string StatusFor(AttendancePolicyOutcome outcome) => outcome switch
    {
        AttendancePolicyOutcome.NotFound => MoteeStatusCodes.NotFound,
        AttendancePolicyOutcome.NotYours => MoteeStatusCodes.Forbidden,
        AttendancePolicyOutcome.AlreadyClosed => MoteeStatusCodes.Conflict,
        _ => MoteeStatusCodes.InvalidRequest,
    };

    private static string MessageFor<T>(AttendancePolicyResult<T> result) => result.Outcome switch
    {
        AttendancePolicyOutcome.NotFound => "Not found.",
        AttendancePolicyOutcome.NotYours => "That prompt is not yours.",
        AttendancePolicyOutcome.AlreadyClosed =>
            "That prompt has closed. It will show as missed.",
        AttendancePolicyOutcome.Refused => result.Refusal switch
        {
            AttendancePolicyRefusal.GraceNegative =>
                "Grace cannot be negative — that would penalise arriving on time.",
            AttendancePolicyRefusal.AmountOutOfRange =>
                "A deduction cannot be negative, and a percentage has to be between 0 and 100.",
            AttendancePolicyRefusal.IntervalInverted =>
                "The shortest interval cannot be longer than the longest one.",
            AttendancePolicyRefusal.IntervalTooShort =>
                $"Prompts cannot be closer than "
                + $"{AttendancePolicies.ShortestIntervalMinutes} minute apart.",
            AttendancePolicyRefusal.WindowTooShort =>
                $"People need at least {AttendancePolicies.ShortestWindowSeconds} seconds "
                + "to answer a prompt.",
            AttendancePolicyRefusal.ThresholdTooLow =>
                "At least one missed prompt is needed before a stretch counts as inactive, "
                + "or a single meeting would read as absence.",
            _ => "Could not save.",
        },
        _ => "Could not save.",
    };
}
