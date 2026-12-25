using Motee.Domain.Tenants;

namespace Motee.Application.Authorization;

// Who has an account in this company, and what each of them holds.
//
// Access levels are the definitions - what a level called "HR Manager" may do. This is
// the operational other half: which people exist, whether they can sign in, and which
// levels are on them. Assigning a level already worked, but nothing could list the
// people to assign one to, so the holders endpoints had no source and the Users screen
// had nothing to render.
public interface ITenantUserService
{
    Task<IReadOnlyList<TenantUserDto>> ListAsync(CancellationToken cancellationToken = default);

    // Lock, restrict, revoke, or put back. Per company: the membership carries the state,
    // so the same address can be revoked here and working normally at its other employer.
    //
    // Refused on the owner — they are the company's way back in — and on the caller's own
    // account, because an admin who revokes themselves is a support call and the mistake
    // is one click away on a list of everybody.
    Task<TenantUserResult> SetStateAsync(
        Guid userId,
        AccountStateRequest request,
        CancellationToken cancellationToken = default);
}

// What an administrator can set. Narrower than UserAccountState, which also reports the
// two states nobody chooses: Identity's automatic lockout, and an unverified sign-up.
public enum ManagedAccountState
{
    Active,
    Locked,
    Restricted,
    Revoked,
}

public sealed record AccountStateRequest
{
    public required ManagedAccountState State { get; init; }

    // Required for every state but Active, where it is cleared. "Ben cannot sign in" with
    // no reason recorded is a question for whoever set it, who has usually left.
    public string? Reason { get; init; }
}

public enum TenantUserOutcome
{
    Succeeded,

    // No membership at this company. Covers both an id that does not exist and somebody
    // who works elsewhere on Motee — the same answer to each, because telling them apart
    // would confirm an address exists on the platform.
    NotFound,

    // The owner bypasses every permission check and is the only account guaranteed able
    // to undo this. Locking them out leaves nobody who can.
    CannotActOnOwner,

    // Their own account.
    CannotActOnSelf,

    // A state other than Active with nothing said about why.
    ReasonRequired,
}

public sealed record TenantUserResult
{
    public required TenantUserOutcome Outcome { get; init; }

    public TenantUserDto? User { get; init; }

    public bool Succeeded => Outcome == TenantUserOutcome.Succeeded;

    public static TenantUserResult Failed(TenantUserOutcome outcome) =>
        new() { Outcome = outcome };

    public static TenantUserResult Ok(TenantUserDto user) =>
        new() { Outcome = TenantUserOutcome.Succeeded, User = user };
}

// Where an account stands at this company.
//
// Two of these nobody chooses — AutoLocked comes from failed sign-ins and Pending from
// never verifying the emailed code — and the rest an administrator sets. They are one
// enum because the screen shows one column: what matters to a reader is whether somebody
// can get in, not which mechanism stopped them.
public enum UserAccountState
{
    // Verified and able to sign in.
    Active,

    // Barred by an administrator. Reversible, and the reason says why.
    Locked,

    // Signs in, holds nothing. Their own profile and documents still reach them; every
    // permission check fails.
    Restricted,

    // No access to this company. The membership row survives, because "who used to have
    // access here" is a question auditors ask.
    Revoked,

    // Identity's own lockout, from failed sign-ins. Ends by itself, which is why it is
    // not the same state as an administrator's Locked — one waits, the other is lifted.
    AutoLocked,

    // Registered but never verified the emailed code. They cannot sign in, and they
    // are not locked out either - the distinction matters because the fix is different:
    // one waits, the other needs a new code.
    Pending,
}

public sealed record TenantUserDto
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public required string Initials { get; init; }

    public required string Email { get; init; }

    // Bypasses every permission check, so the interface has to show it - otherwise
    // someone holding no levels appears to have no access while having all of it.
    public required bool IsOwner { get; init; }

    // Null for the admin created at registration, before any employees exist. Job title
    // and department come from that record, so they are null together.
    public Guid? EmployeeId { get; init; }

    public string? JobTitle { get; init; }

    public string? DepartmentName { get; init; }

    // Every level held, not just one. Someone can hold several and the reach is their
    // union of permissions with the narrower scope, so showing one would misrepresent it.
    public required IReadOnlyList<HeldAccessLevelDto> AccessLevels { get; init; }

    public required UserAccountState State { get; init; }

    // Why an administrator set it, and who did. Null while Active — a reason left beside
    // a working account reads as a restriction still in force.
    public string? StateReason { get; init; }

    public Guid? StateChangedByUserId { get; init; }

    public DateTimeOffset? StateChangedAt { get; init; }

    // When Identity's automatic lockout ends, so the interface can say how long rather
    // than only that they are locked. Null for an administrator's lock, which has no end
    // until somebody lifts it.
    public DateTimeOffset? LockedUntil { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? LastLoginAt { get; init; }

    // Carried so State can be folded out of the membership and the account together,
    // after the query rather than inside it. Both are what State is computed from, and
    // they are on the record because a projection cannot call a method.
    public MembershipStatus MembershipStatus { get; init; }

    public bool EmailConfirmed { get; init; }
}

public sealed record HeldAccessLevelDto
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    // A level can be deactivated while still assigned. It then grants nothing, and an
    // admin looking at why someone lost access needs to see that here rather than
    // discovering it on another screen.
    public required bool IsActive { get; init; }
}
