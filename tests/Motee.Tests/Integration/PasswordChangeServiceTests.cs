using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Domain.Settings;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// Changing your own password from inside the product.
//
// There was no route for it at all, so My Profile's Security section had to send
// somebody round the forgotten-password email to change a password they already knew: an
// email, a six-digit code and a flow built for people who are locked out, for a person
// sitting signed in.
//
// The rules are not a reset's. Knowing the current password is what authorises it, the
// company's own strength policy applies, and every device is signed out — the one that
// made the change gets a replacement session so the person stays where they were.
//
// Written before the service.
[Collection(PostgresCollection.Name)]
public class PasswordChangeServiceTests(PostgresFixture fixture)
{
    private const string Email = "ada@acme.com";
    private const string OldPassword = "correct-horse";
    private const string NewPassword = "battery-staple-9";

    private Guid _tenantId;
    private Guid _userId;

    [SkippableFact]
    public async Task ChangesThePasswordWhenTheCurrentOneIsGiven()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        PasswordChangeResult result = await Change(provider).ChangeAsync(OldPassword, NewPassword);

        Assert.True(result.Succeeded, $"{result.Outcome} / {result.Refusal}");

        // The new one works and the old one does not, which is the whole of the claim.
        Assert.Equal(LoginOutcome.Succeeded, (await SignInAsync(provider, NewPassword)).Outcome);
        Assert.NotEqual(LoginOutcome.Succeeded, (await SignInAsync(provider, OldPassword)).Outcome);
    }

    // The device that made the change keeps going. Without a replacement session the
    // person who just changed their password is the first one signed out by it.
    [SkippableFact]
    public async Task AndHandsBackASessionForTheDeviceThatMadeIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        PasswordChangeResult result = await Change(provider).ChangeAsync(OldPassword, NewPassword);

        IssuedSession session = result.Session!;

        Assert.Equal(_userId, session.UserId);
        Assert.Equal(_tenantId, session.TenantId);
        Assert.NotEmpty(session.AccessToken.Value);

        // And the refresh token it came with is usable, so the client can carry on
        // rotating rather than being bounced to the sign-in screen on the next hour.
        Assert.True((await Resolve<IRefreshTokenService>(provider)
            .RotateAsync(session.RefreshToken.Value, null)).Succeeded);
    }

    // Every other device goes. Somebody changing their password often does it because
    // they think another person has the old one.
    [SkippableFact]
    public async Task AndSignsTheOtherDevicesOut()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IssuedRefreshToken phone = await Resolve<IRefreshTokenService>(provider)
            .IssueAsync(_userId, _tenantId, null);

        await Change(provider).ChangeAsync(OldPassword, NewPassword);

        Assert.False((await Resolve<IRefreshTokenService>(provider)
            .RotateAsync(phone.Value, null)).Succeeded);
    }

    [SkippableFact]
    public async Task TheWrongCurrentPasswordChangesNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        PasswordChangeResult result = await Change(provider)
            .ChangeAsync("not-my-password", NewPassword);

        Assert.Equal(PasswordChangeOutcome.WrongPassword, result.Outcome);
        Assert.Null(result.Session);

        // Still the old one, and no session was thrown away on the way to refusing.
        Assert.Equal(LoginOutcome.Succeeded, (await SignInAsync(provider, OldPassword)).Outcome);
    }

    // Submitting the password you already have is not a change, whatever the reuse
    // policy says — with no history kept the validator would allow it straight back, and
    // reporting that as done would have somebody believe their other devices had been
    // signed out when nothing happened at all.
    [SkippableFact]
    public async Task TheSamePasswordAgainIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            PasswordChangeOutcome.SameAsCurrent,
            (await Change(provider).ChangeAsync(OldPassword, OldPassword)).Outcome);
    }

    // Nobody signed in, nothing to change. The caller is the session rather than an
    // argument, so this is the only way to reach it without one.
    [SkippableFact]
    public async Task WithNobodySignedInThereIsNothingToChange()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId = null;

        Assert.Equal(
            PasswordChangeOutcome.NotSignedIn,
            (await Change(provider).ChangeAsync(OldPassword, NewPassword)).Outcome);
    }

    // ── the company's own policy ────────────────────────────────────────────

    // The same validator the sign-up form and the reset run, which is what makes this
    // the company's policy rather than a second opinion about passwords.
    [SkippableFact]
    public async Task TheCompanysStrengthPolicyApplies()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await PolicyAsync(new PasswordPolicy
        {
            MinLength = 16,
            RequireUppercase = true,
            RequireNumbers = true,
            RequireSymbols = true,
        });

        PasswordChangeResult result = await Change(provider)
            .ChangeAsync(OldPassword, "battery-staple-9");

        Assert.Equal(PasswordChangeOutcome.WeakPassword, result.Outcome);

        // And it says what this company requires, rather than "not acceptable" — a
        // Security section that refuses without saying why gives somebody nothing to do.
        Assert.False(string.IsNullOrWhiteSpace(result.Refusal));

        // Something that satisfies all four goes through.
        Assert.True((await Change(provider)
            .ChangeAsync(OldPassword, "Battery-Staple-99")).Succeeded);
    }

    [SkippableFact]
    public async Task AndSoDoesTheReusePolicy()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await PolicyAsync(new PasswordPolicy { PreventReuse = 3 });

        Assert.True((await Change(provider).ChangeAsync(OldPassword, NewPassword)).Succeeded);

        // Back to the one they started with, which the history now forbids. Reported as
        // reuse rather than weakness: the password is fine and the advice differs.
        Assert.Equal(
            PasswordChangeOutcome.PreviouslyUsed,
            (await Change(provider).ChangeAsync(NewPassword, OldPassword)).Outcome);
    }

    // The history is written by the change as well as by the reset. Both go through one
    // writer precisely so a reuse policy cannot apply to one route and not the other.
    [SkippableFact]
    public async Task ChangingKeepsTheOutgoingPasswordWhereThePolicyAsksForIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await PolicyAsync(new PasswordPolicy { PreventReuse = 3 });

        await Change(provider).ChangeAsync(OldPassword, NewPassword);

        await using MoteeDbContext read = fixture.CreateContext();

        Assert.Equal(
            1,
            await read.PasswordHistory.CountAsync(entry => entry.UserId == _userId));
    }

    // And with no reuse policy nothing is kept. A table of everybody's old password
    // hashes that no rule reads is a liability with no purpose.
    [SkippableFact]
    public async Task ButKeepsNothingWhenNoPolicyAsksForIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await Change(provider).ChangeAsync(OldPassword, NewPassword);

        await using MoteeDbContext read = fixture.CreateContext();

        Assert.Equal(
            0,
            await read.PasswordHistory.CountAsync(entry => entry.UserId == _userId));
    }

    // ── arrangement ─────────────────────────────────────────────────────────

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Ada",
            LastName = "Okafor",
            Email = Email,
            CompanyName = "Acme Corporation",
            Password = OldPassword,
            CountryCode = "NG",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;
        _userId = registration.UserId;

        // Registration leaves the address unverified. Somebody changing a password from
        // inside the product has been signed in, which means they confirmed it - without
        // this the sign-ins these tests use to prove the change took hold are refused for
        // a reason that has nothing to do with the password.
        await ConfirmAsync();

        ServiceProvider provider = fixture.BuildProvider();

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            _userId.ToString();

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IPasswordChangeService Change(ServiceProvider provider) =>
        Resolve<IPasswordChangeService>(provider);

    private async Task ConfirmAsync()
    {
        await using MoteeDbContext seed = fixture.CreateContext();

        Infrastructure.Identity.ApplicationUser user =
            await seed.Users.FirstAsync(row => row.Id == _userId);

        user.EmailConfirmed = true;

        await seed.SaveChangesAsync();
    }

    private static Task<LoginResult> SignInAsync(ServiceProvider provider, string password) =>
        Resolve<ILoginService>(provider)
            .LoginAsync(new LoginRequest { Email = Email, Password = password });

    // TenantSettings is a jsonb column behind a value converter, so it has to be
    // replaced rather than mutated.
    private async Task PolicyAsync(PasswordPolicy policy)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Tenant tenant = await seed.Tenants.FirstAsync(row => row.Id == _tenantId);

        tenant.Settings = tenant.Settings with { PasswordPolicy = policy };

        await seed.SaveChangesAsync();
    }
}
