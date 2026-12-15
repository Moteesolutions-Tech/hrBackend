using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// What somebody holds after accepting an invitation.
//
// Holding nothing used to be reachable and silent: an invitation sent without a level
// created a membership with none, and the self-service floor then let the account sign
// in and read its own record. So the product looked like it worked right up to the point
// where every HR screen answered 403, and the cause read as a permissions bug rather
// than an unassigned level. It cost a day.
//
// The Employee level is seeded for exactly this and grants nothing beyond that floor, so
// falling back to it changes what the Users screen can show rather than what anybody can
// do. FreshTenantSeedTests already described it as "the one an invite with no level
// chosen has to land on" — this is that, actually done.
[Collection(PostgresCollection.Name)]
public class InvitationAccessLevelTests(PostgresFixture fixture)
{
    private const string TheirEmail = "ada@acme.com";

    [SkippableFact]
    public async Task AnInviteWithNoLevelChosenLandsOnEmployee()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        InviteResult invited = await Invites(owned).InviteAsync(Request(departmentId));

        Assert.True(invited.Succeeded, invited.Outcome.ToString());

        AcceptInviteResult accepted =
            await Invites(owned).AcceptAsync(invited.Token!, Accept());

        Assert.True(accepted.Succeeded, accepted.Outcome.ToString());

        Assert.Equal("employee", await HeldSlugAsync(TheirEmail));
    }

    // The fallback must not override a choice. An HR Admin invited as an HR Admin holds
    // that, or the first thing the fallback would do is quietly demote people.
    [SkippableFact]
    public async Task AChosenLevelIsTheOneTheyHold()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid hrAdmin = await LevelIdAsync("hrAdmin");

        InviteRequest request = Request(departmentId) with { AccessLevelId = hrAdmin };

        InviteResult invited = await Invites(owned).InviteAsync(request);

        Assert.True(invited.Succeeded, invited.Outcome.ToString());

        AcceptInviteResult accepted =
            await Invites(owned).AcceptAsync(invited.Token!, Accept());

        Assert.True(accepted.Succeeded, accepted.Outcome.ToString());

        Assert.Equal("hrAdmin", await HeldSlugAsync(TheirEmail));
    }

    // The same, from where the joiner actually stands.
    //
    // AChosenLevelIsTheOneTheyHold accepts on the inviting company's own provider, which
    // has a tenant resolved — and that is not the join endpoint. /join is anonymous: the
    // person holding the link has no session and no company, so nothing resolves a
    // tenant and every query filtered by one matches nothing.
    //
    // So the check that the chosen level could still be granted answered "no" for a
    // level that was sitting there Active, and the fallback demoted every invited HR
    // Admin to Employee on the way in. From the outside that is the 403-everywhere
    // failure again, now with the level visibly chosen on the invitation — which is a
    // worse place to be than before, because the screen says they have it.
    [SkippableFact]
    public async Task AnAnonymousJoinerStillGetsTheLevelTheyWereInvitedWith()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid hrAdmin = await LevelIdAsync("hrAdmin");

        InviteResult invited = await Invites(owned)
            .InviteAsync(Request(departmentId) with { AccessLevelId = hrAdmin });

        Assert.True(invited.Succeeded, invited.Outcome.ToString());

        // No tenant set on this one: the joiner's own standing.
        await using ServiceProvider anonymous = fixture.BuildProvider();

        AcceptInviteResult accepted =
            await Invites(anonymous).AcceptAsync(invited.Token!, Accept());

        Assert.True(accepted.Succeeded, accepted.Outcome.ToString());

        Assert.Equal("hrAdmin", await HeldSlugAsync(TheirEmail));
    }

    // Exactly one, because two levels is a merged matrix nobody asked for.
    private async Task<string?> HeldSlugAsync(string email)
    {
        await using MoteeDbContext read = fixture.CreateContext();

        List<string?> slugs = await read.UserAccessLevels
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(held => read.Users
                .IgnoreQueryFilters()
                .Any(user => user.Id == held.UserId
                    && user.NormalizedEmail == email.ToUpperInvariant()))
            .Join(
                read.AccessLevels.IgnoreQueryFilters().AsNoTracking(),
                held => held.AccessLevelId,
                level => level.Id,
                (_, level) => level.TemplateSlug)
            .ToListAsync();

        return Assert.Single(slugs);
    }

    private async Task<Guid> LevelIdAsync(string templateSlug)
    {
        await using MoteeDbContext read = fixture.CreateContext();

        return await read.AccessLevels
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(level => level.TemplateSlug == templateSlug
                && level.Status == AccessLevelStatus.Active)
            .Select(level => level.Id)
            .FirstAsync();
    }

    // Registered rather than seeded by hand, because the levels this is about are seeded
    // by registration. A hand-built tenant has none, and the fallback would have nothing
    // to find.
    private async Task<(Guid DepartmentId, ServiceProvider Provider)> ArrangeAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Bola",
            LastName = "Okafor",
            Email = "bola@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = CountryCode.Nigeria.Value,
        });

        ServiceProvider provider = fixture.BuildProvider();
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId =
            registration.TenantId;

        DepartmentResult department = await provider.CreateScope().ServiceProvider
            .GetRequiredService<IDepartmentService>()
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" });

        return (department.Department!.Id, provider);
    }

    private static IEmployeeInvitationService Invites(ServiceProvider provider) =>
        provider.CreateScope().ServiceProvider.GetRequiredService<IEmployeeInvitationService>();

    private static InviteRequest Request(Guid departmentId) => new()
    {
        FirstName = "Ada",
        LastName = "Okafor",
        Email = TheirEmail,
        JobTitle = "Engineer",
        DepartmentId = departmentId,
        EmploymentType = EmploymentType.FullTime,
        StartDate = new DateOnly(2026, 9, 1),
    };

    private static AcceptInviteRequest Accept() => new()
    {
        Password = "correct-horse",
        Phone = "08012345678",
        Nationality = "Nigerian",
        EmergencyContactName = "Bola Okafor",
        EmergencyContactRelationship = "Sister",
        EmergencyContactPhone = "08087654321",
    };
}
