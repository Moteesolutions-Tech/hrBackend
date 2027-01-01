using Motee.Domain.Platform;

namespace Motee.Application.Auth;

public sealed record TokenSubject
{
    public required Guid UserId { get; init; }

    public required string Email { get; init; }

    // Null only for Motee platform staff.
    public required Guid? TenantId { get; init; }

    public required Guid? EmployeeId { get; init; }

    // Which sign-in this token belongs to. Carried through refresh-token rotation, so
    // it names the session rather than the token: the device list matches on it, and
    // "this device" stops being a guess from the browser string and the address.
    //
    // Nullable so a token can still be minted where there is no session to name, which
    // is every test that builds one directly.
    public Guid? SessionId { get; init; }

    // Kept for display only. Authorization no longer reads it: permissions come from
    // the access levels a user holds, resolved per request, so a token cannot carry
    // stale access after an admin edits a level.
    //
    // "owner" for the account owner, otherwise the levels they hold, comma-separated.
    // Empty for someone with none, who still reaches their own record through the
    // self-service floor.
    public required string Role { get; init; }

    public required bool IsPlatformStaff { get; init; }

    // Set exactly when IsPlatformStaff is, enforced by TokenClaimsBuilder.Guard.
    public PlatformRole? PlatformRole { get; init; }
}
