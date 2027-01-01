using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Motee.Application.Auth;
using Motee.Domain.Auth;
using Motee.Domain.Identity;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Auth;

internal sealed class RefreshTokenService(
    MoteeDbContext dbContext,
    IAccessTokenService accessTokens,
    Application.Common.IRequestContext requestContext,
    TimeProvider timeProvider,
    ILogger<RefreshTokenService> logger) : IRefreshTokenService
{
    private const int TokenBytes = 32;

    // Long enough for any real browser's string and short enough that a
    // deliberately enormous header cannot be used to fill the column.
    private const int AgentLength = 400;

    public async Task<IssuedRefreshToken> IssueAsync(
        Guid userId,
        Guid tenantId,
        string? createdByIp,
        Guid? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        string raw = GenerateToken();

        DateTimeOffset expiresAt =
            RefreshTokenPolicy.ExpiresAt(now, await SessionMinutesAsync(tenantId, cancellationToken));

        dbContext.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = userId,

            // The session's company, so a refresh puts them back here rather than
            // wherever the account row points.
            TenantId = tenantId,
            TokenHash = Hash(raw),
            CreatedAt = now,
            ExpiresAt = expiresAt,
            CreatedByIp = createdByIp,

            // The sign-in this starts. Carried onto every replacement by RotateAsync,
            // so it names the session for as long as the session lasts.
            SessionId = sessionId ?? Guid.NewGuid(),

            // Read from the request rather than passed in, so the two callers
            // cannot disagree about it. Null for anything issued without a
            // request, which is honest — the device list then shows it as
            // unknown rather than naming a browser nobody used.
            CreatedByUserAgent = Agent(),
        });

        await dbContext.SaveChangesAsync(cancellationToken);

        return new IssuedRefreshToken
        {
            Value = raw,
            ExpiresAt = expiresAt,
        };
    }

    public async Task<RefreshResult> RotateAsync(
        string rawToken,
        string? usedByIp,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return RefreshResult.Failed(RefreshOutcome.Revoked);
        }

        string hash = Hash(rawToken);

        RefreshToken? token = await dbContext.RefreshTokens
            .FirstOrDefaultAsync(candidate => candidate.TokenHash == hash, cancellationToken);

        // An unknown token is indistinguishable from a revoked one to the caller, so
        // probing tells an attacker nothing.
        if (token is null)
        {
            return RefreshResult.Failed(RefreshOutcome.Revoked);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        RefreshOutcome outcome = RefreshTokenPolicy.Evaluate(token, now);

        if (outcome == RefreshOutcome.Reused)
        {
            // Two parties hold this value. Which one is legitimate is unknowable, so
            // every live session for the user ends and both must sign in again.
            logger.LogWarning(
                "Refresh token reuse detected for user {UserId}; revoking all sessions.",
                token.UserId);

            await RevokeAllAsync(token.UserId, cancellationToken);

            return RefreshResult.Failed(RefreshOutcome.Reused);
        }

        if (outcome != RefreshOutcome.Valid)
        {
            return RefreshResult.Failed(outcome);
        }

        ApplicationUser? user = await dbContext.Users
            .FirstOrDefaultAsync(candidate => candidate.Id == token.UserId, cancellationToken);

        if (user is null)
        {
            return RefreshResult.Failed(RefreshOutcome.Revoked);
        }

        // Which company this session was for.
        //
        // From the token, because only the session knows. Reading it off the account —
        // which is what this did — moved somebody signed in at one company to whichever
        // one their account row named, at the next automatic refresh, and labelled them
        // owner if they owned it.
        //
        // Null means the row was issued before the column existed. Those fall back to the
        // account's sole membership, and refuse where there is more than one: making
        // somebody sign in again is the safe way to be wrong about which company they
        // meant.
        Guid? sessionTenant = token.TenantId ?? await SoleCompanyAsync(user.Id, cancellationToken);

        if (sessionTenant is not Guid tenantId)
        {
            return RefreshResult.Failed(RefreshOutcome.Revoked);
        }

        // And that they are still welcome there. Without this, suspending somebody at one
        // company leaves them refreshing a live session for the fourteen days the token
        // chain lasts — the suspension would not take effect until they signed out.
        bool stillAMember = await dbContext.TenantMemberships
            .AsNoTracking()
            .AnyAsync(
                membership => membership.UserId == user.Id
                    && membership.TenantId == tenantId
                    && membership.Status == Domain.Tenants.MembershipStatus.Active,
                cancellationToken);

        if (!stillAMember)
        {
            return RefreshResult.Failed(RefreshOutcome.Revoked);
        }

        string replacementRaw = GenerateToken();

        // Re-read rather than carried over from the expiring token, so a
        // shortened session timeout takes effect on the next refresh instead of
        // waiting out whichever window was in force when the chain started.
        RefreshToken replacement = new()
        {
            Id = Guid.NewGuid(),
            UserId = token.UserId,

            // The same company. A refresh continues a session; it does not start a new
            // one somewhere else.
            TenantId = tenantId,
            TokenHash = Hash(replacementRaw),
            CreatedAt = now,
            ExpiresAt = RefreshTokenPolicy.ExpiresAt(
                now, await SessionMinutesAsync(tenantId, cancellationToken)),
            CreatedByIp = usedByIp,
            CreatedByUserAgent = Agent(),

            // The same sign-in continues. Falling back to the expiring token's own id
            // adopts a chain that started before the column existed, rather than
            // leaving those sessions permanently unnameable.
            SessionId = token.SessionId ?? token.Id,
        };

        dbContext.RefreshTokens.Add(replacement);

        token.RevokedAt = now;
        token.ReplacedByTokenId = replacement.Id;

        await dbContext.SaveChangesAsync(cancellationToken);

        DateTimeOffset? onboardingCompletedAt = await dbContext.Tenants
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.OnboardingCompletedAt)
            .FirstOrDefaultAsync(cancellationToken);

        // Re-read on every refresh rather than copied from the expiring token, so a
        // level withdrawn an hour ago is gone from the label too.
        List<string> levels = await dbContext.UserAccessLevels
            .IgnoreQueryFilters()
            .Where(assignment => assignment.UserId == user.Id
                && assignment.TenantId == tenantId)
            .Join(
                dbContext.AccessLevels.Where(level =>
                    level.Status == Domain.Authorization.AccessLevelStatus.Active),
                assignment => assignment.AccessLevelId,
                level => level.Id,
                (_, level) => level.Name)
            .ToListAsync(cancellationToken);

        // Owner of *this* company, read from the membership. The account-level flag
        // would have labelled somebody owner at a company they merely work for.
        bool isOwner = await dbContext.TenantMemberships
            .AsNoTracking()
            .AnyAsync(
                membership => membership.UserId == user.Id
                    && membership.TenantId == tenantId
                    && membership.IsOwner,
                cancellationToken);

        string role = isOwner ? "owner" : string.Join(", ", levels);

        AccessToken accessToken = accessTokens.Issue(new TokenSubject
        {
            UserId = user.Id,
            Email = user.Email!,
            TenantId = tenantId,

            // Who they are at this company, which differs per company.
            EmployeeId = await dbContext.TenantMemberships
                .AsNoTracking()
                .Where(membership => membership.UserId == user.Id
                    && membership.TenantId == tenantId)
                .Select(membership => membership.EmployeeId)
                .FirstOrDefaultAsync(cancellationToken),
            // Matches LoginService: an unassigned user falls back to the narrowest role.
            Role = role ?? Roles.ToSlug(Role.ReadOnly),
            IsPlatformStaff = user.IsPlatformStaff,
            PlatformRole = user.PlatformRole,

            // The session the refreshed token belongs to, so the device list keeps
            // pointing at the same row after a rotation.
            SessionId = replacement.SessionId,
        });

        return new RefreshResult
        {
            Outcome = RefreshOutcome.Valid,
            AccessToken = accessToken,
            RefreshToken = new IssuedRefreshToken
            {
                Value = replacementRaw,
                ExpiresAt = replacement.ExpiresAt,
            },
            UserId = user.Id,
            TenantId = tenantId,
            OnboardingCompleted = onboardingCompletedAt is not null,
        };
    }

    // The account's only company, for refresh tokens issued before they carried one.
    //
    // Null where there is a choice to make. This path never asked which company the
    // session was for, so it must not answer on the person's behalf — they sign in again
    // and choose, which costs one login and cannot be wrong.
    private async Task<Guid?> SoleCompanyAsync(Guid userId, CancellationToken cancellationToken)
    {
        List<Guid> companies = await dbContext.TenantMemberships
            .AsNoTracking()
            .Where(membership => membership.UserId == userId
                && membership.Status == Domain.Tenants.MembershipStatus.Active)
            .Select(membership => membership.TenantId)
            .Take(2)
            .ToListAsync(cancellationToken);

        return companies.Count == 1 ? companies[0] : null;
    }

    public async Task RevokeAllAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();

        await dbContext.RefreshTokens
            .Where(token => token.UserId == userId && token.RevokedAt == null)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(token => token.RevokedAt, now),
                cancellationToken);
    }

    public async Task RevokeForTenantAsync(
        Guid userId,
        Guid tenantId,
        CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();

        await dbContext.RefreshTokens
            .Where(token => token.UserId == userId
                && token.TenantId == tenantId
                && token.RevokedAt == null)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(token => token.RevokedAt, now),
                cancellationToken);
    }

    // The company's session timeout, from the user's tenant.
    //
    // Read by user id rather than from the current tenant: a token is issued
    // during sign-in, before anything has resolved which company this is.
    // Null for platform staff, who belong to no company.
    private async Task<int?> SessionMinutesAsync(
        Guid tenantId, CancellationToken cancellationToken)
    {
        // The whole settings document, then read in memory. It is a jsonb column
        // behind a value converter, so projecting one of its members cannot be
        // translated to SQL.
        //
        // Read from the company directly rather than joined through the account, which
        // is both simpler and the only correct version: the session timeout is the
        // policy of the company being signed in to, and an account belonging to two
        // would otherwise take whichever one its own column named.
        TenantSettings? settings = await dbContext.Tenants
            .AsNoTracking()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        return settings?.PasswordPolicy.SessionTimeoutMinutes;
    }

    private string? Agent()
    {
        string? agent = requestContext.UserAgent;

        return string.IsNullOrWhiteSpace(agent)
            ? null
            : agent.Length <= AgentLength ? agent : agent[..AgentLength];
    }

    private static string GenerateToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(TokenBytes))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

    // Hex SHA-256 — 64 characters, matching the column, and a fixed-length lookup key.
    private static string Hash(string raw) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
}
