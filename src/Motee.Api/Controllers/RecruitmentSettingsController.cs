using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Application.Recruitment;
using Motee.Domain.Authorization;

namespace Motee.Api.Controllers;

// What a company wants to happen automatically once a candidate says yes.
//
// Always answers, even for a company that has never saved anything: the
// defaults are the settings they were given, and a 404 here would make every
// caller invent its own idea of what "not configured" means.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/recruitment/settings")]
public class RecruitmentSettingsController(
    IRecruitmentSettingsService settings) : ApiControllerBase
{
    // Recruitment's own grant rather than the vacancy one. This decides what
    // happens after a candidate accepts, which is the recruiter's half of the
    // chain, not the half Finance signs off.
    private const string Module = "talent.recruitment";

    [HttpGet]
    [ProducesResponseType<RecruitmentSettingsDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Get(CancellationToken cancellationToken) =>
        Ok(await settings.GetAsync(cancellationToken));

    // Company-wide reach, by the same rule as the other settings. Found by the B19
    // sweep: these are the company's hiring defaults — the stages, the scorecard, what a
    // public application asks — and they are not one team's to change.
    [HttpPut]
    [ProducesResponseType<RecruitmentSettingsDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit, MinimumScope = DataScopeKind.All)]
    public async Task<IActionResult> Save(
        RecruitmentSettingsRequest request,
        CancellationToken cancellationToken) =>
        Ok(await settings.SaveAsync(request, cancellationToken), "Settings saved.");
}
