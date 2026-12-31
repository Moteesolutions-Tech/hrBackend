using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Motee.Application.Common;
using Motee.Application.Notifications;
using Motee.Application.Tenancy;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Common;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Tenancy;

internal sealed class TenantClosureService(
    MoteeDbContext dbContext,
    ICurrentTenant currentTenant,
    IRequestContext requestContext,
    IEmailDispatcher emailDispatcher,
    AppLinks links,
    TimeProvider timeProvider) : ITenantClosureService
{
    private const int TokenBytes = 32;

    public async Task<TenantClosureDto?> CurrentAsync(CancellationToken cancellationToken = default)
    {
        TenantClosure? closure = await OutstandingAsync(cancellationToken);

        return closure is null ? null : await DescribeAsync(closure, cancellationToken);
    }

    public async Task<TenantClosureResult> RequestAsync(
        CloseAccountRequest request,
        CancellationToken cancellationToken = default)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return TenantClosureResult.Failed(ClosureOutcome.NothingInTrain);
        }

        if (await OwnerAsync(cancellationToken) is not Guid owner || owner != UserId())
        {
            // An HR admin with Settings access is not the person who decides a company
            // stops existing.
            return TenantClosureResult.Failed(ClosureOutcome.NotTheOwner);
        }

        if (request.Reason is { Length: > TenantClosures.LongestReason })
        {
            return TenantClosureResult.Failed(ClosureOutcome.ReasonTooLong);
        }

        Tenant? tenant = await dbContext.Tenants
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(candidate => candidate.Id == tenantId, cancellationToken);

        if (tenant is null)
        {
            return TenantClosureResult.Failed(ClosureOutcome.NothingInTrain);
        }

        // Typed out, trimmed and case-insensitive. This is a confirmation rather than a
        // password: a misread dialog does not get past having to type the name, and
        // nothing is gained by also catching the shift key.
        if (!string.Equals(
                request.ConfirmCompanyName.Trim(),
                tenant.Name.Trim(),
                StringComparison.OrdinalIgnoreCase))
        {
            return TenantClosureResult.Failed(ClosureOutcome.NameDoesNotMatch);
        }

        if (await OutstandingAsync(cancellationToken) is not null)
        {
            // One at a time. Asking twice would send two links and leave both working.
            return TenantClosureResult.Failed(ClosureOutcome.AlreadyRequested);
        }

        string? email = await OwnerEmailAsync(owner, cancellationToken);

        if (string.IsNullOrWhiteSpace(email))
        {
            // The one failure here with no way round it: the gate is the owner's own
            // mailbox, and there is not one.
            return TenantClosureResult.Failed(ClosureOutcome.NoOwnerEmail);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        string token = NewToken();

        TenantClosure closure = new()
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Status = TenantClosureStatus.AwaitingConfirmation,
            TokenHash = Hash(token),
            RequestedByUserId = owner,
            RequestedAt = now,
            ConfirmBy = now + TenantClosures.ConfirmWithin,
            Reason = Trimmed(request.Reason),
            UpdatedAt = now,
        };

        dbContext.TenantClosures.Add(closure);

        // Saved before the mail goes out, so a link that arrives always resolves. The
        // other way round sends somebody a link to a record that does not exist.
        await dbContext.SaveChangesAsync(cancellationToken);

        emailDispatcher.Send(
            email,
            new AccountClosureRequestedEmail
            {
                CompanyName = tenant.Name,
                ConfirmUrl = links.ConfirmAccountClosure(token),
                ConfirmBy = closure.ConfirmBy,
                RequestedByName = await NameOfAsync(owner, cancellationToken),
                GraceDays = TenantClosures.GraceDays,
            });

        return TenantClosureResult.Ok(await DescribeAsync(closure, cancellationToken));
    }

    public async Task<TenantClosureResult> ConfirmAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return TenantClosureResult.Failed(ClosureOutcome.TokenNotValid);
        }

        string hash = Hash(token);
        DateTimeOffset now = timeProvider.GetUtcNow();

        // Found by the token alone, across tenants. Whoever follows the link may have no
        // session at all, which is the point of it — a gate that needed the session
        // would be no gate against a hijacked one.
        TenantClosure? closure = await dbContext.TenantClosures
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(candidate => candidate.TokenHash == hash, cancellationToken);

        if (closure is null || closure.Status != TenantClosureStatus.AwaitingConfirmation)
        {
            return TenantClosureResult.Failed(ClosureOutcome.TokenNotValid);
        }

        if (closure.ConfirmBy <= now)
        {
            // Marked rather than left: a request that lapsed should read as lapsed, and
            // asking again starts over — which is the safe way for this one to fail.
            closure.Status = TenantClosureStatus.Expired;
            closure.UpdatedAt = now;

            await dbContext.SaveChangesAsync(cancellationToken);

            return TenantClosureResult.Failed(ClosureOutcome.TokenNotValid);
        }

        Tenant? tenant = await dbContext.Tenants
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(candidate => candidate.Id == closure.TenantId, cancellationToken);

        if (tenant is null)
        {
            return TenantClosureResult.Failed(ClosureOutcome.TokenNotValid);
        }

        closure.Status = TenantClosureStatus.Scheduled;
        closure.ConfirmedAt = now;
        closure.PurgeOn = TenantClock
            .DayOf(now, tenant.Settings.TimeZoneId)
            .AddDays(TenantClosures.GraceDays);
        closure.UpdatedAt = now;

        // The account is closing. Everybody but the owner is locked out from here, which
        // is what makes the thirty days a wind-down rather than business as usual.
        tenant.Status = TenantClosures.ClosingStatus;

        await dbContext.SaveChangesAsync(cancellationToken);

        if (closure.RequestedByUserId is Guid owner
            && await OwnerEmailAsync(owner, cancellationToken) is { Length: > 0 } email)
        {
            emailDispatcher.Send(
                email,
                new AccountClosureScheduledEmail
                {
                    CompanyName = tenant.Name,
                    PurgeOn = closure.PurgeOn.Value,
                    SettingsUrl = links.AccountSettings,
                });
        }

        return TenantClosureResult.Ok(await DescribeAsync(closure, cancellationToken));
    }

    public async Task<TenantClosureResult> CancelAsync(
        CancellationToken cancellationToken = default)
    {
        if (await OwnerAsync(cancellationToken) is not Guid owner || owner != UserId())
        {
            return TenantClosureResult.Failed(ClosureOutcome.NotTheOwner);
        }

        TenantClosure? closure = await OutstandingAsync(cancellationToken);

        if (closure is null)
        {
            return TenantClosureResult.Failed(ClosureOutcome.NothingInTrain);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        closure.Status = TenantClosureStatus.Cancelled;
        closure.CancelledAt = now;
        closure.CancelledByUserId = owner;
        closure.UpdatedAt = now;

        Tenant? tenant = await dbContext.Tenants
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(candidate => candidate.Id == closure.TenantId, cancellationToken);

        // Only the closing status is undone, and only if that is still what it says. A
        // company that was changed to something else in the meantime keeps that.
        if (tenant is not null
            && string.Equals(
                tenant.Status, TenantClosures.ClosingStatus, StringComparison.Ordinal))
        {
            tenant.Status = "active";
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        return TenantClosureResult.Ok(await DescribeAsync(closure, cancellationToken));
    }

    private Task<TenantClosure?> OutstandingAsync(CancellationToken cancellationToken) =>
        currentTenant.TenantId is not Guid tenantId
            ? Task.FromResult<TenantClosure?>(null)
            : dbContext.TenantClosures
                .IgnoreQueryFilters()
                .Where(closure => closure.TenantId == tenantId
                    && (closure.Status == TenantClosureStatus.AwaitingConfirmation
                        || closure.Status == TenantClosureStatus.Scheduled))
                .OrderByDescending(closure => closure.RequestedAt)
                .FirstOrDefaultAsync(cancellationToken);

    private Task<Guid?> OwnerAsync(CancellationToken cancellationToken) =>
        currentTenant.TenantId is not Guid tenantId
            ? Task.FromResult<Guid?>(null)
            : dbContext.TenantMemberships
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(membership => membership.TenantId == tenantId && membership.IsOwner)
                .Select(membership => (Guid?)membership.UserId)
                .FirstOrDefaultAsync(cancellationToken);

    private async Task<string?> OwnerEmailAsync(Guid userId, CancellationToken cancellationToken) =>
        await dbContext.Users
            .AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => user.Email)
            .FirstOrDefaultAsync(cancellationToken);

    private async Task<string?> NameOfAsync(Guid userId, CancellationToken cancellationToken) =>
        await dbContext.Users
            .AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => (user.FirstName + " " + user.LastName).Trim())
            .FirstOrDefaultAsync(cancellationToken);

    private async Task<TenantClosureDto> DescribeAsync(
        TenantClosure closure,
        CancellationToken cancellationToken) =>
        new()
        {
            Id = closure.Id,
            Status = closure.Status,
            RequestedAt = closure.RequestedAt,
            RequestedByName = closure.RequestedByUserId is Guid who
                ? await NameOfAsync(who, cancellationToken)
                : null,
            ConfirmBy = closure.ConfirmBy,
            ConfirmedAt = closure.ConfirmedAt,
            PurgeOn = closure.PurgeOn,
            Reason = closure.Reason,
            IsClosing = TenantClosures.IsClosing(closure.Status),
            SentTo = closure.RequestedByUserId is Guid owner
                ? Masked(await OwnerEmailAsync(owner, cancellationToken))
                : null,
        };

    // "a••@example.com". Enough to say which mailbox to look in, without printing the
    // owner's address back at whoever is reading the screen.
    private static string? Masked(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return null;
        }

        int at = email.IndexOf('@', StringComparison.Ordinal);

        return at <= 1 ? email : $"{email[0]}\u2022\u2022{email[at..]}";
    }

    private Guid? UserId() =>
        Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null;

    private static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(TokenBytes))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

    private static string Hash(string raw) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
