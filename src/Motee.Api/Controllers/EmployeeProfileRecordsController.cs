using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Application.Employees;
using Motee.Domain.Authorization;

namespace Motee.Api.Controllers;

// The record sets on an employee's profile: qualifications, background checks,
// preferences, guarantors and the timeline.
//
// One controller rather than five, because every route is the same shape — an employee
// id, then a record — and they share the one rule that matters: the service narrows
// each call to the viewer's reach. The permission attribute cannot do it, because
// SelfServicePolicy grants every signed-in employee View on this module at Self scope,
// so it admits all of them.
//
// That also means the same routes serve HR and self-service. An employee asking for
// their own id is reachable; asking for a colleague's is not, and gets the same answer
// as asking for somebody who does not exist.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/employees/{employeeId:guid}")]
public class EmployeeProfileRecordsController(IEmployeeProfileRecordService records)
    : ApiControllerBase
{
    private const string Module = "organization.employees";

    // ── qualifications ──────────────────────────────────────────────────────

    [HttpGet("qualifications")]
    [ProducesResponseType<IReadOnlyList<QualificationDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Qualifications(
        Guid employeeId,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<QualificationDto>? held =
            await records.QualificationsAsync(Caller(), employeeId, cancellationToken);

        return held is null ? NotFoundEmployee<IReadOnlyList<QualificationDto>>() : Ok(held);
    }

    [HttpPost("qualifications")]
    [ProducesResponseType<QualificationDto>(StatusCodes.Status201Created)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> AddQualification(
        Guid employeeId,
        QualificationRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await records.SaveQualificationAsync(
                Caller(), employeeId, null, request, cancellationToken),
            "Qualification added.",
            created: true);

    [HttpPut("qualifications/{id:guid}")]
    [ProducesResponseType<QualificationDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> UpdateQualification(
        Guid employeeId,
        Guid id,
        QualificationRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await records.SaveQualificationAsync(
                Caller(), employeeId, id, request, cancellationToken),
            "Qualification updated.");

    [HttpDelete("qualifications/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Delete)]
    public async Task<IActionResult> RemoveQualification(
        Guid employeeId,
        Guid id,
        CancellationToken cancellationToken) =>
        RespondRemoval(
            await records.RemoveQualificationAsync(Caller(), employeeId, id, cancellationToken),
            "Qualification removed.");

    // ── background checks ───────────────────────────────────────────────────

    [HttpGet("background-checks")]
    [ProducesResponseType<IReadOnlyList<BackgroundCheckDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> BackgroundChecks(
        Guid employeeId,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<BackgroundCheckDto>? held =
            await records.BackgroundChecksAsync(Caller(), employeeId, cancellationToken);

        return held is null ? NotFoundEmployee<IReadOnlyList<BackgroundCheckDto>>() : Ok(held);
    }

    [HttpPost("background-checks")]
    [ProducesResponseType<BackgroundCheckDto>(StatusCodes.Status201Created)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> AddBackgroundCheck(
        Guid employeeId,
        BackgroundCheckRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await records.SaveBackgroundCheckAsync(
                Caller(), employeeId, null, request, cancellationToken),
            "Background check added.",
            created: true);

    [HttpPut("background-checks/{id:guid}")]
    [ProducesResponseType<BackgroundCheckDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> UpdateBackgroundCheck(
        Guid employeeId,
        Guid id,
        BackgroundCheckRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await records.SaveBackgroundCheckAsync(
                Caller(), employeeId, id, request, cancellationToken),
            "Background check updated.");

    [HttpDelete("background-checks/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Delete)]
    public async Task<IActionResult> RemoveBackgroundCheck(
        Guid employeeId,
        Guid id,
        CancellationToken cancellationToken) =>
        RespondRemoval(
            await records.RemoveBackgroundCheckAsync(
                Caller(), employeeId, id, cancellationToken),
            "Background check removed.");

    // ── preferences ─────────────────────────────────────────────────────────

    [HttpGet("preferences")]
    [ProducesResponseType<PreferencesDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Preferences(
        Guid employeeId,
        CancellationToken cancellationToken)
    {
        PreferencesDto? held =
            await records.PreferencesAsync(Caller(), employeeId, cancellationToken);

        return held is null ? NotFoundEmployee<PreferencesDto>() : Ok(held);
    }

    [HttpPut("preferences")]
    [ProducesResponseType<PreferencesDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> SavePreferences(
        Guid employeeId,
        PreferencesRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await records.SavePreferencesAsync(Caller(), employeeId, request, cancellationToken),
            "Preferences saved.");

    // ── guarantors ──────────────────────────────────────────────────────────

    // Replaced wholesale rather than edited one at a time: there are at most two, their
    // ID documents are filed against the positions, and a partial update is how a
    // guarantor's name comes to sit against somebody else's passport.
    [HttpPut("guarantors")]
    [ProducesResponseType<IReadOnlyList<GuarantorRecordDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> SaveGuarantors(
        Guid employeeId,
        IReadOnlyList<GuarantorRecordRequest> request,
        CancellationToken cancellationToken) =>
        Respond(
            await records.SaveGuarantorsAsync(
                Caller(), employeeId, request ?? [], cancellationToken),
            "Guarantors saved.");

    // ── timeline ────────────────────────────────────────────────────────────

    [HttpGet("timeline")]
    [ProducesResponseType<IReadOnlyList<TimelineEntryDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Timeline(
        Guid employeeId,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<TimelineEntryDto>? held =
            await records.TimelineAsync(Caller(), employeeId, cancellationToken);

        return held is null ? NotFoundEmployee<IReadOnlyList<TimelineEntryDto>>() : Ok(held);
    }

    // ── shared ──────────────────────────────────────────────────────────────

    // Not found for somebody out of reach, the same answer as an employee who does not
    // exist: telling somebody an id is real but none of their business is itself a fact
    // about the directory.
    private IActionResult NotFoundEmployee<T>() =>
        Failure<T>(MoteeStatusCodes.NotFound, "Employee not found.");

    private IActionResult Respond<T>(
        ProfileRecordResult<T> result,
        string message,
        bool created = false)
    {
        if (!result.Succeeded)
        {
            return Failure<T>(StatusFor(result.Outcome), MessageFor(result.Outcome));
        }

        return created
            ? CreatedEnvelope(result.Record!, message)
            : Ok(result.Record!, message);
    }

    private IActionResult RespondRemoval(ProfileRecordOutcome outcome, string message) =>
        outcome == ProfileRecordOutcome.Succeeded
            ? Ok<object?>(null, message)
            : Failure<object?>(StatusFor(outcome), MessageFor(outcome));

    private static string StatusFor(ProfileRecordOutcome outcome) => outcome switch
    {
        ProfileRecordOutcome.NotFound => MoteeStatusCodes.NotFound,
        ProfileRecordOutcome.WrongEmployee => MoteeStatusCodes.Conflict,
        _ => MoteeStatusCodes.InvalidRequest,
    };

    private static string MessageFor(ProfileRecordOutcome outcome) => outcome switch
    {
        ProfileRecordOutcome.NotFound => "Not found.",
        ProfileRecordOutcome.WrongEmployee => "That record belongs to another employee.",
        ProfileRecordOutcome.TitleRequired => "A qualification needs a title.",
        ProfileRecordOutcome.DatesOutOfOrder =>
            "An expiry date cannot come before the date it was awarded or issued.",
        ProfileRecordOutcome.TooManyGuarantors => "An employee may have at most two guarantors.",
        ProfileRecordOutcome.DuplicatePosition =>
            "Two guarantors cannot share a position, because their ID documents are filed "
            + "against it.",
        ProfileRecordOutcome.GuarantorNameRequired =>
            "A guarantor needs a name and a relationship.",
        _ => "Could not save.",
    };
}
