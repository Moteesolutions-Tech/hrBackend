using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Application.Attendance;
using Motee.Application.Common;
using Motee.Domain.Authorization;

namespace Motee.Api.Controllers;

// The contracted hours a company runs, and who is on which.
//
// Behind the attendance module rather than employees, because this is what attendance
// judges against — "late", "overtime" and "absent" have no meaning without it.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/attendance/schedules")]
public class WorkSchedulesController(
    IWorkScheduleService schedules,
    ICurrentEmployee currentEmployee) : ApiControllerBase
{
    private const string Module = "time-payroll.attendance";

    [HttpGet]
    [ProducesResponseType<IReadOnlyList<WorkScheduleDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> List(CancellationToken cancellationToken) =>
        Ok(await schedules.ListAsync(cancellationToken));

    // Your own hours, without the attendance module.
    //
    // No permission attribute, for the same reason as the rest of self-service:
    // needing the module to see what time you start would mean granting every member
    // of staff the screen that configures the whole company's shifts.
    [HttpGet("mine")]
    [RequiresEmployee]
    [ProducesResponseType<WorkScheduleDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Mine(CancellationToken cancellationToken)
    {
        // Non-null: the filter above turned the alternative away.
        Guid employeeId = (await currentEmployee.IdAsync(cancellationToken))!.Value;

        WorkScheduleDto? schedule = await schedules.EffectiveForAsync(employeeId, cancellationToken);

        return schedule is null
            ? Failure<WorkScheduleDto>(
                MoteeStatusCodes.NotFound, "No working hours are configured.")
            : Ok(schedule);
    }

    // What they may ask to be moved onto, for the form that raises the request.
    //
    // Ungated for the same reason as /mine: an employee choosing between "Standard" and
    // "Late shift" should not need the screen that configures either.
    [HttpGet("choices")]
    [RequiresEmployee]
    [ProducesResponseType<IReadOnlyList<WorkScheduleDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Choices(CancellationToken cancellationToken) =>
        Ok(await schedules.ChoicesAsync(cancellationToken));

    [HttpGet("{id:guid}")]
    [ProducesResponseType<WorkScheduleDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        WorkScheduleDto? schedule = await schedules.GetAsync(id, cancellationToken);

        return schedule is null
            ? Failure<WorkScheduleDto>(MoteeStatusCodes.NotFound, "Work schedule not found.")
            : Ok(schedule);
    }

    // The hours one person is held to, resolved — their own, or the company default.
    // The one question attendance asks for every judgement it makes.
    // One named person's hours, so more than your own records: the caller's own
    // resolved schedule is work-schedules/mine, which takes the id from the token.
    [HttpGet("for/{employeeId:guid}")]
    [ProducesResponseType<WorkScheduleDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View, MinimumScope = DataScopeKind.DirectReports)]
    public async Task<IActionResult> For(Guid employeeId, CancellationToken cancellationToken)
    {
        WorkScheduleDto? schedule = await schedules.EffectiveForAsync(employeeId, cancellationToken);

        return schedule is null
            ? Failure<WorkScheduleDto>(
                MoteeStatusCodes.NotFound,
                "No working hours could be resolved for that employee.")
            : Ok(schedule);
    }

    [HttpPost]
    [ProducesResponseType<WorkScheduleDto>(StatusCodes.Status201Created)]
    [RequiresPermission(Module, PermissionAction.Create, MinimumScope = DataScopeKind.All)]
    public async Task<IActionResult> Create(
        WorkScheduleRequest request,
        CancellationToken cancellationToken)
    {
        WorkScheduleResult result = await schedules.CreateAsync(request, cancellationToken);

        return result.Succeeded
            ? CreatedEnvelope(result.Schedule!, "Work schedule created.")
            : Failure<WorkScheduleDto>(StatusFor(result.Outcome), MessageFor(result.Outcome));
    }

    // Company-wide reach, like the other three writes to a schedule itself.
    //
    // Reported as B19. A work schedule is one of the company's own patterns, not one
    // person's: editing "Night Shift" changes the hours of everybody on it, whichever
    // team they are in. The seeded Line Manager level holds Edit on this module over
    // their direct reports, and Edit was all these asked for.
    [HttpPut("{id:guid}")]
    [ProducesResponseType<WorkScheduleDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit, MinimumScope = DataScopeKind.All)]
    public async Task<IActionResult> Update(
        Guid id,
        WorkScheduleRequest request,
        CancellationToken cancellationToken)
    {
        WorkScheduleResult result = await schedules.UpdateAsync(id, request, cancellationToken);

        return result.Succeeded
            ? Ok(result.Schedule!, "Work schedule updated.")
            : Failure<WorkScheduleDto>(StatusFor(result.Outcome), MessageFor(result.Outcome));
    }

    [HttpPost("{id:guid}/default")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit, MinimumScope = DataScopeKind.All)]
    public async Task<IActionResult> MakeDefault(Guid id, CancellationToken cancellationToken)
    {
        WorkScheduleOutcome outcome = await schedules.MakeDefaultAsync(id, cancellationToken);

        return outcome == WorkScheduleOutcome.Succeeded
            ? Ok<object?>(null, "Default working hours changed.")
            : Failure<object?>(StatusFor(outcome), MessageFor(outcome));
    }

    // Not a company-wide write — a manager may move their own team between existing
    // patterns — so this keeps Edit and gains the narrowing the service now applies.
    //
    // The floor matches the read at /for/{employeeId}: more than just your own records,
    // because which hours somebody is held to is not theirs to set.
    [HttpPut("employees/{employeeId:guid}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [RequiresPermission(
        Module, PermissionAction.Edit, MinimumScope = DataScopeKind.DirectReports)]
    public async Task<IActionResult> Assign(
        Guid employeeId,
        AssignWorkScheduleRequest request,
        CancellationToken cancellationToken)
    {
        WorkScheduleOutcome outcome = await schedules.AssignAsync(
            employeeId, request.ScheduleId, Caller(), cancellationToken);

        return outcome == WorkScheduleOutcome.Succeeded
            ? Ok<object?>(null, "Working hours assigned.")
            : Failure<object?>(StatusFor(outcome), MessageFor(outcome));
    }

    // ── one person's own hours ──────────────────────────────────────────────

    // B34. Hours for one person, without a pattern on the company's list.
    //
    // The only way to give somebody different hours was to create a shared pattern for
    // them, so a company with four part-timers had a list of patterns that was a list of
    // employees. Same rules as a shared pattern, same narrowing as assigning one: a
    // manager may set their own team's hours and nobody else's.
    [HttpPut("employees/{employeeId:guid}/own")]
    [ProducesResponseType<WorkScheduleDto>(StatusCodes.Status200OK)]
    [RequiresPermission(
        Module, PermissionAction.Edit, MinimumScope = DataScopeKind.DirectReports)]
    public async Task<IActionResult> SaveOwnHours(
        Guid employeeId,
        OwnHoursRequest request,
        CancellationToken cancellationToken)
    {
        WorkScheduleResult result = await schedules.SaveOwnHoursAsync(
            employeeId, request, Caller(), cancellationToken);

        return result.Succeeded
            ? Ok(result.Schedule!, "Working hours saved.")
            : Failure<WorkScheduleDto>(StatusFor(result.Outcome), MessageFor(result.Outcome));
    }

    // Their own hours, or nothing when they are on one of the company's patterns.
    //
    // Distinct from /for/{employeeId}, which always answers with something: this is how a
    // profile screen decides between showing a pattern picker and showing the hours.
    [HttpGet("employees/{employeeId:guid}/own")]
    [ProducesResponseType<WorkScheduleDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View, MinimumScope = DataScopeKind.DirectReports)]
    public async Task<IActionResult> OwnHours(Guid employeeId, CancellationToken cancellationToken)
    {
        WorkScheduleDto? own = await schedules.OwnHoursAsync(
            employeeId, Caller(), cancellationToken);

        return own is null
            ? Failure<WorkScheduleDto>(
                MoteeStatusCodes.NotFound,
                "That employee is on one of the company's patterns.")
            : Ok(own);
    }

    // Back onto a shared pattern, or onto the company default when none is named. Their
    // own hours go with them.
    [HttpDelete("employees/{employeeId:guid}/own")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [RequiresPermission(
        Module, PermissionAction.Edit, MinimumScope = DataScopeKind.DirectReports)]
    public async Task<IActionResult> ClearOwnHours(
        Guid employeeId,
        [FromQuery] Guid? scheduleId,
        CancellationToken cancellationToken)
    {
        WorkScheduleOutcome outcome = await schedules.ClearOwnHoursAsync(
            employeeId, scheduleId, Caller(), cancellationToken);

        return outcome == WorkScheduleOutcome.Succeeded
            ? Ok<object?>(null, "Working hours cleared.")
            : Failure<object?>(StatusFor(outcome), MessageFor(outcome));
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Delete, MinimumScope = DataScopeKind.All)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        WorkScheduleOutcome outcome = await schedules.DeleteAsync(id, cancellationToken);

        return outcome == WorkScheduleOutcome.Succeeded
            ? Ok<object?>(null, "Work schedule deleted.")
            : Failure<object?>(StatusFor(outcome), MessageFor(outcome));
    }

    private static string StatusFor(WorkScheduleOutcome outcome) => outcome switch
    {
        WorkScheduleOutcome.NotFound or WorkScheduleOutcome.EmployeeNotFound =>
            MoteeStatusCodes.NotFound,
        WorkScheduleOutcome.DuplicateName or WorkScheduleOutcome.InUse
            or WorkScheduleOutcome.IsDefault
            or WorkScheduleOutcome.PersonalSchedule => MoteeStatusCodes.Conflict,
        _ => MoteeStatusCodes.InvalidRequest,
    };

    private static string MessageFor(WorkScheduleOutcome outcome) => outcome switch
    {
        WorkScheduleOutcome.NotFound => "Work schedule not found.",
        WorkScheduleOutcome.EmployeeNotFound => "Employee not found.",
        WorkScheduleOutcome.DuplicateName => "A work schedule with that name already exists.",
        WorkScheduleOutcome.PersonalSchedule =>
            "Those are one person's own hours. They are managed on that employee's record.",
        WorkScheduleOutcome.NoWorkingDays =>
            "A work schedule needs at least one working day.",
        WorkScheduleOutcome.InvalidHours =>
            "Start and end times must differ, and the grace period cannot be negative.",
        WorkScheduleOutcome.BreakLongerThanShift =>
            "The break is longer than the shift it is taken from, which leaves no paid hours.",

        // Says what to do, because the obvious next click is the one that is refused.
        WorkScheduleOutcome.InUse =>
            "People are on this schedule. Move them to another one before deleting it — "
            + "deleting it would change what counts as late for them.",
        WorkScheduleOutcome.IsDefault =>
            "This is the default schedule and catches anybody hired without a choice. "
            + "Make another one the default first.",
        _ => "Could not save the work schedule.",
    };
}

public sealed record AssignWorkScheduleRequest
{
    // Null puts them back on the company default, which is a choice rather than an
    // omission — it is how somebody comes off a night shift.
    public Guid? ScheduleId { get; init; }
}
