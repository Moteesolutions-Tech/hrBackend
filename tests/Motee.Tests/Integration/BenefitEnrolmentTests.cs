using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Benefits;
using Motee.Application.Company;
using Motee.Domain.Authorization;
using Motee.Domain.Benefits;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Electing an optional benefit plan, and setting the company notice.
//
// Benefits were wholly derived: eligibility decided which plans somebody got, split
// into Core and Optional. Core is right to stay derived — it is automatic, and a row
// for it would disagree with the rules the first time they move. Optional was a menu
// nobody could order from, which is what these elections fix.
//
// The company notice is the other half of the same shape: it could be read and not
// changed, so the screen held its text in component state and nothing survived a
// refresh.
[Collection(PostgresCollection.Name)]
public class BenefitEnrolmentTests(PostgresFixture fixture)
{
    private static readonly DateOnly Today = new(2026, 6, 30);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Today.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _employeeId;
    private Guid _colleagueId;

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
            CountryCode = "GB",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            _employeeId = Guid.NewGuid();
            _colleagueId = Guid.NewGuid();

            seed.Employees.Add(Person(_employeeId, "Ada", "Okafor"));
            seed.Employees.Add(Person(_colleagueId, "Ben", "Adeyemi"));

            await seed.SaveChangesAsync();
        }

        return provider;
    }

    private Employee Person(Guid id, string first, string last) => new()
    {
        Id = id,
        TenantId = _tenantId,
        FirstName = first,
        LastName = last,
        Email = $"{first.ToLowerInvariant()}@acme.com",

        // Permanent and long-serving, so no waiting period or employment-type rule
        // stands between them and an optional plan.
        EmploymentType = EmploymentType.FullTime,
        Status = EmployeeStatus.Active,
        StartDate = new DateOnly(2020, 1, 6),
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IBenefitPlanService Benefits(ServiceProvider provider) =>
        Resolve<IBenefitPlanService>(provider);

    // A published plan everybody is offered. Created rather than assumed: a new tenant
    // starts with no plans, so a test that read the seeds would be testing nothing.
    private static async Task<Guid> PlanAsync(
        ServiceProvider provider,
        BenefitEnrollment enrollment,
        string name)
    {
        BenefitPlanResult created = await Benefits(provider).CreateAsync(
            new BenefitPlanRequest
            {
                Name = name,
                Description = "Cover offered to everybody.",
                Category = BenefitCategory.Wellness,
                Status = BenefitPlanStatus.Active,
                Scope = BenefitScope.Everyone,
                Enrollment = enrollment,
            });

        Assert.True(created.Succeeded, $"{created.Outcome} / {created.Refusal}");

        return created.Plan!.Id;
    }

    // Read back through the entitlement screen's own path, so the test cannot enrol in
    // something the screen would not offer.
    private static async Task<Guid> OptionalPlanAsync(ServiceProvider provider, Guid employeeId)
    {
        Guid planId = await PlanAsync(
            provider, BenefitEnrollment.Optional, "Dental Cover");

        EmployeeBenefitsDto? entitlement =
            await Benefits(provider).ForEmployeeAsync(employeeId, Viewer.Everything);

        Assert.NotNull(entitlement);
        Assert.Contains(entitlement.Optional, option => option.Plan.Id == planId);

        return planId;
    }

    private static async Task<Guid> CorePlanAsync(ServiceProvider provider, Guid employeeId)
    {
        Guid planId = await PlanAsync(provider, BenefitEnrollment.Core, "Life Assurance");

        EmployeeBenefitsDto? entitlement =
            await Benefits(provider).ForEmployeeAsync(employeeId, Viewer.Everything);

        Assert.NotNull(entitlement);
        Assert.Contains(entitlement.Core, option => option.Plan.Id == planId);

        return planId;
    }

    // ── enrolling ───────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AnEmployeeIsEnrolledOnAnOptionalPlan()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid planId = await OptionalPlanAsync(provider, _employeeId);

        BenefitEnrolmentResult enrolled = await Benefits(provider).EnrolAsync(
            planId,
            new BenefitEnrolmentRequest { EmployeeId = _employeeId },
            Viewer.Everything);

        Assert.True(enrolled.Succeeded, enrolled.Refusal.ToString());
        Assert.Equal(_employeeId, enrolled.Enrolment!.EmployeeId);
        Assert.True(enrolled.Enrolment.IsOpen);

        // Started today in the company's own zone, which is what "enrol them" means
        // without a date picker.
        Assert.Equal(Today, enrolled.Enrolment.StartDate);
    }

    // Core cover is automatic. A row for it would change nothing and then disagree with
    // the eligibility rules the first time they move.
    [SkippableFact]
    public async Task EnrollingInCoreCoverIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid planId = await CorePlanAsync(provider, _employeeId);

        BenefitEnrolmentResult enrolled = await Benefits(provider).EnrolAsync(
            planId,
            new BenefitEnrolmentRequest { EmployeeId = _employeeId },
            Viewer.Everything);

        Assert.False(enrolled.Succeeded);
        Assert.Equal(BenefitEnrolmentRefusal.PlanIsAutomatic, enrolled.Refusal);
    }

    // Twice would make payroll deduct twice.
    [SkippableFact]
    public async Task EnrollingTwiceIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid planId = await OptionalPlanAsync(provider, _employeeId);

        Assert.True((await Benefits(provider).EnrolAsync(
            planId,
            new BenefitEnrolmentRequest { EmployeeId = _employeeId },
            Viewer.Everything)).Succeeded);

        BenefitEnrolmentResult again = await Benefits(provider).EnrolAsync(
            planId,
            new BenefitEnrolmentRequest { EmployeeId = _employeeId },
            Viewer.Everything);

        Assert.Equal(BenefitEnrolmentRefusal.AlreadyEnrolled, again.Refusal);
    }

    [SkippableFact]
    public async Task EnrollingSomebodyWhoDoesNotExistIsNotFound()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid planId = await OptionalPlanAsync(provider, _employeeId);

        BenefitEnrolmentResult enrolled = await Benefits(provider).EnrolAsync(
            planId,
            new BenefitEnrolmentRequest { EmployeeId = Guid.NewGuid() },
            Viewer.Everything);

        Assert.Equal(BenefitPlanOutcome.NotFound, enrolled.Outcome);
    }

    [SkippableFact]
    public async Task ACoverageLevelThatDoesNotExistIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid planId = await OptionalPlanAsync(provider, _employeeId);

        BenefitEnrolmentResult enrolled = await Benefits(provider).EnrolAsync(
            planId,
            new BenefitEnrolmentRequest
            {
                EmployeeId = _employeeId,
                CoverageLevelId = Guid.NewGuid(),
            },
            Viewer.Everything);

        Assert.Equal(BenefitEnrolmentRefusal.WrongCoverageLevel, enrolled.Refusal);
    }

    // ── ending ──────────────────────────────────────────────────────────────

    // Ended rather than deleted: "cover from April to October" is the fact payroll
    // needs, and a removed row is cover somebody had and cannot evidence.
    [SkippableFact]
    public async Task EndingAnEnrolmentClosesItRatherThanDeletingIt()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid planId = await OptionalPlanAsync(provider, _employeeId);

        await Benefits(provider).EnrolAsync(
            planId,
            new BenefitEnrolmentRequest
            {
                EmployeeId = _employeeId,
                StartDate = new DateOnly(2026, 4, 1),
            },
            Viewer.Everything);

        BenefitEnrolmentResult ended = await Benefits(provider).EndEnrolmentAsync(
            planId, _employeeId, new DateOnly(2026, 6, 1), Viewer.Everything);

        Assert.True(ended.Succeeded, ended.Refusal.ToString());
        Assert.Equal(new DateOnly(2026, 6, 1), ended.Enrolment!.EndDate);
        Assert.False(ended.Enrolment.IsOpen);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        // Still there, with both dates on it.
        BenefitEnrolment row = await read.BenefitEnrolments
            .SingleAsync(candidate => candidate.EmployeeId == _employeeId);

        Assert.Equal(new DateOnly(2026, 4, 1), row.StartDate);
        Assert.Equal(new DateOnly(2026, 6, 1), row.EndDate);
    }

    [SkippableFact]
    public async Task CoverCannotEndBeforeItStarted()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid planId = await OptionalPlanAsync(provider, _employeeId);

        await Benefits(provider).EnrolAsync(
            planId,
            new BenefitEnrolmentRequest
            {
                EmployeeId = _employeeId,
                StartDate = new DateOnly(2026, 4, 1),
            },
            Viewer.Everything);

        BenefitEnrolmentResult ended = await Benefits(provider).EndEnrolmentAsync(
            planId, _employeeId, new DateOnly(2026, 1, 1), Viewer.Everything);

        Assert.Equal(BenefitEnrolmentRefusal.EndsBeforeItStarts, ended.Refusal);
    }

    // Once ended, the same plan can be taken up again — somebody who opted out in
    // October and back in in April has two spells, not one contradiction.
    [SkippableFact]
    public async Task APlanCanBeTakenUpAgainOnceEnded()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid planId = await OptionalPlanAsync(provider, _employeeId);

        await Benefits(provider).EnrolAsync(
            planId,
            new BenefitEnrolmentRequest
            {
                EmployeeId = _employeeId,
                StartDate = new DateOnly(2025, 4, 1),
            },
            Viewer.Everything);

        await Benefits(provider).EndEnrolmentAsync(
            planId, _employeeId, new DateOnly(2025, 10, 1), Viewer.Everything);

        BenefitEnrolmentResult again = await Benefits(provider).EnrolAsync(
            planId,
            new BenefitEnrolmentRequest
            {
                EmployeeId = _employeeId,
                StartDate = new DateOnly(2026, 4, 1),
            },
            Viewer.Everything);

        Assert.True(again.Succeeded, again.Refusal.ToString());

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Equal(
            2,
            await read.BenefitEnrolments.CountAsync(row => row.EmployeeId == _employeeId));
    }

    // ── who is on a plan ────────────────────────────────────────────────────

    [SkippableFact]
    public async Task ThePlansEnrolmentsListOnlyTheOpenOnes()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid planId = await OptionalPlanAsync(provider, _employeeId);

        await Benefits(provider).EnrolAsync(
            planId,
            new BenefitEnrolmentRequest { EmployeeId = _employeeId },
            Viewer.Everything);

        await Benefits(provider).EnrolAsync(
            planId,
            new BenefitEnrolmentRequest { EmployeeId = _colleagueId },
            Viewer.Everything);

        await Benefits(provider).EndEnrolmentAsync(
            planId, _colleagueId, null, Viewer.Everything);

        IReadOnlyList<BenefitEnrolmentDto> listed =
            await Benefits(provider).EnrolmentsAsync(planId, Viewer.Everything);

        Assert.Equal(_employeeId, Assert.Single(listed).EmployeeId);
    }

    // Who is on a plan is a list of people, so a viewer who cannot read them does not
    // get them.
    [SkippableFact]
    public async Task ThePlansEnrolmentsAreNarrowedToTheViewer()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid planId = await OptionalPlanAsync(provider, _employeeId);

        await Benefits(provider).EnrolAsync(
            planId,
            new BenefitEnrolmentRequest { EmployeeId = _colleagueId },
            Viewer.Everything);

        Assert.Empty(await Benefits(provider).EnrolmentsAsync(
            planId, Viewer.Themselves(_employeeId)));
    }

    [SkippableFact]
    public async Task AnEmployeeCannotEnrolAColleague()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid planId = await OptionalPlanAsync(provider, _employeeId);

        BenefitEnrolmentResult enrolled = await Benefits(provider).EnrolAsync(
            planId,
            new BenefitEnrolmentRequest { EmployeeId = _colleagueId },
            Viewer.Themselves(_employeeId));

        Assert.Equal(BenefitPlanOutcome.NotFound, enrolled.Outcome);
    }

    // ── the company notice ──────────────────────────────────────────────────

    [SkippableFact]
    public async Task TheCompanyNoticeIsSavedAndReadBack()
    {
        ServiceProvider provider = await ArrangeAsync();

        ICompanyService company = Resolve<ICompanyService>(provider);

        Assert.Null(await company.PinnedNoticeAsync());

        CompanyResult<PinnedNoticeDto?> saved = await Resolve<ICompanyService>(provider)
            .SavePinnedNoticeAsync(new PinnedNoticeRequest
            {
                Title = "Office closed Friday",
                Body = "The Lagos office is closed this Friday for the rewiring.",
            });

        Assert.True(saved.Succeeded, saved.Outcome.ToString());

        PinnedNoticeDto? read = await Resolve<ICompanyService>(provider).PinnedNoticeAsync();

        Assert.NotNull(read);
        Assert.Equal("Office closed Friday", read.Title);
    }

    // The same notice, reworded. A new announcement each time would fill the company's
    // feed with every typo somebody fixed.
    [SkippableFact]
    public async Task RewordingTheNoticeDoesNotPostASecondAnnouncement()
    {
        ServiceProvider provider = await ArrangeAsync();

        await Resolve<ICompanyService>(provider).SavePinnedNoticeAsync(
            new PinnedNoticeRequest { Title = "Notice", Body = "First wording." });

        await Resolve<ICompanyService>(provider).SavePinnedNoticeAsync(
            new PinnedNoticeRequest { Title = "Notice", Body = "Second wording." });

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Equal(1, await read.Announcements.CountAsync());

        Assert.Equal(
            "Second wording.",
            (await Resolve<ICompanyService>(provider).PinnedNoticeAsync())!.Body);
    }

    // An empty body clears it. Unpinned rather than deleted: the company said this
    // once, and the fact that they did is worth keeping.
    [SkippableFact]
    public async Task AnEmptyBodyClearsTheNoticeWithoutDeletingIt()
    {
        ServiceProvider provider = await ArrangeAsync();

        await Resolve<ICompanyService>(provider).SavePinnedNoticeAsync(
            new PinnedNoticeRequest { Title = "Notice", Body = "Something." });

        CompanyResult<PinnedNoticeDto?> cleared = await Resolve<ICompanyService>(provider)
            .SavePinnedNoticeAsync(new PinnedNoticeRequest { Body = "   " });

        Assert.True(cleared.Succeeded, cleared.Outcome.ToString());
        Assert.Null(cleared.Value);
        Assert.Null(await Resolve<ICompanyService>(provider).PinnedNoticeAsync());

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Equal(1, await read.Announcements.CountAsync());
        Assert.False((await read.Announcements.FirstAsync()).IsPinned);
    }

    // Clearing when there is nothing pinned is not an error.
    [SkippableFact]
    public async Task ClearingAnEmptyNoticeIsNotAnError()
    {
        ServiceProvider provider = await ArrangeAsync();

        CompanyResult<PinnedNoticeDto?> cleared = await Resolve<ICompanyService>(provider)
            .SavePinnedNoticeAsync(new PinnedNoticeRequest());

        Assert.True(cleared.Succeeded, cleared.Outcome.ToString());
        Assert.Null(cleared.Value);
    }
}
