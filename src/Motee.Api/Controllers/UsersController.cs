using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Application.Authorization;
using Motee.Domain.Authorization;

namespace Motee.Api.Controllers;

[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/users")]
public class UsersController(ITenantUserService users) : ApiControllerBase
{
    // The same module as the levels themselves. Seeing who holds what and changing who
    // holds what are one job done on one screen, and splitting the permission would let
    // someone assign a level to a person they are not allowed to see.
    // Managing accounts, as distinct from defining what a role may do.
    private const string Module = "admin.users";

    [HttpGet]
    [ProducesResponseType<IReadOnlyList<TenantUserDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> List(CancellationToken cancellationToken) =>
        Ok(await users.ListAsync(cancellationToken));

    // Lock, restrict, revoke, or put back — one route rather than four, because they are
    // one decision with four answers and a screen that can set any of them should not
    // have to know which verb each needs.
    //
    // Behind Edit: barring somebody is managing an account, not deleting it. The row
    // survives either way — see MembershipStatus.Suspended.
    [HttpPut("{id:guid}/state")]
    [ProducesResponseType<TenantUserDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> SetState(
        Guid id,
        AccountStateRequest request,
        CancellationToken cancellationToken)
    {
        TenantUserResult result = await users.SetStateAsync(id, request, cancellationToken);

        return result.Succeeded
            ? Ok(result.User!, MessageFor(request.State))
            : Failure<TenantUserDto>(StatusFor(result.Outcome), MessageFor(result.Outcome));
    }

    private static string MessageFor(ManagedAccountState state) => state switch
    {
        ManagedAccountState.Locked => "Account locked.",
        ManagedAccountState.Restricted => "Account restricted.",
        ManagedAccountState.Revoked => "Access revoked.",
        _ => "Account restored.",
    };

    private static string StatusFor(TenantUserOutcome outcome) => outcome switch
    {
        TenantUserOutcome.NotFound => MoteeStatusCodes.NotFound,
        TenantUserOutcome.CannotActOnOwner or TenantUserOutcome.CannotActOnSelf =>
            MoteeStatusCodes.Forbidden,
        _ => MoteeStatusCodes.InvalidRequest,
    };

    private static string MessageFor(TenantUserOutcome outcome) => outcome switch
    {
        TenantUserOutcome.NotFound => "No such account at this company.",
        TenantUserOutcome.CannotActOnOwner =>
            "The account owner cannot be locked out of their own company.",
        TenantUserOutcome.CannotActOnSelf => "You cannot change your own account's access.",
        TenantUserOutcome.ReasonRequired => "Say why, so the change can be explained later.",
        _ => "Could not change the account.",
    };
}
