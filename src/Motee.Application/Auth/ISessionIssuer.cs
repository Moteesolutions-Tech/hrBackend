namespace Motee.Application.Auth;

// Mints a signed-in session for a user whose identity has already been established.
// The caller owns that decision — a verified password, a verified OTP, a rotated
// refresh token — and this only turns it into tokens.
public interface ISessionIssuer
{
    // The company is an argument rather than something read off the account, because an
    // address can now belong to several and the account cannot say which one this session
    // is for. Every caller already knows: login has the only membership or the chosen
    // one, OTP verification resolves the same way, and accepting an invitation knows
    // whose invitation it was.
    //
    // Null comes back when the account has no usable membership at that company, which
    // the caller must treat as a refusal rather than retrying somewhere else.
    Task<IssuedSession?> IssueAsync(
        Guid userId,
        Guid tenantId,
        string? ipAddress,
        CancellationToken cancellationToken = default);

    // For the one caller that signs somebody in without having asked them anything:
    // verifying the sign-up code, moments after the company was created, when there is
    // exactly one company it could possibly mean.
    //
    // Null where that is not true — no membership, or more than one. An account with a
    // choice to make has to be sent through login to make it, because this path never
    // asked and must not pick on their behalf.
    Task<IssuedSession?> IssueForOnlyCompanyAsync(
        Guid userId,
        string? ipAddress,
        CancellationToken cancellationToken = default);
}

public sealed record IssuedSession
{
    public required AccessToken AccessToken { get; init; }

    public required IssuedRefreshToken RefreshToken { get; init; }

    public required Guid UserId { get; init; }

    public Guid? TenantId { get; init; }

    // Lets the client route without a second call to /me, which would otherwise
    // land it on the dashboard first and bounce.
    public required bool OnboardingCompleted { get; init; }
}
