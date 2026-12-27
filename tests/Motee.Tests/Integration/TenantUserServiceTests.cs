using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Authorization;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// The list behind the Users screen, and the source the access-level holder endpoints
// had no way to offer: assigning a level took a user id that nothing could produce.
[Collection(PostgresCollection.Name)]
public class TenantUserServiceTests(PostgresFixture fixture)
{
    private Guid _tenantId;

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        _tenantId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = _tenantId,
                Name = "Acme",
                Slug = $"acme-{_tenantId:N}",
                CountryCode = CountryCode.Nigeria,
            });

            await seed.SaveChangesAsync();
        }

        ServiceProvider provider = fixture.BuildProvider();
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        return provider;
    }

    private async Task AddUserAsync(
        Guid id,
        string first,
        string email,
        bool isOwner = false,
        bool emailConfirmed = true,
        DateTimeOffset? lockoutEnd = null,
        bool platformStaff = false)
    {
        await using MoteeDbContext seed = fixture.CreateContext();

        seed.Users.Add(new ApplicationUser
        {
            Id = id,
            IsPlatformStaff = platformStaff,

            // Set together, because the users table now enforces it: the flag removes
            // tenant scoping, so granting it without deciding what they may do is a
            // half-finished grant.
            PlatformRole = platformStaff ? Motee.Domain.Platform.PlatformRole.Support : null,
            FirstName = first,
            LastName = "Okafor",
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            EmailConfirmed = emailConfirmed,
            LockoutEnd = lockoutEnd,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        // What puts them on this company's list. The screen is driven from memberships
        // now rather than from each account's own tenant column — which is the only way
        // to list the right people once one address can belong to several companies.
        //
        // Platform staff get none: they carry no membership anywhere and operate across
        // all companies, so they fall out of the join rather than needing excluding.
        if (!platformStaff)
        {
            seed.TenantMemberships.Add(new Motee.Domain.Tenants.TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = id,
                TenantId = _tenantId,
                IsOwner = isOwner,
                Status = Motee.Domain.Tenants.MembershipStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
            });
        }

        await seed.SaveChangesAsync();
    }

    private static ITenantUserService Service(ServiceProvider provider) =>
        provider.CreateScope().ServiceProvider.GetRequiredService<ITenantUserService>();

    // ── locking, restricting and revoking ───────────────────────────────────
    //
    // Three states an admin can put somebody in, all per company: the same address can
    // be revoked here and working normally at its other employer. Each carries a reason
    // and who set it, because "why can Ben not sign in" is the question that follows.

    [SkippableFact]
    public async Task AnAccountIsLockedAndReleased()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adminId = Guid.NewGuid();
        Guid benId = Guid.NewGuid();

        await AddUserAsync(adminId, "Ada", "ada@acme.com", isOwner: true);
        await AddUserAsync(benId, "Ben", "ben@acme.com");

        ActAs(provider, adminId);

        TenantUserResult locked = await Service(provider).SetStateAsync(
            benId,
            new AccountStateRequest
            {
                State = ManagedAccountState.Locked,
                Reason = "Investigating a data export",
            });

        Assert.True(locked.Succeeded, locked.Outcome.ToString());
        Assert.Equal(UserAccountState.Locked, locked.User!.State);
        Assert.Equal("Investigating a data export", locked.User.StateReason);
        Assert.Equal(adminId, locked.User.StateChangedByUserId);
        Assert.NotNull(locked.User.StateChangedAt);

        // Locked cannot sign in here.
        Assert.False(await CanSignInAsync(benId));

        TenantUserResult released = await Service(provider).SetStateAsync(
            benId,
            new AccountStateRequest { State = ManagedAccountState.Active });

        Assert.Equal(UserAccountState.Active, released.User!.State);
        Assert.Null(released.User.StateReason);
        Assert.True(await CanSignInAsync(benId));
    }

    // Restricted is the one that still signs in. They keep their own profile and lose
    // every permission — which is the difference from locked, where they get nothing.
    [SkippableFact]
    public async Task ARestrictedAccountSignsInAndHoldsNoPermissions()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adminId = Guid.NewGuid();
        Guid benId = Guid.NewGuid();

        await AddUserAsync(adminId, "Ada", "ada@acme.com", isOwner: true);
        await AddUserAsync(benId, "Ben", "ben@acme.com");

        ActAs(provider, adminId);

        TenantUserResult restricted = await Service(provider).SetStateAsync(
            benId,
            new AccountStateRequest
            {
                State = ManagedAccountState.Restricted,
                Reason = "Performance review in progress",
            });

        Assert.Equal(UserAccountState.Restricted, restricted.User!.State);

        // The point of the state: they can still get in.
        Assert.True(await CanSignInAsync(benId));

        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        Assert.Equal(
            MembershipStatus.Restricted,
            (await context.TenantMemberships
                .IgnoreQueryFilters()
                .FirstAsync(membership => membership.UserId == benId)).Status);
    }

    // Revoking is the hard one: no access to this company at all.
    [SkippableFact]
    public async Task ARevokedAccountLosesThisCompanyOnly()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adminId = Guid.NewGuid();
        Guid benId = Guid.NewGuid();

        await AddUserAsync(adminId, "Ada", "ada@acme.com", isOwner: true);
        await AddUserAsync(benId, "Ben", "ben@acme.com");

        ActAs(provider, adminId);

        TenantUserResult revoked = await Service(provider).SetStateAsync(
            benId,
            new AccountStateRequest
            {
                State = ManagedAccountState.Revoked,
                Reason = "Left the company",
            });

        Assert.Equal(UserAccountState.Revoked, revoked.User!.State);
        Assert.False(await CanSignInAsync(benId));

        // The account itself is untouched — no lockout stamped on it, so the address
        // carries on working wherever else it is employed.
        await using MoteeDbContext context = fixture.CreateContext();

        Assert.Null((await context.Users.FirstAsync(user => user.Id == benId)).LockoutEnd);

        // And the row survives: "who used to have access here" is an audit question.
        Assert.Equal(
            MembershipStatus.Suspended,
            (await context.TenantMemberships
                .IgnoreQueryFilters()
                .FirstAsync(membership => membership.UserId == benId)).Status);
    }

    // The owner is the company's way back in. Locking them out leaves nobody who can
    // undo it, so it is refused rather than left as a support call.
    [SkippableFact]
    public async Task TheOwnerCannotBeLockedOut()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adminId = Guid.NewGuid();
        Guid ownerId = Guid.NewGuid();

        await AddUserAsync(ownerId, "Ada", "ada@acme.com", isOwner: true);
        await AddUserAsync(adminId, "Ben", "ben@acme.com");

        ActAs(provider, adminId);

        Assert.Equal(
            TenantUserOutcome.CannotActOnOwner,
            (await Service(provider).SetStateAsync(
                ownerId,
                new AccountStateRequest { State = ManagedAccountState.Revoked })).Outcome);
    }

    // Nor themselves. An admin who revokes their own account is a support ticket, and
    // the mistake is one click away on a screen listing everybody.
    [SkippableFact]
    public async Task AnAdminCannotActOnTheirOwnAccount()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adminId = Guid.NewGuid();

        await AddUserAsync(Guid.NewGuid(), "Ada", "ada@acme.com", isOwner: true);
        await AddUserAsync(adminId, "Ben", "ben@acme.com");

        ActAs(provider, adminId);

        Assert.Equal(
            TenantUserOutcome.CannotActOnSelf,
            (await Service(provider).SetStateAsync(
                adminId,
                new AccountStateRequest { State = ManagedAccountState.Locked })).Outcome);
    }

    // Somebody at another company is not on this list, so they cannot be acted on from
    // here. Without the check an admin could suspend an address they cannot even see.
    [SkippableFact]
    public async Task SomebodyWithNoMembershipHereIsNotFound()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adminId = Guid.NewGuid();

        await AddUserAsync(adminId, "Ada", "ada@acme.com", isOwner: true);

        ActAs(provider, adminId);

        Assert.Equal(
            TenantUserOutcome.NotFound,
            (await Service(provider).SetStateAsync(
                Guid.NewGuid(),
                new AccountStateRequest { State = ManagedAccountState.Locked })).Outcome);
    }

    private static void ActAs(ServiceProvider provider, Guid userId) =>
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();

    // An administrator acting on a membership takes it over, so what employment meant to
    // put back is void from that moment.
    //
    // Left in place, it was a way back in: an exit shuts the account and notes "reopen
    // this to Active", the administrator then restricts the same person, and the next
    // employment change finds the note and hands them an Active membership — the state
    // the administrator had just decided against.
    [SkippableFact]
    public async Task ActingOnAnAccountDiscardsWhatEmploymentMeantToPutBack()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adminId = Guid.NewGuid();
        Guid benId = Guid.NewGuid();

        await AddUserAsync(adminId, "Ada", "ada@acme.com", isOwner: true);
        await AddUserAsync(benId, "Ben", "ben@acme.com");

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            TenantMembership shut = await seed.TenantMemberships
                .IgnoreQueryFilters()
                .FirstAsync(membership => membership.UserId == benId);

            shut.Status = MembershipStatus.Suspended;
            shut.StatusReason = "No longer employed here.";
            shut.ClosedFromStatus = MembershipStatus.Active;

            await seed.SaveChangesAsync();
        }

        ActAs(provider, adminId);

        Assert.True((await Service(provider).SetStateAsync(
            benId,
            new AccountStateRequest
            {
                State = ManagedAccountState.Restricted,
                Reason = "Investigating a data export",
            })).Succeeded);

        await using MoteeDbContext read = fixture.CreateContext();

        TenantMembership membership = await read.TenantMemberships
            .IgnoreQueryFilters()
            .FirstAsync(candidate => candidate.UserId == benId);

        Assert.Equal(MembershipStatus.Restricted, membership.Status);
        Assert.Null(membership.ClosedFromStatus);
        Assert.Null(membership.ClosedFromReason);
    }

    private async Task<bool> CanSignInAsync(Guid userId)
    {
        await using MoteeDbContext context = fixture.CreateContext();

        TenantMembership membership = await context.TenantMemberships
            .IgnoreQueryFilters()
            .FirstAsync(candidate => candidate.UserId == userId
                && candidate.TenantId == _tenantId);

        return TenantMemberships.CanSignIn(membership);
    }

    [SkippableFact]
    public async Task ListsTheTenantsUsers()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AddUserAsync(Guid.NewGuid(), "Ada", "ada@acme.com", isOwner: true);
        await AddUserAsync(Guid.NewGuid(), "Ben", "ben@acme.com");

        IReadOnlyList<TenantUserDto> users = await Service(provider).ListAsync();

        Assert.Equal(2, users.Count);
        Assert.Equal(["Ada Okafor", "Ben Okafor"], users.Select(user => user.Name));
        Assert.Equal("AO", users[0].Initials);
    }

    // The owner bypasses every permission check, so an interface that showed only their
    // levels would report someone with no access who in fact has all of it.
    [SkippableFact]
    public async Task TheOwnerIsFlagged()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AddUserAsync(Guid.NewGuid(), "Ada", "ada@acme.com", isOwner: true);
        await AddUserAsync(Guid.NewGuid(), "Ben", "ben@acme.com");

        IReadOnlyList<TenantUserDto> users = await Service(provider).ListAsync();

        Assert.True(users.Single(user => user.Name == "Ada Okafor").IsOwner);
        Assert.False(users.Single(user => user.Name == "Ben Okafor").IsOwner);
    }

    // Platform staff operate across every tenant and carry no tenant id. They are not
    // this company's people and must never appear on its screens.
    [SkippableFact]
    public async Task PlatformStaffAreExcluded()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AddUserAsync(Guid.NewGuid(), "Ada", "ada@acme.com");
        await AddUserAsync(Guid.NewGuid(), "Staff", "staff@motee.com", platformStaff: true);

        IReadOnlyList<TenantUserDto> users = await Service(provider).ListAsync();

        Assert.Equal("Ada Okafor", Assert.Single(users).Name);
    }

    [SkippableFact]
    public async Task AnotherCompanysUsersAreNotVisible()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AddUserAsync(Guid.NewGuid(), "Ada", "ada@acme.com");

        Guid otherTenant = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = otherTenant,
                Name = "Globex",
                Slug = $"globex-{otherTenant:N}",
                CountryCode = CountryCode.Nigeria,
            });

            // Named rather than inline, so the membership below points at
            // this same account.
            Guid seededUserId = Guid.NewGuid();

            seed.Users.Add(new ApplicationUser
            {
                Id = seededUserId,
                FirstName = "Cara",
                LastName = "Ndu",
                Email = "cara@globex.com",
                NormalizedEmail = "CARA@GLOBEX.COM",
                EmailConfirmed = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            // Ties this account to the company: ICurrentEmployee reads the membership.
            seed.TenantMemberships.Add(new Motee.Domain.Tenants.TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = seededUserId,
                TenantId = otherTenant,
                Status = Motee.Domain.Tenants.MembershipStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        IReadOnlyList<TenantUserDto> users = await Service(provider).ListAsync();

        Assert.Equal("Ada Okafor", Assert.Single(users).Name);
    }

    // Registered but never verified. They cannot sign in and they are not locked out
    // either — the fix differs, so the states must not be conflated.
    [SkippableFact]
    public async Task AnUnverifiedAccountIsPending()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AddUserAsync(Guid.NewGuid(), "Ada", "ada@acme.com", emailConfirmed: false);

        Assert.Equal(UserAccountState.Pending, Assert.Single(await Service(provider).ListAsync()).State);
    }

    [SkippableFact]
    public async Task AnAccountInLockoutIsLockedAndSaysUntilWhen()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DateTimeOffset until = DateTimeOffset.UtcNow.AddMinutes(15);
        await AddUserAsync(Guid.NewGuid(), "Ada", "ada@acme.com", lockoutEnd: until);

        TenantUserDto user = Assert.Single(await Service(provider).ListAsync());

        // AutoLocked rather than Locked: this one ends by itself, and an administrator's
        // lock does not. The screen needs to tell a reader which, because the fix differs.
        Assert.Equal(UserAccountState.AutoLocked, user.State);
        Assert.NotNull(user.LockedUntil);
    }

    // Identity leaves LockoutEnd set after it expires, so a past date must not read as
    // locked — otherwise an account stays visibly locked forever after one bad evening.
    [SkippableFact]
    public async Task AnExpiredLockoutIsActiveAgain()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AddUserAsync(
            Guid.NewGuid(), "Ada", "ada@acme.com",
            lockoutEnd: DateTimeOffset.UtcNow.AddMinutes(-5));

        TenantUserDto user = Assert.Single(await Service(provider).ListAsync());

        Assert.Equal(UserAccountState.Active, user.State);
        Assert.Null(user.LockedUntil);
    }

    [SkippableFact]
    public async Task EveryHeldLevelIsListed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid userId = Guid.NewGuid();
        await AddUserAsync(userId, "Ada", "ada@acme.com");

        Guid active = await AddLevelAsync("HR Admin", AccessLevelStatus.Active, userId);
        Guid retired = await AddLevelAsync("Recruiter", AccessLevelStatus.Inactive, userId);

        TenantUserDto user = Assert.Single(await Service(provider).ListAsync());

        Assert.Equal(2, user.AccessLevels.Count);

        // A deactivated level grants nothing but is still assigned. An admin asking why
        // someone lost access needs to see that here rather than on another screen.
        Assert.True(user.AccessLevels.Single(level => level.Id == active).IsActive);
        Assert.False(user.AccessLevels.Single(level => level.Id == retired).IsActive);
    }

    // Users are not covered by the global tenant filter, so assigning has to check the
    // person belongs to this company itself. Without that clause an admin who knows a
    // user id from another company can hand them one of their own levels — changing what
    // somebody in a company they do not administer is allowed to do.
    [SkippableFact]
    public async Task ALevelCannotBeAssignedToAnotherCompanysUser()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid levelId = Guid.NewGuid();

        await using (MoteeDbContext context = fixture.CreateContext(_tenantId))
        {
            context.AccessLevels.Add(new AccessLevel
            {
                Id = levelId,
                TenantId = _tenantId,
                Name = "HR Admin",
                Kind = AccessLevelKind.Custom,
                Status = AccessLevelStatus.Active,
                Scope = DataScope.Everything,
                Permissions = [],
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

            await context.SaveChangesAsync();
        }

        Guid otherTenant = Guid.NewGuid();
        Guid outsiderId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = otherTenant,
                Name = "Globex",
                Slug = $"globex-{otherTenant:N}",
                CountryCode = CountryCode.Nigeria,
            });

            seed.Users.Add(new ApplicationUser
            {
                Id = outsiderId,
                FirstName = "Cara",
                LastName = "Ndu",
                Email = "cara@globex.com",
                NormalizedEmail = "CARA@GLOBEX.COM",
                EmailConfirmed = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            // Ties this account to the company: ICurrentEmployee reads the membership.
            seed.TenantMemberships.Add(new Motee.Domain.Tenants.TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = outsiderId,
                TenantId = otherTenant,
                Status = Motee.Domain.Tenants.MembershipStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        IAccessLevelService levels = provider.CreateScope().ServiceProvider
            .GetRequiredService<IAccessLevelService>();

        AccessLevelResult result = await levels.AssignAsync(outsiderId, levelId);

        Assert.Equal(AccessLevelOutcome.UserNotFound, result.Outcome);

        await using MoteeDbContext check = fixture.CreateContext();
        Assert.Empty(check.UserAccessLevels.IgnoreQueryFilters().ToList());
    }

    private async Task<Guid> AddLevelAsync(string name, AccessLevelStatus status, Guid userId)
    {
        Guid levelId = Guid.NewGuid();

        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        context.AccessLevels.Add(new AccessLevel
        {
            Id = levelId,
            TenantId = _tenantId,
            Name = name,
            Kind = AccessLevelKind.Custom,
            Status = status,
            Scope = DataScope.Everything,
            Permissions = [],
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        context.UserAccessLevels.Add(new UserAccessLevel
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            UserId = userId,
            AccessLevelId = levelId,
            AssignedAt = DateTimeOffset.UtcNow,
        });

        await context.SaveChangesAsync();

        return levelId;
    }
}
