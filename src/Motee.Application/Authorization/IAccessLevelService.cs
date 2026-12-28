using Motee.Domain.Authorization;

namespace Motee.Application.Authorization;

public interface IAccessLevelService
{
    Task<IReadOnlyList<AccessLevelDto>> ListAsync(CancellationToken cancellationToken = default);

    Task<AccessLevelDto?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    Task<AccessLevelResult> CreateAsync(
        AccessLevelRequest request,
        CancellationToken cancellationToken = default);

    Task<AccessLevelResult> UpdateAsync(
        Guid id,
        AccessLevelRequest request,
        CancellationToken cancellationToken = default);

    Task<AccessLevelResult> ChangeStatusAsync(
        Guid id,
        AccessLevelStatus status,
        CancellationToken cancellationToken = default);


    Task<AccessLevelResult> DeleteAsync(Guid id, CancellationToken cancellationToken = default);

    Task<AccessLevelResult> AssignAsync(
        Guid userId,
        Guid accessLevelId,
        CancellationToken cancellationToken = default);

    Task<AccessLevelResult> WithdrawAsync(
        Guid userId,
        Guid accessLevelId,
        CancellationToken cancellationToken = default);
}

public enum AccessLevelOutcome
{
    Succeeded,
    NotFound,
    DuplicateName,

    // A module id the catalogue does not contain. Usually a stale client, and storing
    // it would leave a permission nothing can ever evaluate.
    UnknownModule,

    // Draft is unfinished and inactive is withdrawn. Neither can be handed to anyone.
    NotAssignable,

    // People hold it. Deactivate instead.
    InUse,

    // An approval chain or a workflow task points at it. Refused rather than allowed to
    // break those quietly: a step whose level has gone resolves to nobody, so a required
    // step stalls every request that reaches it and an optional one is skipped without
    // anybody deciding it. Neither shows up until somebody wonders why.
    UsedByChain,

    UserNotFound,
    AlreadyHeld,
    NotHeld,

    // Somebody else saved this level after the form was opened. Applying it would
    // silently throw their change away — and on a permission matrix that means somebody
    // re-granting access another administrator had just withdrawn.
    StaleVersion,
}

public sealed record AccessLevelRequest
{
    public required string Name { get; init; }

    public string? Description { get; init; }

    public required DataScope Scope { get; init; }

    public required IReadOnlyList<ModulePermission> Permissions { get; init; }

    // Start a new level as a copy of an existing one. Turns a niche role — a health
    // and safety officer, a facilities manager — into a two-minute edit of the
    // closest match, which is why seven shipped levels are enough.
    public Guid? CopyFromId { get; init; }

    // The version the form was opened at, from the DTO. Optional: a form that does not
    // send one is still saved, which is what lets the screens adopt this one at a time.
    public string? RowVersion { get; init; }
}

public sealed record AccessLevelResult
{
    public required AccessLevelOutcome Outcome { get; init; }

    public AccessLevelDto? AccessLevel { get; init; }

    // Set where the outcome alone cannot say enough to act on — "HR Admin is used by
    // Standard leave request and Standard loan request" names the chains to edit, and a
    // refusal that did not would leave somebody opening each one to find out.
    public string? Reason { get; init; }

    public bool Succeeded => Outcome == AccessLevelOutcome.Succeeded;

    public static AccessLevelResult Failed(AccessLevelOutcome outcome) => new() { Outcome = outcome };

    public static AccessLevelResult Failed(AccessLevelOutcome outcome, string reason) =>
        new() { Outcome = outcome, Reason = reason };

    public static AccessLevelResult Ok(AccessLevelDto level) =>
        new() { Outcome = AccessLevelOutcome.Succeeded, AccessLevel = level };
}

public sealed record AccessLevelDto
{
    public required Guid Id { get; init; }

    public string? TemplateSlug { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    public required AccessLevelKind Kind { get; init; }

    public required AccessLevelStatus Status { get; init; }

    public required DataScope Scope { get; init; }

    public required IReadOnlyList<ModulePermission> Permissions { get; init; }

    // How many people hold it, and when it was last used to sign someone in. A level
    // with no holders and no use in a year is the one safe to retire, and assignment
    // counts alone do not show that.
    public required int AssignedCount { get; init; }

    public DateTimeOffset? LastUsedAt { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }

    // Which version of this level you are looking at. Send it back on a save and a save
    // against a version that has moved on is refused rather than silently overwriting
    // whoever got there first. Opaque: compare it, do not read it.
    //
    // On the list as well as the single read, because the permission matrix opens from
    // a list row.
    public string? RowVersion { get; init; }
}
