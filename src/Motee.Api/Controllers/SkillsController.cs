using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Application.Skills;
using Motee.Domain.Authorization;
using Motee.Domain.Skills;

namespace Motee.Api.Controllers;

// The skill catalogue, and where the company is short of one.
//
// Gated on the employees module rather than a module of its own: a skill is a fact
// about what the workforce can do, and the people who curate the catalogue are the
// people who maintain the org structure. The catalogue itself names nobody, so reading
// it needs no more than the floor — the gap does, because a shortfall is arithmetic
// over people.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}")]
public class SkillsController(ISkillService skills) : ApiControllerBase
{
    private const string Module = "organization.employees";

    // The company's own list of skills. Not personal data, and an employee has to read
    // it to record their own.
    [HttpGet("skills")]
    [ProducesResponseType<IReadOnlyList<SkillDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> List(
        [FromQuery] bool includeRetired,
        CancellationToken cancellationToken) =>
        Ok(await skills.ListAsync(includeRetired, cancellationToken));

    [HttpPost("skills")]
    [ProducesResponseType<SkillDto>(StatusCodes.Status201Created)]
    [RequiresPermission(Module, PermissionAction.Create)]
    public async Task<IActionResult> Create(
        SkillRequest request,
        CancellationToken cancellationToken) =>
        Respond(await skills.CreateAsync(request, cancellationToken), created: true);

    [HttpPut("skills/{id:guid}")]
    [ProducesResponseType<SkillDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Update(
        Guid id,
        SkillRequest request,
        CancellationToken cancellationToken) =>
        Respond(await skills.UpdateAsync(id, request, cancellationToken));

    // Retired rather than deleted where anybody has been assessed against it or a job
    // asks for it, which is why this DELETE sometimes does not delete. The message says
    // which happened rather than leaving somebody to wonder why it is still listed.
    [HttpDelete("skills/{id:guid}")]
    [ProducesResponseType<SkillDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Delete)]
    public async Task<IActionResult> Remove(Guid id, CancellationToken cancellationToken) =>
        Respond(await skills.RemoveAsync(id, cancellationToken));

    // One employee's skills, narrowed to the viewer's reach inside the service: this is
    // also how somebody reads their own, so gating it above the floor would take that
    // away.
    [HttpGet("employees/{employeeId:guid}/skills")]
    [ProducesResponseType<IReadOnlyList<EmployeeSkillDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> ForEmployee(
        Guid employeeId,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<EmployeeSkillDto>? held =
            await skills.ForEmployeeAsync(Caller(), employeeId, cancellationToken);

        return held is null
            ? Failure<IReadOnlyList<EmployeeSkillDto>>(
                MoteeStatusCodes.NotFound, "Employee not found.")
            : Ok(held);
    }

    // Replaced wholesale, which is what the assessment screen does: it submits the list
    // it is holding, and patching one at a time would make a removal indistinguishable
    // from an omission.
    [HttpPut("employees/{employeeId:guid}/skills")]
    [ProducesResponseType<IReadOnlyList<EmployeeSkillDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> SaveForEmployee(
        Guid employeeId,
        IReadOnlyList<EmployeeSkillRequest> request,
        CancellationToken cancellationToken)
    {
        EmployeeSkillResult result = await skills.SaveForEmployeeAsync(
            Caller(), employeeId, request ?? [], cancellationToken);

        return result.Succeeded
            ? Ok(result.Skills!, "Skills saved.")
            : Failure<IReadOnlyList<EmployeeSkillDto>>(
                StatusFor(result.Outcome), MessageFor(result.Outcome, result.Offending));
    }

    // Where the company is short. Gated above the floor because it is arithmetic over
    // people, and narrowed inside the service so a department-scoped manager sees their
    // own departments' shortfall rather than the company's.
    [HttpGet("workforce/skills-gap")]
    [ProducesResponseType<IReadOnlyList<SkillGap>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View, MinimumScope = DataScopeKind.DirectReports)]
    public async Task<IActionResult> Gap(
        [FromQuery] SkillGapQuery query,
        CancellationToken cancellationToken) =>
        Ok(await skills.GapAsync(Caller(), query, cancellationToken));

    private IActionResult Respond(SkillResult result, bool created = false)
    {
        if (!result.Succeeded)
        {
            return Failure<SkillDto>(
                StatusFor(result.Outcome), MessageFor(result.Outcome, result.Offending));
        }

        string message = result.Outcome switch
        {
            SkillOutcome.Retired =>
                "People have been assessed against this skill or a job asks for it, so it "
                + "has been retired rather than deleted.",
            _ when created => "Skill added.",
            _ => "Skill saved.",
        };

        return created ? CreatedEnvelope(result.Skill!, message) : Ok(result.Skill!, message);
    }

    private static string StatusFor(SkillOutcome outcome) => outcome switch
    {
        SkillOutcome.NotFound or SkillOutcome.EmployeeNotFound => MoteeStatusCodes.NotFound,
        SkillOutcome.DuplicateName => MoteeStatusCodes.Conflict,
        _ => MoteeStatusCodes.InvalidRequest,
    };

    private static string MessageFor(SkillOutcome outcome, string? offending) => outcome switch
    {
        SkillOutcome.NotFound => "Skill not found.",
        SkillOutcome.EmployeeNotFound => "Employee not found.",
        SkillOutcome.NameRequired => "A skill needs a name.",
        SkillOutcome.DuplicateName => $"A skill called \"{offending}\" already exists.",
        SkillOutcome.DuplicateSkill =>
            "The same skill appears twice, so the proficiency is ambiguous.",
        SkillOutcome.UnknownSkill =>
            "One of those skills is not in the company's catalogue.",
        _ => "Could not save.",
    };
}
