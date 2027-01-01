using Motee.Domain.Auth;

namespace Motee.Application.Auth;

public interface IRefreshTokenService
{
    // The company is explicit, like it is on ISessionIssuer and for the same reason: an
    // account can belong to several, and a refresh must put the caller back where the
    // session was rather than where the account row points.
    //
    // sessionId names the sign-in. Passed in by ISessionIssuer, because the access
    // token issued alongside has to carry the same value in its sid claim; left out
    // anywhere the caller is only minting a refresh token, where one is generated here
    // so the row always names a session.
    Task<IssuedRefreshToken> IssueAsync(
        Guid userId,
        Guid tenantId,
        string? createdByIp,
        Guid? sessionId = null,
        CancellationToken cancellationToken = default);

    Task<RefreshResult> RotateAsync(
        string rawToken,
        string? usedByIp,
        CancellationToken cancellationToken = default);

    Task RevokeAllAsync(Guid userId, CancellationToken cancellationToken = default);

    // Only the sessions held at one company. For an administrator barring somebody here:
    // the same address may be working normally at its other employer, and signing it out
    // of that one too would make a local decision a platform-wide one.
    Task RevokeForTenantAsync(
        Guid userId,
        Guid tenantId,
        CancellationToken cancellationToken = default);
}

public sealed record IssuedRefreshToken
{
    // The only time the raw value exists. Only its hash is stored.
    public required string Value { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }
}

public sealed record RefreshResult
{
    public required RefreshOutcome Outcome { get; init; }

    public AccessToken? AccessToken { get; init; }

    public IssuedRefreshToken? RefreshToken { get; init; }

    public Guid UserId { get; init; }

    public Guid? TenantId { get; init; }

    public bool OnboardingCompleted { get; init; }

    public bool Succeeded => Outcome == RefreshOutcome.Valid;

    public static RefreshResult Failed(RefreshOutcome outcome) => new() { Outcome = outcome };
}
