using Motee.Domain.Authorization;

namespace Motee.Application.Authorization;

// One person's permissions, adjusted on top of the levels they hold.
//
// Saved per person and per module. The screen shows one row of seven actions, each
// inherited, granted or revoked, and saves that row — so a save replaces that module's
// overrides for that person outright. A patch would make clearing one cell impossible
// to express, which is the same reason an employee's skills and a scenario's
// adjustments are replaced whole.
public interface IPermissionOverrideService
{
    Task<IReadOnlyList<PermissionOverrideDto>> ForUserAsync(
        Guid userId,
        CancellationToken cancellationToken = default);

    // Everything the screen needs to draw the grid for somebody other than the caller:
    // what they can do now, the levels behind it, and which cells were overridden.
    //
    // Served rather than left to the client to merge. The resolution rules — union
    // across levels, intersect on scope, grants pulling in their dependencies,
    // revocations cascading over them — are the enforcement rules, and a client that
    // re-implements them will eventually draw a grid the API disagrees with.
    Task<EffectivePermissionsDto?> EffectiveAsync(
        Guid userId,
        CancellationToken cancellationToken = default);

    Task<PermissionOverrideResult> SaveAsync(
        Guid userId,
        PermissionOverrideRequest request,
        CancellationToken cancellationToken = default);

    // Back to inherited for a whole module.
    Task<PermissionOverrideResult> ClearAsync(
        Guid userId,
        string module,
        CancellationToken cancellationToken = default);
}

public sealed record PermissionOverrideRequest
{
    public required string Module { get; init; }

    // Every cell the screen is saving. A cell left out, or sent with no effect, is
    // inherited — the two say the same thing, and the row is removed either way.
    public IReadOnlyList<PermissionOverrideCell> Cells { get; init; } = [];

    public required string Reason { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }
}

public sealed record PermissionOverrideCell
{
    public required PermissionAction Action { get; init; }

    // Null is inherited.
    public OverrideEffect? Effect { get; init; }
}

public sealed record PermissionOverrideDto
{
    public required Guid Id { get; init; }

    public required string Module { get; init; }

    public required PermissionAction Action { get; init; }

    public required OverrideEffect Effect { get; init; }

    public required string Reason { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }

    // Resolved on read, so a rename cannot leave a stale name on an override.
    public string? SetBy { get; init; }

    public required DateTimeOffset SetAt { get; init; }

    // False once the expiry has passed. Still listed, because the screen shows what
    // somebody decided and when it lapsed — a row that vanished on its end date would
    // leave an access change nobody can account for.
    public required bool Applies { get; init; }
}

public sealed record EffectivePermissionsDto
{
    public required Guid UserId { get; init; }

    public required string Name { get; init; }

    // What they can actually do: the levels, then the overrides.
    public required IReadOnlyList<ModulePermission> Permissions { get; init; }

    // The levels' scope, untouched by any override.
    public required DataScope Scope { get; init; }

    public required IReadOnlyList<string> AccessLevels { get; init; }

    // The owner bypasses every check, so the grid should say so rather than render a
    // matrix that does not describe them.
    public required bool IsOwner { get; init; }

    public required IReadOnlyList<PermissionOverrideDto> Overrides { get; init; }
}

public enum PermissionOverrideOutcome
{
    Succeeded,
    UserNotFound,
    Refused,
}

public sealed record PermissionOverrideResult
{
    public required PermissionOverrideOutcome Outcome { get; init; }

    public PermissionOverrideRefusal Refusal { get; init; } = PermissionOverrideRefusal.None;

    public IReadOnlyList<PermissionOverrideDto> Overrides { get; init; } = [];

    public bool Succeeded => Outcome == PermissionOverrideOutcome.Succeeded;

    public static PermissionOverrideResult Failed(PermissionOverrideOutcome outcome) =>
        new() { Outcome = outcome };

    public static PermissionOverrideResult Refused(PermissionOverrideRefusal refusal) =>
        new() { Outcome = PermissionOverrideOutcome.Refused, Refusal = refusal };

    public static PermissionOverrideResult Ok(IReadOnlyList<PermissionOverrideDto> overrides) =>
        new() { Outcome = PermissionOverrideOutcome.Succeeded, Overrides = overrides };
}
