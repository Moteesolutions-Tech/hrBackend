using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Application.Common;
using Motee.Application.Recruitment;
using Motee.Domain.Authorization;
using Motee.Domain.Recruitment;

namespace Motee.Api.Controllers;

// Internal mobility: the roles staff may apply for, and their own applications.
//
// Readable by anybody with an employee record rather than by whoever holds the
// recruitment module, which is the point of an internal jobs board — a vacancy nobody
// below HR can see is a vacancy filled from outside.
//
// What it does not return is the salary band. The board is read by the colleagues of
// whoever currently holds the role, and the band is close enough to their pay to be a
// disclosure nobody authorised.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}")]
public class InternalJobsController(
    IInternalJobService jobs,
    ICurrentEmployee currentEmployee) : ApiControllerBase
{
    [HttpGet("internal-jobs")]
    [RequiresEmployee]
    [ProducesResponseType<IReadOnlyList<InternalJobDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Openings(CancellationToken cancellationToken)
    {
        // Non-null: the filter above turned the alternative away. Passed through so the
        // board can mark what they have already applied for.
        Guid employeeId = (await currentEmployee.IdAsync(cancellationToken))!.Value;

        return Ok(await jobs.OpeningsAsync(employeeId, cancellationToken));
    }

    [HttpPost("internal-jobs/{id:guid}/applications")]
    [RequiresEmployee]
    [ProducesResponseType<InternalApplicationDto>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Apply(
        Guid id,
        InternalApplicationRequest request,
        CancellationToken cancellationToken)
    {
        Guid employeeId = (await currentEmployee.IdAsync(cancellationToken))!.Value;

        InternalApplicationResult result = await jobs.ApplyAsync(
            id, employeeId, request ?? new InternalApplicationRequest(), cancellationToken);

        return result.Succeeded
            ? CreatedEnvelope(result.Application!, "Application submitted.")
            : Failure<InternalApplicationDto>(StatusFor(result), MessageFor(result));
    }

    // Pulling an application. Theirs alone — a withdrawal somebody else made on their
    // behalf is not a withdrawal.
    [HttpDelete("internal-jobs/applications/{id:guid}")]
    [RequiresEmployee]
    [ProducesResponseType<InternalApplicationDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Withdraw(Guid id, CancellationToken cancellationToken)
    {
        Guid employeeId = (await currentEmployee.IdAsync(cancellationToken))!.Value;

        InternalApplicationResult result =
            await jobs.WithdrawAsync(id, employeeId, cancellationToken);

        return result.Succeeded
            ? Ok(result.Application!, "Application withdrawn.")
            : Failure<InternalApplicationDto>(StatusFor(result), MessageFor(result));
    }

    // One employee's applications, narrowed to the viewer's reach inside the service:
    // this is also how somebody reads their own, so gating it above the floor would
    // take that away.
    [HttpGet("employees/{employeeId:guid}/internal-applications")]
    [ProducesResponseType<IReadOnlyList<InternalApplicationDto>>(StatusCodes.Status200OK)]
    [RequiresPermission("organization.employees", PermissionAction.View)]
    public async Task<IActionResult> ForEmployee(
        Guid employeeId,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<InternalApplicationDto>? held =
            await jobs.ForEmployeeAsync(Caller(), employeeId, cancellationToken);

        return held is null
            ? Failure<IReadOnlyList<InternalApplicationDto>>(
                MoteeStatusCodes.NotFound, "Employee not found.")
            : Ok(held);
    }

    private static string StatusFor(InternalApplicationResult result) => result.Outcome switch
    {
        InternalJobOutcome.NotFound or InternalJobOutcome.EmployeeNotFound =>
            MoteeStatusCodes.NotFound,
        InternalJobOutcome.Refused when result.Refusal
            is InternalApplicationRefusal.AlreadyApplied
            or InternalApplicationRefusal.AlreadyClosed => MoteeStatusCodes.Conflict,
        InternalJobOutcome.Refused when result.Refusal == InternalApplicationRefusal.NotYours =>
            MoteeStatusCodes.Forbidden,
        _ => MoteeStatusCodes.InvalidRequest,
    };

    private static string MessageFor(InternalApplicationResult result) => result.Outcome switch
    {
        InternalJobOutcome.NotFound => "That role was not found.",
        InternalJobOutcome.EmployeeNotFound => "Employee not found.",
        InternalJobOutcome.Refused => result.Refusal switch
        {
            InternalApplicationRefusal.NotOpen =>
                "This role is not open to internal applications.",
            InternalApplicationRefusal.AlreadyApplied =>
                "You have already applied for this role.",
            InternalApplicationRefusal.AlreadyClosed =>
                "This application has already been decided.",
            InternalApplicationRefusal.NotYours => "That application is not yours.",

            // The question the form refused, where it named one.
            InternalApplicationRefusal.AnswerRefused =>
                result.Reason ?? "One of the answers could not be accepted.",

            InternalApplicationRefusal.UnknownFile =>
                "One of the attached files could not be found. Upload it again and resend.",

            _ => "Could not submit the application.",
        },
        _ => "Could not submit the application.",
    };
}
