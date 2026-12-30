using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Application.Authorization;
using Motee.Domain.Authorization;

namespace Motee.Api.Controllers;

// Who can do what, and to whose records. Behind admin.access-levels rather than the
// employees module: editing permissions is a different kind of act from editing
// people, and the person trusted with one is not automatically trusted with the
// other.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/access-levels")]
public class AccessLevelsController(
    IAccessLevelService accessLevels,
    IPermissionOverrideService overrides) : ApiControllerBase
{
    private const string Module = "admin.access-levels";

    [HttpGet]
    [ProducesResponseType<IReadOnlyList<AccessLevelDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> List(CancellationToken cancellationToken) =>
        Ok(await accessLevels.ListAsync(cancellationToken));

    // The catalogue the editor renders its matrix from — every module, every action,
    // and which actions imply which. Served rather than duplicated on the client,
    // because a matrix built from a stale list quietly stops offering new modules.
    [HttpGet("catalogue")]
    [ProducesResponseType<AccessLevelCatalogue>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public IActionResult Catalogue() =>
        Ok(new AccessLevelCatalogue
        {
            Modules = ModuleCatalogue.All,
            Actions = [.. Enum.GetValues<PermissionAction>()],
            ActionDependencies = Enum.GetValues<PermissionAction>()
                .ToDictionary(
                    action => action,
                    action => ActionDependencies.Expand([action])
                        .Where(dependency => dependency != action)
                        .ToArray()),
            ScopeKinds = [.. Enum.GetValues<DataScopeKind>().Where(kind => kind != DataScopeKind.None)],
        });

    [HttpGet("{id:guid}")]
    [ProducesResponseType<AccessLevelDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        AccessLevelDto? found = await accessLevels.GetAsync(id, cancellationToken);

        return found is null
            ? Failure<AccessLevelDto>(MoteeStatusCodes.NotFound, "Access level not found.")
            : Ok(found);
    }

    // Created as a draft. Activating it is a second, deliberate act — see the status
    // endpoint below.
    [HttpPost]
    [ProducesResponseType<AccessLevelDto>(StatusCodes.Status201Created)]
    [RequiresPermission(Module, PermissionAction.Create)]
    public async Task<IActionResult> Create(
        AccessLevelRequest request,
        CancellationToken cancellationToken)
    {
        AccessLevelResult result = await accessLevels.CreateAsync(request, cancellationToken);

        return result.Succeeded
            ? CreatedEnvelope(result.AccessLevel!, "Access level created as a draft.")
            : Failure<AccessLevelDto>(StatusFor(result.Outcome), MessageFor(result));
    }

    [HttpPut("{id:guid}")]
    [ProducesResponseType<AccessLevelDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Update(
        Guid id,
        AccessLevelRequest request,
        CancellationToken cancellationToken)
    {
        AccessLevelResult result = await accessLevels.UpdateAsync(id, request, cancellationToken);

        return result.Succeeded
            ? Ok(result.AccessLevel!, "Access level updated.")
            : Failure<AccessLevelDto>(StatusFor(result.Outcome), MessageFor(result));
    }

    // Activate, or withdraw. Deactivating takes effect at once for everyone holding
    // it, which is what makes it usable when access has to stop now.
    [HttpPost("{id:guid}/status")]
    [ProducesResponseType<AccessLevelDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> ChangeStatus(
        Guid id,
        ChangeAccessLevelStatusRequest request,
        CancellationToken cancellationToken)
    {
        AccessLevelResult result =
            await accessLevels.ChangeStatusAsync(id, request.Status, cancellationToken);

        return result.Succeeded
            ? Ok(result.AccessLevel!, $"Access level is now {request.Status}.")
            : Failure<AccessLevelDto>(StatusFor(result.Outcome), MessageFor(result));
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Delete)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        AccessLevelResult result = await accessLevels.DeleteAsync(id, cancellationToken);

        return result.Succeeded
            ? Ok<object?>(null, "Access level deleted.")
            : Failure<object?>(StatusFor(result.Outcome), MessageFor(result));
    }

    // Someone can hold several. What they permit is unioned; how far they reach is
    // the narrowest of them.
    [HttpPost("{id:guid}/holders")]
    [ProducesResponseType<AccessLevelDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Assign(
        Guid id,
        AssignAccessLevelRequest request,
        CancellationToken cancellationToken)
    {
        AccessLevelResult result =
            await accessLevels.AssignAsync(request.UserId, id, cancellationToken);

        return result.Succeeded
            ? Ok(result.AccessLevel!, "Access level assigned.")
            : Failure<AccessLevelDto>(StatusFor(result.Outcome), MessageFor(result));
    }

    [HttpDelete("{id:guid}/holders/{userId:guid}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Withdraw(
        Guid id,
        Guid userId,
        CancellationToken cancellationToken)
    {
        AccessLevelResult result = await accessLevels.WithdrawAsync(userId, id, cancellationToken);

        return result.Succeeded
            ? Ok<object?>(null, "Access level withdrawn.")
            : Failure<object?>(StatusFor(result.Outcome), MessageFor(result));
    }

    // ── overrides ───────────────────────────────────────────────────────────
    //
    // C3 — one person's permissions, adjusted on top of the levels they hold.
    //
    // Behind the same module as the levels themselves, and Administer rather than Edit:
    // granting somebody an exception to their standing access is configuring the
    // authorisation system, not editing a record inside it. Whoever may hand out
    // exceptions can hand one to themselves.

    // Everything the grid needs for one person: what they can do now, the levels
    // behind it, and which cells were overridden.
    [HttpGet("overrides/{userId:guid}")]
    [ProducesResponseType<EffectivePermissionsDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Overrides(Guid userId, CancellationToken cancellationToken)
    {
        EffectivePermissionsDto? effective =
            await overrides.EffectiveAsync(userId, cancellationToken);

        return effective is null
            ? Failure<EffectivePermissionsDto>(
                MoteeStatusCodes.NotFound, "That account is not a member of this company.")
            : Ok(effective);
    }

    [HttpPut("overrides/{userId:guid}")]
    [ProducesResponseType<IReadOnlyList<PermissionOverrideDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Administer)]
    public async Task<IActionResult> SaveOverrides(
        Guid userId,
        PermissionOverrideRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await overrides.SaveAsync(userId, request, cancellationToken),
            "Permission overrides saved.");

    [HttpDelete("overrides/{userId:guid}/{module}")]
    [ProducesResponseType<IReadOnlyList<PermissionOverrideDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Administer)]
    public async Task<IActionResult> ClearOverrides(
        Guid userId,
        string module,
        CancellationToken cancellationToken) =>
        Respond(
            await overrides.ClearAsync(userId, module, cancellationToken),
            "Back to inherited.");

    private IActionResult Respond(PermissionOverrideResult result, string message) =>
        result.Succeeded
            ? Ok(result.Overrides, message)
            : Failure<IReadOnlyList<PermissionOverrideDto>>(
                result.Outcome == PermissionOverrideOutcome.UserNotFound
                    ? MoteeStatusCodes.NotFound
                    : StatusFor(result.Refusal),
                MessageFor(result));

    // A refusal about what was sent is a bad request; one about the state the person is
    // in is a conflict.
    private static string StatusFor(PermissionOverrideRefusal refusal) => refusal switch
    {
        PermissionOverrideRefusal.OwnerCannotBeOverridden
            or PermissionOverrideRefusal.NoReachToBuildOn => MoteeStatusCodes.Conflict,

        _ => MoteeStatusCodes.InvalidRequest,
    };

    private static string MessageFor(PermissionOverrideResult result) =>
        result.Outcome == PermissionOverrideOutcome.UserNotFound
            ? "That account is not a member of this company."
            : result.Refusal switch
            {
                PermissionOverrideRefusal.UnknownModule => "No such module.",
                PermissionOverrideRefusal.ReasonRequired =>
                    "Say why this exception is being made.",
                PermissionOverrideRefusal.ReasonTooLong =>
                    $"Keep the reason under {PermissionOverrides.LongestReason} characters.",
                PermissionOverrideRefusal.ExpiryInThePast =>
                    "That expiry has already passed, so the override would never apply.",
                PermissionOverrideRefusal.NoReachToBuildOn =>
                    "This person's access levels reach no records, so granting an action "
                    + "would do nothing. Give them a level first.",
                PermissionOverrideRefusal.OwnerCannotBeOverridden =>
                    "The account owner bypasses every permission check, so an override "
                    + "would have no effect.",
                _ => "Could not save the overrides.",
            };

    private static string StatusFor(AccessLevelOutcome outcome) => outcome switch
    {
        AccessLevelOutcome.NotFound or AccessLevelOutcome.UserNotFound =>
            MoteeStatusCodes.NotFound,

        // Nothing about the request was malformed; the level is simply not in a state
        // that allows it.
        AccessLevelOutcome.DuplicateName
            or AccessLevelOutcome.NotAssignable
            or AccessLevelOutcome.InUse
            or AccessLevelOutcome.UsedByChain
            or AccessLevelOutcome.AlreadyHeld
            or AccessLevelOutcome.NotHeld
            or AccessLevelOutcome.StaleVersion => MoteeStatusCodes.Conflict,

        AccessLevelOutcome.UnknownModule => MoteeStatusCodes.InvalidRequest,

        _ => MoteeStatusCodes.InternalServerError,
    };

    // The outcome's standing message, unless the service wrote one for this particular
    // refusal. Only UsedByChain does, and it has to: "an approval chain uses it" without
    // saying which leaves somebody opening every chain to find out.
    private static string MessageFor(AccessLevelResult result) =>
        result.Reason ?? MessageFor(result.Outcome);

    private static string MessageFor(AccessLevelOutcome outcome) => outcome switch
    {
        AccessLevelOutcome.NotFound => "Access level not found.",
        AccessLevelOutcome.UserNotFound => "That user does not exist.",
        AccessLevelOutcome.DuplicateName => "An access level with that name already exists.",
        AccessLevelOutcome.UnknownModule => "That permission names a module we do not have.",
        AccessLevelOutcome.NotAssignable =>
            "Only an active access level can be assigned. Activate it first.",
        AccessLevelOutcome.InUse =>
            "People still hold that access level. Withdraw it from them, or deactivate it instead.",
        AccessLevelOutcome.AlreadyHeld => "They already hold that access level.",
        AccessLevelOutcome.NotHeld => "They do not hold that access level.",
        AccessLevelOutcome.StaleVersion => StaleRecord,
        _ => "Could not complete the request.",
    };
}

public sealed record ChangeAccessLevelStatusRequest
{
    public required AccessLevelStatus Status { get; init; }
}

public sealed record AssignAccessLevelRequest
{
    public required Guid UserId { get; init; }
}

// Everything the permissions editor needs to render itself, from the one place that
// decides it.
public sealed record AccessLevelCatalogue
{
    public required IReadOnlyList<string> Modules { get; init; }

    public required IReadOnlyList<PermissionAction> Actions { get; init; }

    // approve implies view; administer implies view and edit. The editor ticks them
    // for you, and the server expands them again on save regardless.
    public required IReadOnlyDictionary<PermissionAction, PermissionAction[]> ActionDependencies { get; init; }

    public required IReadOnlyList<DataScopeKind> ScopeKinds { get; init; }
}
