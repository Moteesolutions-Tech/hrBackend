using Microsoft.AspNetCore.Identity;
using Motee.Domain.Platform;

namespace Motee.Infrastructure.Identity;

// An account, and nothing about where it belongs.
//
// TenantId, IsOwner and EmployeeId used to live here, which made a user row a membership:
// one company per account, one employee record per account, owner-or-not for all time.
// Every one of those is a per-company fact, and they are now columns on
// tenant_memberships — see TenantMembership for why that table is not tenant-filtered.
//
// What is left is what is genuinely the same wherever the person signs in: who they are,
// their credential, and when they last used it. The one deliberate exception is the
// platform-staff pair below, which is not about a tenant at all.
public class ApplicationUser : IdentityUser<Guid>
{
    public bool IsPlatformStaff { get; set; }

    // Which platform role, for staff. Null for every tenant user, and the two are kept
    // consistent on write — a role here without the flag would grant nothing, and the
    // flag without a role would grant everything, so either on its own is a bug waiting.
    public PlatformRole? PlatformRole { get; set; }

    public required string FirstName { get; set; }

    public string? MiddleName { get; set; }

    public required string LastName { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? LastLoginAt { get; set; }

    // When the password was last set, for the company's expiry policy.
    //
    // Null on every account that predates this column, and null never expires.
    // The day a company first saves a 90-day expiry nobody has a recorded
    // change date, and treating that as lapsed would lock out everybody at
    // once — which is not what they asked for.
    public DateTimeOffset? PasswordChangedAt { get; set; }
}
