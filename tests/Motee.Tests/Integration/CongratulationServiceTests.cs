using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Community;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Domain.Community;
using Motee.Domain.Employees;
using Motee.Domain.Notifications;
using Motee.Domain.Organisation;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// Congratulating a colleague.
//
// The web app held these in a Set in component state: the button reset on every
// refresh, two people could not see each other's, and the person being congratulated
// was never told. Three rules carry the weight here:
//
//   - A congratulation is per occurrence, so a birthday can be marked every year.
//   - A second click from the same person is the button not having updated.
//   - Fourteen colleagues congratulating somebody is fourteen greetings, and the one
//     thing this must not do is drop thirteen of them.
[Collection(PostgresCollection.Name)]
public class CongratulationServiceTests(PostgresFixture fixture)
{
    private Guid _tenantId;
    private Guid _adaId;
    private Guid _benId;
    private Guid _adaUserId;
    private Guid _benUserId;

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Owner",
            LastName = "Bello",
            Email = "owner@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = "NG",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;

        ServiceProvider provider = fixture.BuildProvider();
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        Guid departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _adaId = await HireAsync(provider, departmentId, "Ada", "ada@acme.com");
        _benId = await HireAsync(provider, departmentId, "Ben", "ben@acme.com");

        _adaUserId = await GiveAccountAsync(_adaId, "ada");
        _benUserId = await GiveAccountAsync(_benId, "ben");

        ActAs(provider, _adaUserId);

        return provider;
    }

    private static void ActAs(ServiceProvider provider, Guid userId) =>
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();

    private async Task<Guid> GiveAccountAsync(Guid employeeId, string handle)
    {
        Guid userId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Users.Add(new ApplicationUser
        {
            Id = userId,
            FirstName = handle,
            LastName = "Okafor",
            Email = $"{handle}-login@acme.com",
            NormalizedEmail = $"{handle.ToUpperInvariant()}-LOGIN@ACME.COM",
            EmailConfirmed = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        seed.TenantMemberships.Add(new TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = _tenantId,
            EmployeeId = employeeId,
            Status = MembershipStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return userId;
    }

    private static async Task<Guid> HireAsync(
        ServiceProvider provider,
        Guid departmentId,
        string first,
        string email) =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = first,
            LastName = "Okafor",
            Email = email,
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = departmentId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
        })).Employee!.Id;

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1);

    private static CongratulationRequest For(
        Guid personId,
        CelebrationOccasion occasion = CelebrationOccasion.Birthday,
        DateOnly? on = null,
        string? message = null) => new()
    {
        PersonEmployeeId = personId,
        Occasion = occasion,
        OccasionOn = on ?? Today,
        Message = message,
    };

    private async Task<List<Notification>> NoticesAsync(Guid userId)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.Notifications
            .IgnoreQueryFilters()
            .Where(notice => notice.UserId == userId
                && notice.Kind == NotificationKind.Congratulated)
            .ToListAsync();
    }

    [SkippableFact]
    public async Task ACongratulationReachesThePersonItIsFor()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        CongratulationResult sent = await Resolve<ICongratulationService>(provider)
            .SendAsync(For(_benId, message: "Many happy returns!"));

        Assert.True(sent.Succeeded, sent.Outcome.ToString());
        Assert.Equal(1, sent.Tally!.Count);
        Assert.True(sent.Tally.Mine);
        Assert.Equal("Ada Okafor", Assert.Single(sent.Tally.From));

        // Told, which is the thing the browser-only version could never do.
        Notification notice = Assert.Single(await NoticesAsync(_benUserId));

        Assert.Contains("Ada Okafor", notice.Title, StringComparison.Ordinal);
        Assert.Contains("Many happy returns!", notice.Body, StringComparison.Ordinal);

        // Their own screen, not the console's. Everybody has a birthday, and most people
        // cannot open /workspace/community.
        Assert.Equal("/company/community", notice.Href);
    }

    [SkippableFact]
    public async Task TheKeyIsTheOneTheCalendarGivesTheCard()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DateOnly on = Today;

        CongratulationResult sent = await Resolve<ICongratulationService>(provider)
            .SendAsync(For(_benId, on: on));

        // Matched to the card without the client inventing a second format. Two readings
        // of this would come apart silently — the only symptom is a count that never
        // moves.
        Assert.Equal($"birthday:{_benId:D}:{on:yyyy-MM-dd}", sent.Tally!.OccasionKey);
    }

    [SkippableFact]
    public async Task ASecondClickFromTheSamePersonIsNotASecondGreeting()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ICongratulationService congratulations = Resolve<ICongratulationService>(provider);

        await congratulations.SendAsync(For(_benId));

        Assert.Equal(
            CongratulationOutcome.AlreadySent,
            (await congratulations.SendAsync(For(_benId))).Outcome);
    }

    [SkippableFact]
    public async Task EverybodyWhoSendsOneIsCounted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid cara = await HireAsync(provider, await AnyDepartmentAsync(provider), "Cara", "cara@acme.com");
        Guid caraUser = await GiveAccountAsync(cara, "cara");

        await Resolve<ICongratulationService>(provider).SendAsync(For(_benId));

        ActAs(provider, caraUser);

        CongratulationResult second = await Resolve<ICongratulationService>(provider)
            .SendAsync(For(_benId));

        Assert.True(second.Succeeded, second.Outcome.ToString());
        Assert.Equal(2, second.Tally!.Count);
        Assert.Equal(["Ada Okafor", "Cara Okafor"], second.Tally.From);

        // Two greetings, two notices. Keyed on the occasion rather than the sender, the
        // second would have been swallowed as a duplicate of the first.
        Assert.Equal(2, (await NoticesAsync(_benUserId)).Count);
    }

    [SkippableFact]
    public async Task ABirthdayComesRoundEveryYear()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ICongratulationService congratulations = Resolve<ICongratulationService>(provider);

        DateOnly thisYear = Today;
        DateOnly lastYear = thisYear.AddYears(-1);

        Assert.True((await congratulations.SendAsync(For(_benId, on: lastYear))).Succeeded);

        // The same person, the same occasion, a different occurrence. Without the date in
        // the key this would be refused as already sent.
        Assert.True((await congratulations.SendAsync(For(_benId, on: thisYear))).Succeeded);

        Assert.Equal(1, (await congratulations.TallyAsync(thisYear, thisYear)).Single().Count);
    }

    [SkippableFact]
    public async Task AnAnniversaryAndABirthdayOnOneDayAreTwoOccasions()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ICongratulationService congratulations = Resolve<ICongratulationService>(provider);

        DateOnly on = Today;

        Assert.True((await congratulations.SendAsync(For(_benId, on: on))).Succeeded);
        Assert.True((await congratulations
            .SendAsync(For(_benId, CelebrationOccasion.Anniversary, on)))
            .Succeeded);

        IReadOnlyList<CongratulationTallyDto> tallies =
            await congratulations.TallyAsync(on, on);

        Assert.Equal(2, tallies.Count);
        Assert.All(tallies, tally => Assert.Equal(1, tally.Count));
    }

    [SkippableFact]
    public async Task NobodyCongratulatesThemselves()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            CongratulationOutcome.NotYourOwnOccasion,
            (await Resolve<ICongratulationService>(provider).SendAsync(For(_adaId))).Outcome);
    }

    [SkippableFact]
    public async Task NextMonthsBirthdayHasNotHappenedYet()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            CongratulationOutcome.NotYet,
            (await Resolve<ICongratulationService>(provider)
                .SendAsync(For(_benId, on: DateOnly.FromDateTime(DateTime.UtcNow).AddMonths(1))))
                .Outcome);
    }

    [SkippableFact]
    public async Task SomebodyWhoDoesNotWorkHereCannotBeCongratulated()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            CongratulationOutcome.PersonNotFound,
            (await Resolve<ICongratulationService>(provider).SendAsync(For(Guid.NewGuid())))
                .Outcome);
    }

    [SkippableFact]
    public async Task TheOwnerHasNoColleagueRelationshipToSendOneFrom()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid owner = await fixture.CreateContext(_tenantId).TenantMemberships
            .Where(membership => membership.IsOwner)
            .Select(membership => membership.UserId)
            .FirstAsync();

        ActAs(provider, owner);

        // They run the company rather than work there, so they have no employee record —
        // and a congratulation is from one colleague to another.
        Assert.Equal(
            CongratulationOutcome.NoEmployeeRecord,
            (await Resolve<ICongratulationService>(provider).SendAsync(For(_benId))).Outcome);
    }

    [SkippableFact]
    public async Task SomebodyElsesCongratulationIsCountedButNotMine()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await Resolve<ICongratulationService>(provider).SendAsync(For(_benId));

        ActAs(provider, _benUserId);

        CongratulationTallyDto tally = Assert.Single(
            await Resolve<ICongratulationService>(provider).TallyAsync(Today, Today));

        Assert.Equal(1, tally.Count);

        // Ben is the one being congratulated, so the button on his own card is not his to
        // have clicked.
        Assert.False(tally.Mine);
    }

    [SkippableFact]
    public async Task AWindowWithNoCelebrationsInItIsEmptyRatherThanAnError()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await Resolve<ICongratulationService>(provider).SendAsync(For(_benId));

        DateOnly far = Today.AddYears(-5);

        Assert.Empty(await Resolve<ICongratulationService>(provider).TallyAsync(far, far));
    }

    [SkippableFact]
    public async Task AMessageLongerThanTheLimitIsRefusedRatherThanTruncated()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            CongratulationOutcome.MessageTooLong,
            (await Resolve<ICongratulationService>(provider)
                .SendAsync(For(_benId, message: new string('x', Celebrations.LongestMessage + 1))))
                .Outcome);
    }

    [SkippableFact]
    public async Task SomebodyWithNoLoginIsStillCongratulated()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid dele = await HireAsync(
            provider, await AnyDepartmentAsync(provider), "Dele", "dele@acme.com");

        // No account, so nothing to ring. The record is still kept: the card on the
        // celebration screen is read by everybody, not only by the person it is about.
        CongratulationResult sent = await Resolve<ICongratulationService>(provider)
            .SendAsync(For(dele));

        Assert.True(sent.Succeeded, sent.Outcome.ToString());
        Assert.Equal(1, sent.Tally!.Count);
    }

    private static async Task<Guid> AnyDepartmentAsync(ServiceProvider provider) =>
        (await Resolve<IDepartmentService>(provider).ListAsync())
            .First(department => department.Code == "ENG").Id;
}
