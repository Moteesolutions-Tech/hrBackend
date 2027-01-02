using Motee.Domain.Authorization;

namespace Motee.Api.Contracts.Auth;

// Keyed on email rather than a user id, because registration can no longer hand one
// back: it answers identically whether or not the address is known, and a user id only
// exists in one of those cases.
//
// The id was acting as a second secret, so the six digits now stand alone - which the
// OtpPolicy budget of five attempts inside five minutes is what makes sound.
public sealed record VerifyOtpApiRequest
{
    public required string Email { get; init; }

    public required string Code { get; init; }
}

public sealed record ResendOtpApiRequest
{
    public required string Email { get; init; }
}

public sealed record LoginApiRequest
{
    public required string Email { get; init; }

    public required string Password { get; init; }

    // Which company, where the address belongs to more than one. Omitted on the first
    // call; sent on the second with the id the person picked from `companies`.
    //
    // Ignored when the address belongs to one company, so an existing client that never
    // sends it keeps working exactly as before — which is the point, since every account
    // that exists today belongs to exactly one.
    public Guid? TenantId { get; init; }
}

// Sign in got as far as needing a decision: the address belongs to several companies and
// only the person can say which one they meant.
//
// A separate response from LoginResponse rather than that one with null tokens, so a
// client cannot read a token field that was never going to be there. Nothing here is
// usable as a credential — picking a company means calling login again with the id and
// the password, which the person has just typed.
public sealed record ChooseCompanyResponse
{
    public required IReadOnlyList<SignInCompanyResponse> Companies { get; init; }
}

public sealed record SwitchCompanyApiRequest
{
    public required Guid TenantId { get; init; }
}

public sealed record SignInCompanyResponse
{
    public required Guid TenantId { get; init; }

    public required string Name { get; init; }

    public required string Slug { get; init; }

    public string? LogoUrl { get; init; }

    // Where they were last. Preselect it — the ordinary case is one real job and one
    // dormant membership, which should not be a decision every morning.
    public DateTimeOffset? LastSelectedAt { get; init; }
}

// Everything here exists in both outcomes - a new account, and an address that already
// had one. UserId, TenantId and TenantSlug used to be here and had to go: they only
// exist when something was created, so returning them announced which case the caller
// had hit. They arrive from verify-otp instead, once the code proves the mailbox.
//
// Nothing may be added here that is knowable only in one case.
public sealed record RegisterResponse
{
    public required string Email { get; init; }

    public required bool VerificationRequired { get; init; }
}

public sealed record ForgotPasswordApiRequest
{
    public required string Email { get; init; }
}

public sealed record ResetPasswordApiRequest
{
    public required string Email { get; init; }

    public required string Code { get; init; }

    public required string NewPassword { get; init; }
}

// Changing a password you already know, from the Security section of My Profile.
//
// No email and no code: the caller is read from the session, because the one thing this
// must never be is a way to set somebody else's password.
public sealed record ChangePasswordApiRequest
{
    public required string CurrentPassword { get; init; }

    public required string NewPassword { get; init; }
}

public sealed record RefreshApiRequest
{
    public required string RefreshToken { get; init; }
}

public sealed record LoginResponse
{
    public required string AccessToken { get; init; }

    public string? RefreshToken { get; init; }

    public DateTimeOffset? RefreshTokenExpiresAt { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }

    public required Guid UserId { get; init; }

    public Guid? TenantId { get; init; }

    public required bool OnboardingCompleted { get; init; }
}

public sealed record CurrentUserResponse
{
    public required string UserId { get; init; }

    public required string Email { get; init; }

    public string? TenantId { get; init; }

    // The company this session is for, named.
    //
    // The id alone meant every signed-in page needed a second call to /company just to
    // put a heading on itself. Null only for platform staff, who sign in to no company.
    public string? CompanyName { get; init; }

    // Null until a logo exists. A signed link minted from Tenant.LogoFileId on each read,
    // good for an hour — not a stored URL, which the private bucket would outlive.
    public string? CompanyLogoUrl { get; init; }

    public string? Role { get; init; }

    public string? EmployeeId { get; init; }

    public required bool IsPlatformStaff { get; init; }

    // False sends the client into the setup wizard.
    public required bool OnboardingCompleted { get; init; }

    public DateTimeOffset? OnboardingCompletedAt { get; init; }

    // The access levels this person holds, by name. Several is normal — a Line
    // Manager who is also a Recruiter — and these are what the conflicts panel names
    // when two of them disagree about an action.
    public required IReadOnlyList<string> AccessLevels { get; init; }

    // The account owner bypasses every permission check. The UI should not hide
    // anything from them on the strength of an empty matrix.
    public required bool IsOwner { get; init; }

    // The permission matrix the frontend's useCan hook reads: the union of what the
    // held levels permit, resolved now rather than carried in the token, so an edit
    // to a level shows up on the next request.
    public required IReadOnlyList<ModulePermission> Permissions { get; init; }

    // How far those permissions reach — the narrowest of the held levels. The matrix
    // says which modules open; this says whose records come back.
    public required DataScope Scope { get; init; }

    // The features this company has switched on, and which of them belong in the
    // sidebar.
    //
    // Sent alongside the matrix because the two answer different questions and the
    // client needs both: the matrix says what this person may do, these say what this
    // company has. A module is reachable only where both agree, and the permission
    // check applies the same rule — so the sidebar cannot offer a link to an endpoint
    // that refuses.
    public required IReadOnlyList<string> EnabledModules { get; init; }

    public required IReadOnlyList<string> SidebarModules { get; init; }
}

