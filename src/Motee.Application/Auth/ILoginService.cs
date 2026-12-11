namespace Motee.Application.Auth;

public interface ILoginService
{
    Task<LoginResult> LoginAsync(LoginRequest request, CancellationToken cancellationToken = default);


    Task<LoginResult> SwitchCompanyAsync(
        Guid userId,
        Guid tenantId,
        string? ipAddress,
        CancellationToken cancellationToken = default);

    // The companies an existing session may move to, for the switcher.
    Task<IReadOnlyList<SignInCompany>> CompaniesAsync(
        Guid userId,
        CancellationToken cancellationToken = default);
}

public sealed record LoginRequest
{
    public required string Email { get; init; }

    public required string Password { get; init; }

    // Which company to sign in to, where the address belongs to more than one.
    //
    // Sent on a second call to this same endpoint rather than exchanged for a ticket on
    // the first, and that is a deliberate choice between two designs. A ticket — a
    // half-authenticated token, or a row like the OTP challenges — would be a new
    // credential to issue, store, expire and protect, and a token the API accepts while
    // belonging to no company is an unpleasant thing to have in the system even when
    // every endpoint refuses it.
    //
    // The client already holds the password at the moment the chooser appears, because
    // the person has just typed it, so asking again costs nothing and introduces no new
    // kind of secret. Switching company later is the case that genuinely needs a token,
    // and there the caller has a real session already.
    //
    // Ignored when the address belongs to one company, so the ordinary sign-in is
    // untouched. An id the address does not belong to is refused as bad credentials, not
    // as "not your company": which companies an address belongs to is not something an
    // endpoint that takes a password should confirm.
    public Guid? TenantId { get; init; }

    // Recorded against the refresh token so a session can be traced to an origin.
    public string? IpAddress { get; init; }
}

public enum LoginOutcome
{
    Succeeded,
    InvalidCredentials,
    EmailNotConfirmed,
    LockedOut,

    // The password is right and the company's policy says it has lapsed. The
    // way back is the forgot-password flow, which is why this is reported
    // distinctly rather than as bad credentials — somebody told their password
    // is wrong will try it again.
    PasswordExpired,

    // The credentials are right and the address belongs to more than one company, so
    // there is nothing to issue a token for yet. The companies are on the result; the
    // client picks one and calls again with its id.
    TenantSelectionRequired,

    // The credentials are right and the address belongs to no company that can be signed
    // in to — every membership suspended, or none ever created.
    //
    // Distinct from bad credentials because the two need different answers: one is "try
    // again", this is "ask your administrator". It discloses nothing a correct password
    // did not already.
    NoCompany,
}

// One company an address may sign in to, for the chooser.
//
// Deliberately thin. This is rendered before anybody is authenticated anywhere, so it
// carries what a person needs to recognise their own employer and nothing else — no
// counts, no plan, no settings.
public sealed record SignInCompany
{
    public required Guid TenantId { get; init; }

    public required string Name { get; init; }

    public required string Slug { get; init; }

    public string? LogoUrl { get; init; }

    // Where they were last, so a client can preselect it. The ordinary case is one real
    // job and one dormant membership, and that should not be a decision every morning.
    public DateTimeOffset? LastSelectedAt { get; init; }
}

public sealed record LoginResult
{
    public required LoginOutcome Outcome { get; init; }

    public AccessToken? AccessToken { get; init; }

    public IssuedRefreshToken? RefreshToken { get; init; }

    public Guid UserId { get; init; }

    public Guid? TenantId { get; init; }

    public bool OnboardingCompleted { get; init; }

    // The companies to choose between, and only when the outcome says to choose. Empty
    // on every other outcome — including a failure, because a list of somebody's
    // employers is not something to hand back to a caller who got the password wrong.
    public IReadOnlyList<SignInCompany> Companies { get; init; } = [];

    public static LoginResult Failed(LoginOutcome outcome) => new() { Outcome = outcome };

    public static LoginResult Choose(IReadOnlyList<SignInCompany> companies) => new()
    {
        Outcome = LoginOutcome.TenantSelectionRequired,
        Companies = companies,
    };
}
