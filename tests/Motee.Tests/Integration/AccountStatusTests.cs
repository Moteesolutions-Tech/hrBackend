using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Common;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Whether somebody can sign in, asked of the directory.
//
// Neither employee payload said anything about an account, so the only account signal
// any screen had was the outstanding-invitations list — which by construction cannot
// name the people who were never invited. "We imported two hundred in March; which of
// them has still never signed in?" had no answer short of exporting both lists and
// matching them by hand, and those are exactly the people worth chasing.
//
// Written before the rule.
[Collection(PostgresCollection.Name)]
public class AccountStatusTests(PostgresFixture fixture)
{
    private static readonly DateOnly Today = new(2026, 6, 15);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Today.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _departmentId;

    // The migrated case: on the books for years, never given a way in.
    [SkippableFact]
    public async Task SomebodyAddedByHandAndNeverInvitedHasNoAccount()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await Resolve<IEmployeeService>(provider).CreateAsync(Employee("ada"));

        EmployeeListItemDto row = await RowAsync(provider, "Ada Okafor");

        Assert.Equal(AccountStatus.NotInvited, row.AccountStatus);
        Assert.Null(row.InvitedAt);
        Assert.Null(row.InviteExpiresAt);
        Assert.Null(row.ActivatedAt);
    }

    [SkippableFact]
    public async Task AnOutstandingInvitationShowsAsInvited()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await InviteAsync(provider, "ada");

        EmployeeListItemDto row = await RowAsync(provider, "Ada Okafor");

        Assert.Equal(AccountStatus.Invited, row.AccountStatus);
        Assert.Equal(_clock.GetUtcNow(), row.InvitedAt);
        Assert.True(row.InviteExpiresAt > _clock.GetUtcNow());
        Assert.Null(row.ActivatedAt);
    }

    // The state a migration quietly produces: links went out, nobody opened them, and
    // a fortnight later every one of them is dead. The row has to say so, because the
    // action is HR's rather than theirs.
    [SkippableFact]
    public async Task AnInvitationNobodyUsedLapsesIntoInviteExpired()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await InviteAsync(provider, "ada");

        _clock.Advance(InvitationPolicy.Lifetime + TimeSpan.FromDays(1));

        EmployeeListItemDto row = await RowAsync(provider, "Ada Okafor");

        Assert.Equal(AccountStatus.InviteExpired, row.AccountStatus);
        Assert.NotNull(row.InvitedAt);
        Assert.True(row.InviteExpiresAt < _clock.GetUtcNow());
        Assert.Null(row.ActivatedAt);
    }

    [SkippableFact]
    public async Task AcceptingTheInvitationActivatesTheAccount()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await InviteAsync(provider, "ada");

        AcceptInviteResult accepted = await Resolve<IEmployeeInvitationService>(provider)
            .AcceptAsync(token, Accept());

        Assert.Equal(AcceptInviteOutcome.Succeeded, accepted.Outcome);

        EmployeeListItemDto row = await RowAsync(provider, "Ada Okafor");

        Assert.Equal(AccountStatus.Activated, row.AccountStatus);
        Assert.Equal(_clock.GetUtcNow(), row.ActivatedAt);

        // Nothing is outstanding any more: the link they used is spent, so a screen
        // cannot offer to chase it.
        Assert.Null(row.InviteExpiresAt);
    }

    // Withdrawn, not used. They are back to having no way in — but the fact that
    // somebody once sent them one survives, because "invited in March and withdrawn in
    // April" is a different conversation from "never invited".
    [SkippableFact]
    public async Task AWithdrawnInvitationLeavesThemWithNoAccount()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await InviteAsync(provider, "ada");

        Guid employeeId = (await RowAsync(provider, "Ada Okafor")).Id;
        Assert.True((await Resolve<IEmployeeInvitationService>(provider)
            .RevokeAsync(employeeId)).Succeeded);

        EmployeeListItemDto row = await RowAsync(provider, "Ada Okafor");

        Assert.Equal(AccountStatus.NotInvited, row.AccountStatus);
        Assert.NotNull(row.InvitedAt);
        Assert.Null(row.InviteExpiresAt);
    }

    // Resending after a lapse revokes the dead link and issues a live one, so they are
    // waiting on themselves again. The rule has to read the furthest-out link rather
    // than any link, or a resent invitation would still show as expired for ever.
    [SkippableFact]
    public async Task ResendingAfterALapsePutsThemBackToInvited()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await InviteAsync(provider, "ada");
        _clock.Advance(InvitationPolicy.Lifetime + TimeSpan.FromDays(1));

        EmployeeListItemDto lapsed = await RowAsync(provider, "Ada Okafor");
        Assert.Equal(AccountStatus.InviteExpired, lapsed.AccountStatus);

        Guid employeeId = lapsed.Id;

        Assert.True((await Resolve<IEmployeeInvitationService>(provider)
            .IssueAsync(employeeId)).Succeeded);

        EmployeeListItemDto row = await RowAsync(provider, "Ada Okafor");

        Assert.Equal(AccountStatus.Invited, row.AccountStatus);
        Assert.Equal(_clock.GetUtcNow(), row.InvitedAt);
    }

    // The acceptance criterion: one request, not two lists matched by hand.
    [SkippableFact]
    public async Task HrCanListWhoHasNeverSignedInInOneRequest()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await Resolve<IEmployeeService>(provider).CreateAsync(Employee("ada"));
        await Resolve<IEmployeeService>(provider).CreateAsync(Employee("chidi"));
        await InviteAsync(provider, "bola");
        await Resolve<IEmployeeInvitationService>(provider)
            .AcceptAsync(await InviteAsync(provider, "dapo"), Accept());

        PagedResult<EmployeeListItemDto> never = await Resolve<IEmployeeService>(provider)
            .ListAsync(Query(AccountStatus.NotInvited));

        Assert.Equal(2, never.TotalItems);
        Assert.Equal(
            ["Ada Okafor", "Chidi Okafor"],
            never.Items.Select(item => item.Name).Order());
    }

    // The filter is the same rule restated as SQL, and a restatement is a thing that
    // drifts. Every status, against the same company, asserting that what comes back
    // is exactly what the rows themselves say.
    [SkippableFact]
    public async Task TheFilterAgreesWithWhatTheRowsSay()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await Resolve<IEmployeeService>(provider).CreateAsync(Employee("ada"));
        await InviteAsync(provider, "bola");
        await Resolve<IEmployeeInvitationService>(provider)
            .AcceptAsync(await InviteAsync(provider, "chidi"), Accept());

        // And one whose link lapsed, invited far enough back that only theirs has.
        await InviteAsync(provider, "dapo", at: -(int)InvitationPolicy.Lifetime.TotalDays - 1);

        IReadOnlyList<EmployeeListItemDto> everyone = (await Resolve<IEmployeeService>(provider)
            .ListAsync(Query(null))).Items;

        Assert.Equal(4, everyone.Count);

        foreach (AccountStatus status in Enum.GetValues<AccountStatus>())
        {
            IReadOnlyList<EmployeeListItemDto> matching = (await Resolve<IEmployeeService>(provider)
                .ListAsync(Query(status))).Items;

            Assert.Equal(
                everyone.Where(item => item.AccountStatus == status)
                    .Select(item => item.Name)
                    .Order(),
                matching.Select(item => item.Name).Order());

            // Not vacuously: each status has somebody in it here.
            Assert.NotEmpty(matching);
            Assert.All(matching, item => Assert.Equal(status, item.AccountStatus));
        }
    }

    // Resending is as often done from the person's own page as from the directory, and
    // the button cannot know whether to offer itself without this.
    [SkippableFact]
    public async Task TheProfileSaysTheSameAsTheDirectoryRow()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await InviteAsync(provider, "ada");

        EmployeeListItemDto row = await RowAsync(provider, "Ada Okafor");
        EmployeeDto? profile = await Resolve<IEmployeeService>(provider).GetAsync(row.Id);

        Assert.NotNull(profile);
        Assert.Equal(row.AccountStatus, profile.AccountStatus);
        Assert.Equal(row.InvitedAt, profile.InvitedAt);
        Assert.Equal(row.InviteExpiresAt, profile.InviteExpiresAt);
        Assert.Equal(row.ActivatedAt, profile.ActivatedAt);
    }

    // ── arrangement ─────────────────────────────────────────────────────────

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Owner",
            LastName = "Okafor",
            Email = "owner@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = "NG",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            registration.UserId.ToString();

        _departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static EmployeeQuery Query(AccountStatus? account) => new()
    {
        Scope = DataScope.Everything,
        AccountStatus = account,
    };

    private static async Task<EmployeeListItemDto> RowAsync(ServiceProvider provider, string name)
    {
        PagedResult<EmployeeListItemDto> page = await Resolve<IEmployeeService>(provider)
            .ListAsync(Query(null));

        return page.Items.Single(item => item.Name == name);
    }

    // Invited now by default, or `at` days from now — a link issued a fortnight ago is
    // how a company arrives at a directory full of dead invitations.
    private async Task<string> InviteAsync(ServiceProvider provider, string handle, int at = 0)
    {
        _clock.Advance(TimeSpan.FromDays(at));

        InviteResult invited = await Resolve<IEmployeeInvitationService>(provider)
            .InviteAsync(new InviteRequest
            {
                FirstName = char.ToUpperInvariant(handle[0]) + handle[1..],
                LastName = "Okafor",
                Email = $"{handle}@acme.com",
                JobTitle = "Engineer",
                DepartmentId = _departmentId,
                EmploymentType = EmploymentType.FullTime,
                StartDate = Today.AddDays(7),
            });

        Assert.True(invited.Succeeded, invited.Outcome.ToString());

        _clock.Advance(TimeSpan.FromDays(-at));

        return invited.Token!;
    }

    private static AcceptInviteRequest Accept() => new()
    {
        Password = "correct-horse",
        Phone = "08012345678",
        Nationality = "Nigerian",
        EmergencyContactName = "Bola Okafor",
        EmergencyContactRelationship = "Sister",
        EmergencyContactPhone = "08087654321",
    };

    private EmployeeRequest Employee(string handle) => new()
    {
        FirstName = char.ToUpperInvariant(handle[0]) + handle[1..],
        LastName = "Okafor",
        Email = $"{handle}@acme.com",
        Phone = "08012345678",
        JobTitle = "Engineer",
        DepartmentId = _departmentId,
        EmploymentType = EmploymentType.FullTime,
        Status = EmployeeStatus.Active,
        StartDate = Today.AddYears(-3),
    };
}
