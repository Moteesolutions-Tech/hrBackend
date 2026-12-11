using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// Signing in when the address belongs to more than one company.
//
// The chooser exists because a session carries its company inside a signed token, so the
// company has to be decided before anything is issued. One membership and nothing
// changes; several and there is a decision only the person can make.
//
// There is deliberately no ticket between the two calls — the password is sent again
// with the chosen company. A half-authenticated token or a challenge row would be a new
// credential to protect, and the client already holds the password at that moment
// because the person has just typed it. See LoginRequest.TenantId.
[Collection(PostgresCollection.Name)]
public class SignInCompanyChoiceTests(PostgresFixture fixture)
{
    private const string Password = "correct-horse";

    private async Task<Guid> RegisterAsync(string company, string email)
    {
        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Ada",
            LastName = "Okafor",
            Email = email,
            CompanyName = company,
            Password = Password,
            CountryCode = "NG",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        // Registration leaves the address unverified, and login refuses an unconfirmed
        // account before it ever reaches the chooser. Confirming here keeps these tests
        // about the company choice rather than about email verification.
        await using MoteeDbContext seed = fixture.CreateContext();

        ApplicationUser user = await seed.Users.FirstAsync(row => row.Id == registration.UserId);
        user.EmailConfirmed = true;
        await seed.SaveChangesAsync();

        return registration.TenantId;
    }

    // A second company for an address that already has one, as staff rather than owner.
    private async Task<Guid> AlsoWorksAtAsync(Guid userId, string company)
    {
        Guid tenantId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext();

        seed.Tenants.Add(new Tenant
        {
            Id = tenantId,
            Name = company,
            Slug = $"{company.ToLowerInvariant()}-{tenantId:N}",
            CountryCode = Domain.Common.CountryCode.Nigeria,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        seed.TenantMemberships.Add(new TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = tenantId,
            Status = MembershipStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return tenantId;
    }

    private static async Task<LoginResult> SignInAsync(
        ServiceProvider provider,
        string email,
        Guid? tenantId = null) =>
        await provider.CreateScope().ServiceProvider
            .GetRequiredService<ILoginService>()
            .LoginAsync(new LoginRequest
            {
                Email = email,
                Password = Password,
                TenantId = tenantId,
            });

    private async Task<Guid> UserIdAsync(string email)
    {
        await using MoteeDbContext read = fixture.CreateContext();

        return (await read.Users.AsNoTracking()
            .FirstAsync(user => user.Email == email)).Id;
    }

    // The ordinary case, and the one that must not have changed: one company, straight
    // in, no decision. Every account that exists today is this.
    [SkippableFact]
    public async Task OneCompanySignsStraightIn()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await fixture.ResetAsync();

        Guid tenantId = await RegisterAsync("Acme", "ada@example.com");

        await using ServiceProvider provider = fixture.BuildProvider();

        LoginResult result = await SignInAsync(provider, "ada@example.com");

        Assert.Equal(LoginOutcome.Succeeded, result.Outcome);
        Assert.Equal(tenantId, result.TenantId);
        Assert.NotNull(result.AccessToken);
        Assert.Empty(result.Companies);
    }

    [SkippableFact]
    public async Task TwoCompaniesAsksWhichOne()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await fixture.ResetAsync();

        Guid acme = await RegisterAsync("Acme", "ada@example.com");
        Guid beta = await AlsoWorksAtAsync(await UserIdAsync("ada@example.com"), "Beta");

        await using ServiceProvider provider = fixture.BuildProvider();

        LoginResult result = await SignInAsync(provider, "ada@example.com");

        Assert.Equal(LoginOutcome.TenantSelectionRequired, result.Outcome);

        // Nothing is issued. A token for one company would be picking on their behalf,
        // and a token for none would be a credential belonging nowhere.
        Assert.Null(result.AccessToken);
        Assert.Null(result.RefreshToken);

        // Both sides sorted. The ids are random guids, so comparing a sorted actual
        // against an unsorted expected passes or fails on the draw — which it did,
        // once each way, before this was written properly.
        Assert.Equal(
            new[] { acme, beta }.Order().ToArray(),
            result.Companies.Select(company => company.TenantId).Order().ToArray());

        // Enough to recognise an employer, and nothing more — this is rendered before
        // anybody is authenticated anywhere.
        Assert.All(result.Companies, company => Assert.False(string.IsNullOrWhiteSpace(company.Name)));
    }

    [SkippableFact]
    public async Task ChoosingACompanySignsInToIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await fixture.ResetAsync();

        await RegisterAsync("Acme", "ada@example.com");
        Guid beta = await AlsoWorksAtAsync(await UserIdAsync("ada@example.com"), "Beta");

        await using ServiceProvider provider = fixture.BuildProvider();

        LoginResult result = await SignInAsync(provider, "ada@example.com", beta);

        Assert.Equal(LoginOutcome.Succeeded, result.Outcome);
        Assert.Equal(beta, result.TenantId);
        Assert.NotNull(result.AccessToken);
    }

    // Asking for a company the address has no membership at is reported as bad
    // credentials, not as "not your company". Whether an address belongs somewhere is
    // not a thing a password endpoint should confirm — including to somebody holding a
    // correct password for a different company.
    [SkippableFact]
    public async Task AskingForSomebodyElsesCompanyReadsAsBadCredentials()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await fixture.ResetAsync();

        await RegisterAsync("Acme", "ada@example.com");
        await AlsoWorksAtAsync(await UserIdAsync("ada@example.com"), "Beta");

        // A company that exists and that she has nothing to do with.
        Guid strangers = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = strangers,
                Name = "Someone Else Ltd",
                Slug = $"else-{strangers:N}",
                CountryCode = Domain.Common.CountryCode.Nigeria,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        await using ServiceProvider provider = fixture.BuildProvider();

        LoginResult result = await SignInAsync(provider, "ada@example.com", strangers);

        Assert.Equal(LoginOutcome.InvalidCredentials, result.Outcome);
        Assert.Null(result.AccessToken);
    }

    // Suspension is per company, which is the other thing a shared account row could not
    // express. One suspended membership leaves one signable, so there is no decision and
    // she goes straight in — to the company she is still welcome at.
    [SkippableFact]
    public async Task ASuspendedCompanyIsNotOffered()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await fixture.ResetAsync();

        Guid acme = await RegisterAsync("Acme", "ada@example.com");
        Guid userId = await UserIdAsync("ada@example.com");
        Guid beta = await AlsoWorksAtAsync(userId, "Beta");

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            TenantMembership membership = await seed.TenantMemberships
                .FirstAsync(row => row.UserId == userId && row.TenantId == beta);

            membership.Status = MembershipStatus.Suspended;

            await seed.SaveChangesAsync();
        }

        await using ServiceProvider provider = fixture.BuildProvider();

        LoginResult result = await SignInAsync(provider, "ada@example.com");

        Assert.Equal(LoginOutcome.Succeeded, result.Outcome);
        Assert.Equal(acme, result.TenantId);
    }

    // Every membership suspended is not the same as a wrong password, and must not be
    // reported as one: the answer is "ask your administrator", and bad credentials would
    // send somebody round the same loop retyping a password that is correct.
    [SkippableFact]
    public async Task NoSignableCompanyIsSaidPlainly()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await fixture.ResetAsync();

        await RegisterAsync("Acme", "ada@example.com");
        Guid userId = await UserIdAsync("ada@example.com");

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            await seed.TenantMemberships
                .Where(membership => membership.UserId == userId)
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(membership => membership.Status, MembershipStatus.Suspended));
        }

        await using ServiceProvider provider = fixture.BuildProvider();

        Assert.Equal(
            LoginOutcome.NoCompany,
            (await SignInAsync(provider, "ada@example.com")).Outcome);
    }

    // ── switching without signing in again ──────────────────────────────────

    [SkippableFact]
    public async Task AnExistingSessionCanMoveToAnotherCompany()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await fixture.ResetAsync();

        Guid acme = await RegisterAsync("Acme", "ada@example.com");
        Guid userId = await UserIdAsync("ada@example.com");
        Guid beta = await AlsoWorksAtAsync(userId, "Beta");

        await using ServiceProvider provider = fixture.BuildProvider();

        ILoginService login = provider.CreateScope().ServiceProvider
            .GetRequiredService<ILoginService>();

        LoginResult moved = await login.SwitchCompanyAsync(userId, beta, null);

        Assert.Equal(LoginOutcome.Succeeded, moved.Outcome);
        Assert.Equal(beta, moved.TenantId);

        // A whole new session, because the company is inside the signed token and there
        // is no way to change it in place.
        Assert.NotNull(moved.AccessToken);

        // And back again, so this is a switch rather than a one-way door.
        Assert.Equal(acme, (await login.SwitchCompanyAsync(userId, acme, null)).TenantId);
    }

    [SkippableFact]
    public async Task ASessionCannotMoveToACompanyItHasNoMembershipAt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await fixture.ResetAsync();

        await RegisterAsync("Acme", "ada@example.com");
        Guid userId = await UserIdAsync("ada@example.com");

        await using ServiceProvider provider = fixture.BuildProvider();

        LoginResult refused = await provider.CreateScope().ServiceProvider
            .GetRequiredService<ILoginService>()
            .SwitchCompanyAsync(userId, Guid.NewGuid(), null);

        Assert.Equal(LoginOutcome.InvalidCredentials, refused.Outcome);
        Assert.Null(refused.AccessToken);
    }

    // The leak the multi-company case exposed in SessionIssuer, and the reason it is
    // worth a test rather than a careful read: the session's access-level labels were
    // keyed on the user alone, so an address employed at two companies would have been
    // labelled with the roles it holds at the other one.
    [SkippableFact]
    public async Task ASessionIsLabelledWithTheRolesHeldAtThatCompanyOnly()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await fixture.ResetAsync();

        await RegisterAsync("Acme", "ada@example.com");
        Guid userId = await UserIdAsync("ada@example.com");
        Guid beta = await AlsoWorksAtAsync(userId, "Beta");

        // A level at Beta, held by her there and nowhere else.
        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            Guid levelId = Guid.NewGuid();

            seed.AccessLevels.Add(new Domain.Authorization.AccessLevel
            {
                Id = levelId,
                TenantId = beta,
                Name = "Beta Payroll",
                Status = Domain.Authorization.AccessLevelStatus.Active,
                Kind = Domain.Authorization.AccessLevelKind.Custom,
                Scope = Domain.Authorization.DataScope.Everything,
                Permissions = [],
            });

            seed.UserAccessLevels.Add(new Domain.Authorization.UserAccessLevel
            {
                Id = Guid.NewGuid(),
                TenantId = beta,
                UserId = userId,
                AccessLevelId = levelId,
                AssignedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        await using ServiceProvider provider = fixture.BuildProvider();

        ISessionIssuer issuer = provider.CreateScope().ServiceProvider
            .GetRequiredService<ISessionIssuer>();

        IssuedSession? atBeta = await issuer.IssueAsync(userId, beta, null);
        IssuedSession? atAcme = await issuer.IssueAsync(
            userId, await AcmeIdAsync(userId), null);

        Assert.NotNull(atBeta);
        Assert.NotNull(atAcme);

        // The level she holds at Beta labels the Beta session.
        Assert.Contains("Beta Payroll", ClaimsOf(atBeta.AccessToken.Value));

        // And must not label the Acme one. She owns Acme, so that session reads "owner" —
        // naming a job at somebody else's company would be the leak this closes.
        Assert.DoesNotContain("Beta Payroll", ClaimsOf(atAcme.AccessToken.Value));
        Assert.Contains("owner", ClaimsOf(atAcme.AccessToken.Value));
    }

    // The token's payload as text. Read rather than trusted, because the labels are
    // inside a signed token and nothing else exposes them — IssuedSession deliberately
    // carries no role, since authorization resolves permissions per request and what is
    // written here can never grant anything.
    private static string ClaimsOf(string jwt)
    {
        string payload = jwt.Split('.')[1];

        // base64url, which drops the padding the decoder still wants.
        string padded = payload.Replace('-', '+').Replace('_', '/')
            .PadRight(payload.Length + ((4 - (payload.Length % 4)) % 4), '=');

        return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(padded));
    }

    private async Task<Guid> AcmeIdAsync(Guid userId)
    {
        await using MoteeDbContext read = fixture.CreateContext();

        return (await read.TenantMemberships.AsNoTracking()
            .FirstAsync(membership => membership.UserId == userId && membership.IsOwner))
            .TenantId;
    }
}
