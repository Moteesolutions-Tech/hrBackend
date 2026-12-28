using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Motee.Application.Audit;
using Motee.Application.Auth;
using Motee.Application.Tenancy;
using Motee.Domain.Audit;
using Motee.Domain.Identity;
using Motee.Domain.Settings;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Auth;

internal sealed class LoginService(
    MoteeDbContext dbContext,
    UserManager<ApplicationUser> userManager,
    IAuditTrail audit,
    ISessionIssuer sessionIssuer,
    ITenantLogoLinker logos,
    TimeProvider timeProvider) : ILoginService
{
    public async Task<LoginResult> LoginAsync(
        LoginRequest request,
        CancellationToken cancellationToken = default)
    {
        string normalisedEmail = userManager.NormalizeEmail(request.Email.Trim());

        ApplicationUser? user = await dbContext.Users
            .FirstOrDefaultAsync(candidate => candidate.NormalizedEmail == normalisedEmail, cancellationToken);

        // Same answer for an unknown address as for a wrong password, so login
        // cannot be used to discover which addresses are registered.
        if (user is null)
        {
            return LoginResult.Failed(LoginOutcome.InvalidCredentials);
        }

        if (await userManager.IsLockedOutAsync(user))
        {
            return LoginResult.Failed(LoginOutcome.LockedOut);
        }

        if (!await userManager.CheckPasswordAsync(user, request.Password))
        {
            await userManager.AccessFailedAsync(user);

            // A wrong password against a real account is the entry an auditor looks for
            // first. The tenant is passed explicitly: no token exists yet, so nothing
            // has resolved which company this belongs to.
            audit.Record(
                AuditAction.Login,
                "admin.audit-trail",
                "Failed sign-in: incorrect password",
                entityId: user.Id,
                entityType: nameof(ApplicationUser),
                tenantId: await AttemptCompanyAsync(user.Id, cancellationToken),
                httpStatus: 401);

            await dbContext.SaveChangesAsync(cancellationToken);

            return LoginResult.Failed(
                await userManager.IsLockedOutAsync(user)
                    ? LoginOutcome.LockedOut
                    : LoginOutcome.InvalidCredentials);
        }

        // Checked after the password so an unverified account is not revealed to
        // someone who does not know the credentials.
        if (!user.EmailConfirmed)
        {
            return LoginResult.Failed(LoginOutcome.EmailNotConfirmed);
        }

        // The company's expiry policy. Checked here, with the right password in
        // hand, because that is the only moment it can be: there is no other
        // point at which somebody presents a password to be judged.
        //
        // The way back is the forgot-password flow, which this product has — so
        // this is a door somebody can walk through rather than a lockout. An
        // account with no recorded change date never expires, which matters on
        // the day a company first saves a policy: nobody has one, and expiring
        // everybody at once is not what they asked for.
        if (await HasLapsedAsync(user, cancellationToken))
        {
            audit.Record(
                AuditAction.Login,
                "admin.audit-trail",
                "Sign-in refused: password has expired under the company policy",
                entityId: user.Id,
                entityType: nameof(ApplicationUser),
                tenantId: await AttemptCompanyAsync(user.Id, cancellationToken),
                httpStatus: 401);

            await dbContext.SaveChangesAsync(cancellationToken);

            return LoginResult.Failed(LoginOutcome.PasswordExpired);
        }

        await userManager.ResetAccessFailedCountAsync(user);

        user.LastLoginAt = DateTimeOffset.UtcNow;

        audit.Record(
            AuditAction.Login,
            "admin.audit-trail",
            "Signed in",
            entityId: user.Id,
            entityType: nameof(ApplicationUser),
            tenantId: await AttemptCompanyAsync(user.Id, cancellationToken),
            httpStatus: 200);

        await dbContext.SaveChangesAsync(cancellationToken);

        // Which company. Resolved only once the password is known to be right, so that
        // asking for a company list costs a correct credential — the chooser would
        // otherwise be a way to ask "where does this person work" with a wrong password.
        List<SignInCompany> companies = await SignableCompaniesAsync(user.Id, cancellationToken);

        if (companies.Count == 0)
        {
            return LoginResult.Failed(LoginOutcome.NoCompany);
        }

        Guid tenantId;

        if (companies.Count == 1)
        {
            // The ordinary case, and untouched: one company, straight in, whatever the
            // request said about a tenant.
            tenantId = companies[0].TenantId;
        }
        else if (request.TenantId is not Guid chosen)
        {
            return LoginResult.Choose(companies);
        }
        else if (companies.Any(company => company.TenantId == chosen))
        {
            tenantId = chosen;
        }
        else
        {
            // An id they have no membership for. Reported as bad credentials rather than
            // as "not your company": whether an address belongs to a given company is
            // not something this endpoint should confirm, even to somebody holding the
            // right password for a different one.
            return LoginResult.Failed(LoginOutcome.InvalidCredentials);
        }

        IssuedSession? session = await sessionIssuer.IssueAsync(
            user.Id, tenantId, request.IpAddress, cancellationToken);

        if (session is null)
        {
            return LoginResult.Failed(LoginOutcome.InvalidCredentials);
        }

        // Where the chooser puts them next time. After the session is minted, so a
        // failure to issue does not move it.
        await RememberAsync(user.Id, tenantId, cancellationToken);

        return new LoginResult
        {
            Outcome = LoginOutcome.Succeeded,
            AccessToken = session.AccessToken,
            RefreshToken = session.RefreshToken,
            UserId = session.UserId,
            TenantId = session.TenantId,
            OnboardingCompleted = session.OnboardingCompleted,
        };
    }

    // Which company a sign-in attempt belongs to, before one has been chosen.
    //
    // There genuinely is no answer for an address at several companies: the chooser has
    // not run, and a failed password is not an event at any particular employer. So the
    // sole company where there is one, and null otherwise.
    //
    // Null rather than picking, and rather than writing a row at every company. Picking
    // would put somebody else's failed sign-in in a company's audit trail; fanning out
    // would multiply one event into several and make "how many attempts were there"
    // unanswerable. An audit entry with no company is honest about what happened —
    // somebody tried to sign in, and the system did not yet know where.
    private async Task<Guid?> AttemptCompanyAsync(
        Guid userId,
        CancellationToken cancellationToken)
    {
        List<Guid> companies = await dbContext.TenantMemberships
            .AsNoTracking()
            .Where(membership => membership.UserId == userId)
            .Select(membership => membership.TenantId)
            .Take(2)
            .ToListAsync(cancellationToken);

        return companies.Count == 1 ? companies[0] : null;
    }

    public async Task<IReadOnlyList<SignInCompany>> CompaniesAsync(
        Guid userId,
        CancellationToken cancellationToken = default) =>
        await SignableCompaniesAsync(userId, cancellationToken);

    public async Task<LoginResult> SwitchCompanyAsync(
        Guid userId,
        Guid tenantId,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        List<SignInCompany> companies = await SignableCompaniesAsync(userId, cancellationToken);

        if (!companies.Any(company => company.TenantId == tenantId))
        {
            return LoginResult.Failed(LoginOutcome.InvalidCredentials);
        }

        IssuedSession? session = await sessionIssuer.IssueAsync(
            userId, tenantId, ipAddress, cancellationToken);

        if (session is null)
        {
            return LoginResult.Failed(LoginOutcome.InvalidCredentials);
        }

        // Recorded like a sign-in, because that is what it is from the company's point of
        // view: somebody arrived. An auditor reading one company's trail should see the
        // session that acted there, not have to infer it from another company's log.
        audit.Record(
            AuditAction.Login,
            "admin.audit-trail",
            "Switched to this company",
            entityId: userId,
            entityType: nameof(ApplicationUser),
            tenantId: tenantId,
            httpStatus: 200);

        await dbContext.SaveChangesAsync(cancellationToken);

        await RememberAsync(userId, tenantId, cancellationToken);

        return new LoginResult
        {
            Outcome = LoginOutcome.Succeeded,
            AccessToken = session.AccessToken,
            RefreshToken = session.RefreshToken,
            UserId = session.UserId,
            TenantId = session.TenantId,
            OnboardingCompleted = session.OnboardingCompleted,
        };
    }

    // The companies this account may sign in to, newest-used first so a client can
    // preselect without a second rule of its own.
    //
    // Read unfiltered on purpose: memberships sit outside the tenant query filter
    // because this read happens before any company is current — see TenantMembership.
    private async Task<List<SignInCompany>> SignableCompaniesAsync(
        Guid userId,
        CancellationToken cancellationToken)
    {
        var rows = await dbContext.TenantMemberships
            .AsNoTracking()
            .Where(membership => membership.UserId == userId
                && membership.Status == MembershipStatus.Active)
            .Join(
                dbContext.Tenants.AsNoTracking(),
                membership => membership.TenantId,
                tenant => tenant.Id,
                (membership, tenant) => new
                {
                    tenant.Id,
                    tenant.Name,
                    tenant.Slug,
                    tenant.LogoFileId,
                    membership.LastSelectedAt,
                })
            .OrderByDescending(row => row.LastSelectedAt)
            .ThenBy(row => row.Name)
            .ToListAsync(cancellationToken);

        // One lookup for the whole chooser. The logo is minted from the file id rather
        // than read as a column, because a stored signature would have expired.
        IReadOnlyDictionary<Guid, string> logoUrls = await logos.UrlsForAsync(
            rows.Select(row => row.LogoFileId), cancellationToken);

        return
        [
            .. rows.Select(row => new SignInCompany
            {
                TenantId = row.Id,
                Name = row.Name,
                Slug = row.Slug,
                LogoUrl = row.LogoFileId is Guid fileId
                    && logoUrls.TryGetValue(fileId, out string? url)
                        ? url
                        : null,
                LastSelectedAt = row.LastSelectedAt,
            }),
        ];
    }

    private async Task RememberAsync(
        Guid userId,
        Guid tenantId,
        CancellationToken cancellationToken)
    {
        TenantMembership? membership = await dbContext.TenantMemberships
            .FirstOrDefaultAsync(
                row => row.UserId == userId && row.TenantId == tenantId, cancellationToken);

        if (membership is null)
        {
            return;
        }

        membership.LastSelectedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task<bool> HasLapsedAsync(
        ApplicationUser user,
        CancellationToken cancellationToken)
    {
        // Every company this password opens, and the strictest expiry among them —
        // matching how the requirement itself is resolved in TenantPasswordValidator.
        // One password, so the company asking for thirty days gets thirty days even if
        // the other asks for none.
        //
        // Checked before the chooser has run, which is why it cannot be the current
        // company's policy: there is no current company yet. An account with no
        // membership anywhere is platform staff, who belong to no company and have no
        // company policy to lapse under.
        List<TenantSettings> everyCompany = await dbContext.TenantMemberships
            .AsNoTracking()
            .Where(membership => membership.UserId == user.Id)
            .Join(
                dbContext.Tenants.AsNoTracking(),
                membership => membership.TenantId,
                tenant => tenant.Id,
                (_, tenant) => tenant.Settings)
            .ToListAsync(cancellationToken);

        if (everyCompany.Count == 0)
        {
            return false;
        }

        PasswordPolicy policy = PasswordRules.Strictest(
            everyCompany.Select(settings => PasswordRules.Clamp(settings.PasswordPolicy)));

        return PasswordRules.HasExpired(
            policy, user.PasswordChangedAt, timeProvider.GetUtcNow());
    }
}
