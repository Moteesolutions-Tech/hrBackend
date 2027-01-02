using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Api.Http;
using Motee.Application.Common;
using Motee.Application.Compensation;
using Motee.Domain.Authorization;

namespace Motee.Api.Controllers;

// What people are paid, and the chain that changes it.
//
// Everything on the HR side is gated on employee.pay — the permission that existed
// with exactly one use, on a report column, while the figure itself was written at
// intake and read nowhere. Deliberately not organization.employees: that key is held
// by HR Manager, Line Manager, Recruiter, Auditor and Read Only between them, and a
// recruiter who may create an employee record has no business reading the salaries of
// everyone already on it.
//
// There is no approve or reject endpoint here, which is the point. A salary becomes
// real along exactly one path — the approval chain — so a company's answer to "who
// signed this off" is always the chain's history rather than "somebody called the
// endpoint".
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}")]
public class CompensationController(ICompensationService compensation) : ApiControllerBase
{
    private const string Module = "employee.pay";

    private const string NoPayRecorded = "No pay is recorded for this employee.";

    // Everyone whose pay the caller may see, with each person's changes.
    //
    // Paged and reach-narrowed: a line manager asking for this gets their own team.
    // The screen filters the rows it is given rather than asking for a filtered set,
    // which is why there is no query here beyond the page.
    [HttpGet("compensation")]
    [ProducesResponseType<PagedResult<CompensationRecordDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> List(
        [FromQuery] PagedQuery query,
        CancellationToken cancellationToken) =>
        Ok(await compensation.ListAsync(query, Caller(), cancellationToken));

    // One's own pay. Behind nothing but a login, like every other self-service read:
    // employee.pay is the permission to see *other people's* salaries, and requiring it
    // here would mean nobody could see their own.
    //
    // A literal segment rather than the guid route below, so "me" resolves without the
    // caller having to know their own employee id.
    [Authorize]
    [HttpGet("employees/me/compensation")]
    [ProducesResponseType<MyCompensationDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Mine(CancellationToken cancellationToken) =>
        await compensation.MineAsync(cancellationToken) is MyCompensationDto mine
            ? Ok(mine)
            : Failure<MyCompensationDto>(
                MoteeStatusCodes.NotFound, "You have no employee record here.");

    [HttpGet("employees/{employeeId:guid}/compensation")]
    [ProducesResponseType<CompensationDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Get(
        Guid employeeId,
        CancellationToken cancellationToken) =>
        await compensation.ForAsync(employeeId, Caller(), cancellationToken)
            is CompensationDto pay
            ? Ok(pay)
            : Failure<CompensationDto>(MoteeStatusCodes.NotFound, NoPayRecorded);

    [HttpGet("employees/{employeeId:guid}/compensation/history")]
    [ProducesResponseType<IReadOnlyList<SalaryChangeDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> History(
        Guid employeeId,
        CancellationToken cancellationToken) =>
        await compensation.HistoryAsync(employeeId, Caller(), cancellationToken)
            is IReadOnlyList<SalaryChangeDto> history
            ? Ok(history)
            : Failure<IReadOnlyList<SalaryChangeDto>>(MoteeStatusCodes.NotFound, NoPayRecorded);

    // Starts the chain. The salary itself does not move until the chain approves it and
    // the effective date arrives — two separate things, and a raise agreed in advance is
    // the ordinary case.
    [HttpPost("employees/{employeeId:guid}/compensation/changes")]
    [ProducesResponseType<SalaryChangeDto>(StatusCodes.Status201Created)]
    [RequiresPermission(Module, PermissionAction.Create)]
    public async Task<IActionResult> RequestChange(
        Guid employeeId,
        SalaryChangeRequest request,
        CancellationToken cancellationToken)
    {
        SalaryChangeResult result = await compensation.RequestAsync(
            employeeId, request, Caller(), cancellationToken);

        return result.Succeeded
            ? CreatedEnvelope(result.Change!, "Salary change sent for approval.")
            // The approval engine's own sentence when it sent one: it names the
            // requirement that was not met, which the category cannot.
            : Failure<SalaryChangeDto>(
                StatusFor(result.Outcome),
                result.FailureReason ?? MessageFor(result.Outcome));
    }

    [HttpPost("employees/{employeeId:guid}/compensation/changes/{changeId:guid}/withdraw")]
    [ProducesResponseType<SalaryChangeDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Withdraw(
        Guid employeeId,
        Guid changeId,
        CancellationToken cancellationToken)
    {
        SalaryChangeResult result = await compensation.WithdrawAsync(
            employeeId, changeId, Caller(), cancellationToken);

        return result.Succeeded
            ? Ok(result.Change!, "Salary change withdrawn.")
            // The approval engine's own sentence when it sent one: it names the
            // requirement that was not met, which the category cannot.
            : Failure<SalaryChangeDto>(
                StatusFor(result.Outcome),
                result.FailureReason ?? MessageFor(result.Outcome));
    }

    private static string StatusFor(CompensationOutcome outcome) => outcome switch
    {
        CompensationOutcome.NoEmployeeRecord or CompensationOutcome.NotFound =>
            MoteeStatusCodes.NotFound,

        // Not a bad request: the request is fine and the record is not ready for it.
        CompensationOutcome.AlreadyPending or CompensationOutcome.NotPending =>
            MoteeStatusCodes.Conflict,

        CompensationOutcome.SignatureRequired => MoteeStatusCodes.SignatureRequired,

        _ => MoteeStatusCodes.InvalidRequest,
    };

    private static string MessageFor(CompensationOutcome outcome) => outcome switch
    {
        CompensationOutcome.NoEmployeeRecord or CompensationOutcome.NotFound => NoPayRecorded,

        CompensationOutcome.AlreadyPending =>
            "A salary change for this employee is already waiting for a decision.",

        CompensationOutcome.NotPending =>
            "That salary change has already been decided and cannot be withdrawn.",

        CompensationOutcome.AmountNotPositive => "A salary has to be more than zero.",

        CompensationOutcome.CurrencyMissing => "A salary needs a currency.",

        CompensationOutcome.NotAStartingSalary =>
            "This employee already has a salary history, so a starting salary cannot be "
            + "added. Use an increment, a promotion or an adjustment.",

        CompensationOutcome.EffectiveBeforeCurrent =>
            "A change cannot start before the salary it replaces.",

        CompensationOutcome.NoApprovalChain =>
            "No approval chain is set up for salary changes, so there is nobody to "
            + "decide this one.",

        CompensationOutcome.SignatureRequired =>
            "This salary change has to be signed before it can be sent for approval.",

        _ => "That salary change could not be recorded.",
    };
}
